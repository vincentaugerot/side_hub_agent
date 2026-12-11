using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SideHub.Agent.Browser;

namespace SideHub.Agent.Tests;

/// <summary>
/// The live view of the agent's browser: the Chromium chosen, the local endpoint Playwright connects to (started on its
/// first request, relayed, closed when its last client leaves), the active page, the CLI's actions and their labels.
/// The tests that need a real Chromium run only where one is installed.
/// </summary>
public class BrowserTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("browser-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ---- which Chromium ----

    private string Revision(string name, bool complete, string executable = "chrome-linux64/chrome")
    {
        var folder = Path.Combine(_root, "ms-playwright", name);
        var file = Path.Combine(folder, executable);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
        if (complete)
            File.WriteAllText(Path.Combine(folder, "INSTALLATION_COMPLETE"), "");
        return file;
    }

    [Fact]
    public void Playwright_cache_gives_the_newest_complete_chromium()
    {
        Revision("chromium-1208", complete: true);
        var newest = Revision("chromium-1255", complete: true);
        Revision("chromium-1300", complete: false);
        Revision("chromium_headless_shell-1400", complete: true, "chrome-linux/headless_shell");
        Directory.CreateDirectory(Path.Combine(_root, "ms-playwright", "mcp-chrome-96b8719"));

        Assert.Equal(newest, ChromiumLocator.FromPlaywrightCache(Path.Combine(_root, "ms-playwright"), File.Exists));
    }

    [Fact]
    public void Playwright_cache_without_chromium_gives_none()
    {
        Revision("chromium_headless_shell-1255", complete: true, "chrome-linux/headless_shell");
        Assert.Null(ChromiumLocator.FromPlaywrightCache(Path.Combine(_root, "ms-playwright"), File.Exists));
        Assert.Null(ChromiumLocator.FromPlaywrightCache(Path.Combine(_root, "missing"), File.Exists));
    }

    [Fact]
    public void Playwright_cache_follows_PLAYWRIGHT_BROWSERS_PATH()
    {
        Assert.Equal(["/opt/browsers"], ChromiumLocator.PlaywrightCaches(k => k == ChromiumLocator.BrowsersPathVariable ? "/opt/browsers" : null, "/home/u"));
        // 0: inside node_modules, not looked into
        Assert.Empty(ChromiumLocator.PlaywrightCaches(k => k == ChromiumLocator.BrowsersPathVariable ? "0" : null, "/home/u"));
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(["/home/u/.cache/ms-playwright"], ChromiumLocator.PlaywrightCaches(_ => null, "/home/u"));
            Assert.Equal(["/xdg/ms-playwright"], ChromiumLocator.PlaywrightCaches(k => k == "XDG_CACHE_HOME" ? "/xdg" : null, "/home/u"));
        }
    }

    [Fact]
    public void Headless_only_on_a_linux_without_screen()
    {
        Assert.True(BrowserLaunch.Headless(_ => null, isLinux: true));
        Assert.False(BrowserLaunch.Headless(k => k == "DISPLAY" ? ":0" : null, isLinux: true));
        Assert.False(BrowserLaunch.Headless(k => k == "WAYLAND_DISPLAY" ? "wayland-0" : null, isLinux: true));
        Assert.False(BrowserLaunch.Headless(_ => null, isLinux: false));
    }

    [Fact]
    public void Launch_arguments_keep_the_browser_to_itself()
    {
        var headless = BrowserLaunch.Arguments("/p", headless: true, noSandbox: true, isLinux: true);
        Assert.Contains("--remote-debugging-port=0", headless);
        Assert.Contains("--user-data-dir=/p", headless);
        Assert.Contains("--headless=new", headless);
        Assert.Contains("--remote-debugging-address=127.0.0.1", headless);
        Assert.Contains("--no-sandbox", headless);
        Assert.Equal("about:blank", headless[^1]);

        var headed = BrowserLaunch.Arguments("/p", headless: false, noSandbox: false, isLinux: false);
        Assert.DoesNotContain("--headless=new", headed);
        Assert.DoesNotContain("--no-sandbox", headed);
    }

    [Fact]
    public void Active_port_file_is_read_once_complete()
    {
        Assert.Equal((41234, "/devtools/browser/abc"), BrowserLaunch.ReadActivePort("41234\n/devtools/browser/abc\n"));
        Assert.Null(BrowserLaunch.ReadActivePort("41234\n"));
        Assert.Null(BrowserLaunch.ReadActivePort("x\n/devtools/browser/abc"));
    }

    // ---- the endpoint ----

    [Fact]
    public void Endpoint_paths_need_the_secret()
    {
        Assert.True(CdpEndpointProxy.TryStripSecret("/abc/json/version/", "abc", out var path));
        Assert.Equal("/json/version/", path);
        Assert.True(CdpEndpointProxy.TryStripSecret("/abc", "abc", out path));
        Assert.Equal("/", path);
        Assert.False(CdpEndpointProxy.TryStripSecret("/abcd/json/version", "abc", out _));
        Assert.False(CdpEndpointProxy.TryStripSecret("/json/version", "abc", out _));
    }

    [Fact]
    public void Chromium_addresses_are_replaced_by_the_endpoint()
    {
        var body = """{"webSocketDebuggerUrl": "ws://127.0.0.1:9333/devtools/browser/x", "devtoolsFrontendUrl": "/devtools/inspector.html?ws=localhost:9333/devtools/page/y"}""";
        var rewritten = CdpEndpointProxy.RewriteBody(body, 9333, 4000, "s3cr3t");
        Assert.Contains("ws://127.0.0.1:4000/s3cr3t/devtools/browser/x", rewritten);
        Assert.Contains("ws=127.0.0.1:4000/s3cr3t/devtools/page/y", rewritten);
        Assert.DoesNotContain("9333", rewritten);
    }

    /// <summary>A stand-in for Chromium's DevTools port: /json/version, and a WebSocket upgrade that echoes what follows.</summary>
    private sealed class FakeDevTools : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Port { get; }
        public ConcurrentQueue<string> Heads { get; } = new();

        public FakeDevTools()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    using var _ = client;
                    var stream = client.GetStream();
                    var head = await ReadHeadAsync(stream);
                    Heads.Enqueue(head);
                    if (head.Contains("Upgrade: websocket", StringComparison.OrdinalIgnoreCase))
                    {
                        await stream.WriteAsync("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n"u8.ToArray());
                        var buffer = new byte[1024];
                        int read;
                        try
                        {
                            while ((read = await stream.ReadAsync(buffer)) > 0)
                                await stream.WriteAsync(buffer.AsMemory(0, read));
                        }
                        catch (IOException) { }
                        return;
                    }
                    var body = $$"""{"Browser":"Fake","webSocketDebuggerUrl":"ws://127.0.0.1:{{Port}}/devtools/browser/fake"}""";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                });
            }
        }

        public void Dispose() => _listener.Stop();
    }

    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
            head.Append((char)one[0]);
        return head.ToString();
    }

    [Fact]
    public async Task Endpoint_starts_the_browser_on_the_first_request_and_answers_with_its_own_address()
    {
        using var devtools = new FakeDevTools();
        var starts = 0;
        await using var proxy = new CdpEndpointProxy(_ => { Interlocked.Increment(ref starts); return Task.FromResult<int?>(devtools.Port); }, _ => { }, _ => { });
        Assert.StartsWith($"http://127.0.0.1:{proxy.Port}/", proxy.Endpoint);
        Assert.Equal(0, starts);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var version = await http.GetStringAsync(proxy.Endpoint + "/json/version/");
        using var doc = JsonDocument.Parse(version);
        var ws = doc.RootElement.GetProperty("webSocketDebuggerUrl").GetString();
        Assert.Equal($"ws://127.0.0.1:{proxy.Port}{new Uri(proxy.Endpoint).AbsolutePath}/devtools/browser/fake", ws);
        Assert.Equal(1, starts);
        // Chromium is asked for its own path, at its own address
        Assert.Contains(devtools.Heads, h => h.StartsWith("GET /json/version/ HTTP/1.1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Endpoint_refuses_another_path_without_starting_anything()
    {
        using var devtools = new FakeDevTools();
        var starts = 0;
        await using var proxy = new CdpEndpointProxy(_ => { Interlocked.Increment(ref starts); return Task.FromResult<int?>(devtools.Port); }, _ => { }, _ => { });
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var response = await http.GetAsync($"http://127.0.0.1:{proxy.Port}/json/version");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task Endpoint_without_browser_says_so()
    {
        await using var proxy = new CdpEndpointProxy(_ => Task.FromResult<int?>(null), _ => { }, _ => { });
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var response = await http.GetAsync(proxy.Endpoint + "/json/version/");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Endpoint_relays_the_websocket_and_counts_its_clients()
    {
        using var devtools = new FakeDevTools();
        var counts = new ConcurrentQueue<int>();
        await using var proxy = new CdpEndpointProxy(_ => Task.FromResult<int?>(devtools.Port), counts.Enqueue, _ => { });
        var path = new Uri(proxy.Endpoint).AbsolutePath + "/devtools/browser/fake";

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{proxy.Port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n\r\n"));
            Assert.StartsWith("HTTP/1.1 101", await ReadHeadAsync(stream));
            await stream.WriteAsync("ping"u8.ToArray());
            var echo = new byte[4];
            var read = 0;
            while (read < 4)
                read += await stream.ReadAsync(echo.AsMemory(read));
            Assert.Equal("ping", Encoding.ASCII.GetString(echo));
            Assert.Equal(1, proxy.Clients);
            // Chromium gets its own path and host
            Assert.Contains(devtools.Heads, h => h.StartsWith("GET /devtools/browser/fake HTTP/1.1", StringComparison.Ordinal)
                                                  && h.Contains($"Host: 127.0.0.1:{devtools.Port}", StringComparison.Ordinal));
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (proxy.Clients != 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(0, proxy.Clients);
        Assert.Equal([1, 0], counts.ToArray());
    }

    // ---- the active page ----

    [Fact]
    public void Active_page_is_the_one_opened_or_navigated_last()
    {
        var pages = new PageTracker();
        pages.Upsert("a", "about:blank", "");
        Assert.Equal("a", pages.Active?.Id);
        pages.Upsert("b", "https://example.com/", "Example");
        Assert.Equal("b", pages.Active?.Id);
        // A title that changes does not make a page active; an address does
        pages.Upsert("a", "about:blank", "Blank");
        Assert.Equal("b", pages.Active?.Id);
        pages.Upsert("a", "https://example.org/", "Org");
        Assert.Equal("a", pages.Active?.Id);
        pages.Remove("a");
        Assert.Equal("b", pages.Active?.Id);
        pages.Remove("b");
        Assert.Null(pages.Active);
    }

    [Fact]
    public void Screencast_image_size_fits_the_maximum_width()
    {
        using var small = JsonDocument.Parse("""{"metadata":{"deviceWidth":1280,"deviceHeight":720}}""");
        Assert.Equal((1280, 720), BrowserSession.ImageSize(small.RootElement));
        using var wide = JsonDocument.Parse("""{"metadata":{"deviceWidth":2560,"deviceHeight":1440}}""");
        Assert.Equal((1280, 720), BrowserSession.ImageSize(wide.RootElement));
    }

    // ---- the CLI's actions ----

    [Fact]
    public void Claude_browser_tool_calls_become_actions_once()
    {
        var reader = new BrowserActionReader("claude");
        var line = """{"type":"assistant","timestamp":"2026-12-11T08:00:00.000Z","message":{"content":[{"type":"tool_use","id":"toolu_1","name":"mcp__playwright__browser_click","input":{"element":"Appliquer button","ref":"e12"}},{"type":"tool_use","id":"toolu_2","name":"Bash","input":{"command":"ls browser_x"}}]}}""";
        var actions = reader.Parse(line);
        var action = Assert.Single(actions);
        Assert.Equal("browser_click", action.Tool);
        Assert.Equal("Clique « Appliquer button »", action.Label);
        Assert.Equal(new DateTime(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc), action.At);
        Assert.Empty(reader.Parse(line));
    }

    [Fact]
    public void Codex_browser_tool_calls_become_actions_once()
    {
        var reader = new BrowserActionReader("codex");
        string Line(string type) => """{"timestamp":"2026-12-11T08:35:26.714Z","type":"event_msg","payload":{"type":"TYPE","item":{"type":"McpToolCall","id":"exec-1","server":"pw","tool":"browser_navigate","arguments":{"url":"https://example.org/login?token=abc#x"}}}}""".Replace("TYPE", type);
        var action = Assert.Single(reader.Parse(Line("item_started")));
        Assert.Equal("browser_navigate", action.Tool);
        Assert.Equal("Ouvre example.org/login", action.Label);
        Assert.Empty(reader.Parse(Line("item_completed")));
        Assert.Empty(new BrowserActionReader("codex").Parse("""{"type":"event_msg","payload":{"type":"item_completed","item":{"type":"McpToolCall","id":"x","server":"fs","tool":"read_file","arguments":{"path":"browser_notes"}}}}"""));
    }

    [Theory]
    [InlineData("browser_type", """{"element":"Email","text":"a@b.c","submit":true}""", "Saisit du texte dans « Email » et valide")]
    [InlineData("browser_fill_form", """{"fields":[{"name":"Email"},{"name":"Mot de passe"}]}""", "Remplit « Email », « Mot de passe »")]
    [InlineData("browser_snapshot", "{}", "Lit la page")]
    [InlineData("browser_tabs", """{"action":"new"}""", "Ouvre un onglet")]
    [InlineData("browser_wait_for", """{"time":2}""", "Attend 2 s")]
    [InlineData("browser_press_key", """{"key":"Enter"}""", "Appuie sur Enter")]
    [InlineData("browser_click", """{"element":"Row","doubleClick":true}""", "Double-clique « Row »")]
    [InlineData("browser_close", "{}", "Ferme le navigateur")]
    [InlineData("browser_generate_locator", "{}", "generate locator")]
    public void Labels_say_what_the_cli_does(string tool, string args, string label)
    {
        using var doc = JsonDocument.Parse(args);
        Assert.Equal(label, BrowserActionLabels.Label(tool, doc.RootElement));
    }

    [Fact]
    public void Only_playwright_tools_are_browser_actions()
    {
        Assert.Equal("browser_click", BrowserActionLabels.ToolName("mcp__playwright__browser_click"));
        Assert.Equal("browser_click", BrowserActionLabels.ToolName("mcp__plugin_playwright_playwright__browser_click"));
        Assert.Equal("browser_navigate", BrowserActionLabels.ToolName("browser_navigate"));
        Assert.Null(BrowserActionLabels.ToolName("mcp__sentry__search_issues"));
        Assert.Null(BrowserActionLabels.ToolName("Bash"));
        Assert.Null(BrowserActionLabels.ToolName("browser_"));
    }

    // ---- a real browser, where one is installed ----

    private sealed class Recorder
    {
        public ConcurrentQueue<BrowserState> States { get; } = new();
        public ConcurrentQueue<BrowserImage> Frames { get; } = new();
        public ConcurrentQueue<string> Logs { get; } = new();

        public async Task<T> WaitAsync<T>(Func<T?> found, string what) where T : class
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                if (found() is { } value)
                    return value;
                await Task.Delay(50);
            }
            throw new TimeoutException($"{what} never came. Log: {string.Join(" | ", Logs)} States: {string.Join(" | ", States.Select(s => $"{s.State} {s.Url?[..Math.Min(40, s.Url.Length)]} [{s.Title}]"))}");
        }
    }

    private static BrowserSession? RealBrowser(Recorder recorder, TimeSpan? idle = null)
    {
        if (ChromiumLocator.Find(Environment.GetEnvironmentVariable) is not { } chromium)
            return null;
        return new BrowserSession("pty-test",
            new BrowserOptions(chromium, Headless: true, NoSandbox: RootPolicy.IsCurrentUserRoot(), new Dictionary<string, string>(),
                idle ?? TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30)),
            state => { recorder.States.Enqueue(state); return Task.CompletedTask; },
            frame => { recorder.Frames.Enqueue(frame); return Task.CompletedTask; },
            recorder.Logs.Enqueue);
    }

    /// <summary>A page served on 127.0.0.1 (Chromium titles a data: URL by its address).</summary>
    private sealed class PageServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public string Url { get; }

        public PageServer(string html)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/page";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(); }
                    catch { return; }
                    // Chromium opens connections ahead of its requests: each one is served on its own
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            if (await ReadHeadAsync(stream) is not { Length: > 0 })
                                return;
                            var body = Encoding.UTF8.GetBytes(html);
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                            await stream.WriteAsync(body);
                        }
                    });
                }
            });
        }

        public void Dispose() => _listener.Stop();
    }

    private static async Task<ClientWebSocket> ConnectLikePlaywrightAsync(BrowserSession browser)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var version = JsonDocument.Parse(await http.GetStringAsync(browser.Endpoint + "/json/version/"));
        var ws = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ws.ConnectAsync(new Uri(version.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!), timeout.Token);
        return ws;
    }

    private static async Task<JsonElement> CommandAsync(ClientWebSocket ws, int id, string method, string parameters = "{}", string? sessionId = null)
    {
        var message = $$"""{"id":{{id}},"method":"{{method}}","params":{{parameters}}{{(sessionId is null ? "" : $",\"sessionId\":\"{sessionId}\"")}}}""";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ws.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, timeout.Token);
        var buffer = new byte[1 << 20];
        while (true)
        {
            using var stream = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, timeout.Token);
                stream.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            var doc = JsonDocument.Parse(stream.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var answered) && answered.GetInt32() == id)
                return doc.RootElement.Clone();
        }
    }

    [Fact]
    public async Task Real_browser_starts_on_playwrights_connection_and_stops_when_it_leaves()
    {
        var recorder = new Recorder();
        await using var browser = RealBrowser(recorder);
        if (browser is null) return; // no Chromium on this machine

        Assert.False(browser.IsOpen);
        var ws = await ConnectLikePlaywrightAsync(browser);
        Assert.True(browser.IsOpen);
        var profile = browser.ProfileDirectory!;
        var pid = browser.ProcessId!.Value;
        var opened = await recorder.WaitAsync(() => recorder.States.FirstOrDefault(s => s.State == BrowserState.Opened), "opened");
        Assert.Equal("about:blank", opened.Url);
        Assert.Equal(BrowserLaunch.WindowWidth, opened.Width);

        // Playwright navigates: the new address is told
        var targets = await CommandAsync(ws, 1, "Target.getTargets");
        var page = targets.GetProperty("result").GetProperty("targetInfos").EnumerateArray().First(t => t.GetProperty("type").GetString() == "page");
        var attached = await CommandAsync(ws, 2, "Target.attachToTarget", $$"""{"targetId":"{{page.GetProperty("targetId").GetString()}}","flatten":true}""");
        var session = attached.GetProperty("result").GetProperty("sessionId").GetString();
        using var site = new PageServer("<html><head><title>Hello</title></head><body><h1>Hi</h1></body></html>");
        await CommandAsync(ws, 3, "Page.navigate", $$"""{"url":"{{site.Url}}"}""", session);
        await recorder.WaitAsync(() => recorder.States.LastOrDefault(s => s.Title == "Hello"), "the page's title");

        // Watched: images come; a still is taken on demand
        browser.Watch(true);
        var frame = await recorder.WaitAsync(() => recorder.Frames.FirstOrDefault(), "a frame");
        Assert.True(frame.Width > 0 && frame.Data.Length > 100);
        var still = await browser.StillAsync(CancellationToken.None);
        Assert.Equal(BrowserLaunch.WindowWidth, still.Width);
        Assert.StartsWith("/9j/", still.Data); // JPEG
        browser.Watch(false);

        // Playwright leaves (browser_close, or the CLI exits): the browser stops and its profile goes
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        ws.Dispose();
        var closed = await recorder.WaitAsync(() => recorder.States.FirstOrDefault(s => s.State == BrowserState.Closed), "closed");
        Assert.Equal("Hello", closed.Title);
        Assert.False(browser.IsOpen);
        Assert.False(Directory.Exists(profile));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        Assert.Contains(recorder.Logs, l => l == "Browser of PTY pty-test closed (closed by the CLI)");
        Assert.DoesNotContain(recorder.Logs, l => l.Contains("127.0.0.1", StringComparison.Ordinal) || l.Contains("Hello", StringComparison.Ordinal));

        // Asked again, it starts again
        using var again = await ConnectLikePlaywrightAsync(browser);
        Assert.True(browser.IsOpen);
    }

    [Fact]
    public async Task Real_browser_without_client_stops_when_idle()
    {
        var recorder = new Recorder();
        await using var browser = RealBrowser(recorder, idle: TimeSpan.Zero);
        if (browser is null) return;

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await http.GetStringAsync(browser.Endpoint + "/json/version/");
        Assert.True(browser.IsOpen);
        var profile = browser.ProfileDirectory!;
        browser.CheckIdleNow();
        await recorder.WaitAsync(() => recorder.States.FirstOrDefault(s => s.State == BrowserState.Closed), "closed");
        Assert.False(Directory.Exists(profile));
        Assert.Contains(recorder.Logs, l => l.EndsWith("closed (idle)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Real_browser_stops_with_its_terminal()
    {
        var recorder = new Recorder();
        var browser = RealBrowser(recorder);
        if (browser is null) return;

        using var ws = await ConnectLikePlaywrightAsync(browser);
        var pid = browser.ProcessId!.Value;
        var profile = browser.ProfileDirectory!;
        await browser.DisposeAsync();
        Assert.False(Directory.Exists(profile));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        Assert.Contains(recorder.Logs, l => l.EndsWith("closed (terminal ended)", StringComparison.Ordinal));
        // Its endpoint is gone with it
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync(browser.Endpoint + "/json/version/"));
    }
}

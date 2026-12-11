using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SideHub.Agent.Browser;

/// <summary>
/// The address a terminal's Playwright connects to (<c>PLAYWRIGHT_MCP_CDP_ENDPOINT</c>): a listener on 127.0.0.1 only,
/// on a free port, behind a path no other program knows (<c>http://127.0.0.1:&lt;port&gt;/&lt;secret&gt;</c>). Nothing runs
/// until Playwright asks for <c>/json/version</c>: the browser is started then (<see cref="BrowserStarter"/>), its
/// answers are given back with this address in place of Chromium's own, and its WebSocket is relayed byte for byte.
/// The open WebSockets are the browser's clients (<see cref="Clients"/>): the last one gone, the browser stops.
/// </summary>
public sealed class CdpEndpointProxy : IAsyncDisposable
{
    /// <summary>Starts the browser if it does not run, and gives its DevTools port; null when it cannot start.</summary>
    public delegate Task<int?> BrowserStarter(CancellationToken ct);

    private const int MaxHeadBytes = 16 * 1024;
    private const int MaxConnections = 32;
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener;
    private readonly string _secret;
    private readonly BrowserStarter _ensureBrowser;
    private readonly Action<int> _clientsChanged;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Task _accept;
    private int _clients;
    private int _connections;

    /// <param name="clientsChanged">Called with the number of open WebSockets each time one opens or closes.</param>
    public CdpEndpointProxy(BrowserStarter ensureBrowser, Action<int> clientsChanged, Action<string> log)
    {
        _ensureBrowser = ensureBrowser;
        _clientsChanged = clientsChanged;
        _log = log;
        _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    /// <summary>The value of <c>PLAYWRIGHT_MCP_CDP_ENDPOINT</c>.</summary>
    public string Endpoint => $"http://127.0.0.1:{Port}/{_secret}";

    public int Clients => Volatile.Read(ref _clients);

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            if (Interlocked.Increment(ref _connections) > MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(client, _stop.Token); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or HttpRequestException) { }
                catch (Exception ex) { _log($"Browser endpoint: connection failed: {ex.GetType().Name}"); }
                finally
                {
                    client.Dispose();
                    Interlocked.Decrement(ref _connections);
                }
            });
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        byte[]? head;
        byte[] rest;
        using (var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headTimeout.CancelAfter(HeadTimeout);
            (head, rest) = await ReadHeadAsync(stream, headTimeout.Token);
        }
        if (head is null || ParseRequest(Encoding.ASCII.GetString(head)) is not { } request)
            return;
        if (!TryStripSecret(request.Target, _secret, out var path))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "", ct);
            return;
        }
        if (request.IsWebSocket)
        {
            if (!path.StartsWith("/devtools/", StringComparison.Ordinal))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "", ct);
                return;
            }
            await RelayWebSocketAsync(stream, request, path, rest, ct);
            return;
        }
        if (request.Method is not ("GET" or "PUT") || !path.StartsWith("/json", StringComparison.Ordinal))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "", ct);
            return;
        }
        if (await _ensureBrowser(ct) is not { } port)
        {
            await WriteResponseAsync(stream, 503, "Service Unavailable", "The browser could not start.", ct);
            return;
        }
        using var forwarded = new HttpRequestMessage(new HttpMethod(request.Method), $"http://127.0.0.1:{port}{path}");
        using var response = await _http.SendAsync(forwarded, ct);
        var body = RewriteBody(await response.Content.ReadAsStringAsync(ct), port, Port, _secret);
        await WriteResponseAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK", body, ct);
    }

    private async Task RelayWebSocketAsync(NetworkStream client, Request request, string path, byte[] rest, CancellationToken ct)
    {
        if (await _ensureBrowser(ct) is not { } port)
        {
            await WriteResponseAsync(client, 503, "Service Unavailable", "The browser could not start.", ct);
            return;
        }
        using var upstream = new TcpClient();
        await upstream.ConnectAsync(IPAddress.Loopback, port, ct);
        var browser = upstream.GetStream();
        await browser.WriteAsync(Encoding.ASCII.GetBytes(UpstreamHead(request, path, port)), ct);
        if (rest.Length > 0)
            await browser.WriteAsync(rest, ct);

        _clientsChanged(Interlocked.Increment(ref _clients));
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var toBrowser = client.CopyToAsync(browser, relay.Token);
            var toClient = browser.CopyToAsync(client, relay.Token);
            await Task.WhenAny(toBrowser, toClient);
        }
        finally
        {
            relay.Cancel();
            _clientsChanged(Interlocked.Decrement(ref _clients));
        }
    }

    public sealed record Request(string Method, string Target, IReadOnlyList<(string Name, string Value)> Headers)
    {
        public bool IsWebSocket => Headers.Any(h => h.Name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
                                                   && h.Value.Equals("websocket", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The request line and headers of an HTTP/1.1 head; null when it is not one.</summary>
    public static Request? ParseRequest(string head)
    {
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !first[1].StartsWith('/'))
            return null;
        var headers = new List<(string, string)>();
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) break;
            var colon = line.IndexOf(':');
            if (colon <= 0) return null;
            headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return new Request(first[0], first[1], headers);
    }

    /// <summary>The path after <c>/&lt;secret&gt;</c>; false for any other path.</summary>
    public static bool TryStripSecret(string target, string secret, out string path)
    {
        var prefix = "/" + secret;
        path = "";
        if (!target.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var after = target[prefix.Length..];
        if (after.Length > 0 && after[0] != '/')
            return false;
        path = after.Length == 0 ? "/" : after;
        return true;
    }

    /// <summary>The client's head for Chromium: its own path, and its own address as the host (Chromium checks it).</summary>
    public static string UpstreamHead(Request request, string path, int port)
    {
        var head = new StringBuilder().Append(request.Method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
        foreach (var (name, value) in request.Headers)
            head.Append(name).Append(": ")
                .Append(name.Equals("Host", StringComparison.OrdinalIgnoreCase) ? $"127.0.0.1:{port}" : value).Append("\r\n");
        return head.Append("\r\n").ToString();
    }

    /// <summary>Chromium's answer with this endpoint's address in place of its own (its WebSocket URLs).</summary>
    public static string RewriteBody(string body, int chromiumPort, int proxyPort, string secret) =>
        body.Replace($"127.0.0.1:{chromiumPort}/", $"127.0.0.1:{proxyPort}/{secret}/", StringComparison.Ordinal)
            .Replace($"localhost:{chromiumPort}/", $"127.0.0.1:{proxyPort}/{secret}/", StringComparison.Ordinal);

    /// <summary>The head up to its blank line, and what came after it; null head when there is none within the limit.</summary>
    private static async Task<(byte[]? Head, byte[] After)> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeadBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0)
                return (null, []);
            var searchFrom = Math.Max(0, length - 3);
            length += read;
            var end = buffer.AsSpan(searchFrom, length - searchFrom).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                var headEnd = searchFrom + end + 4;
                return (buffer[..headEnd], buffer[headEnd..length]);
            }
        }
        return (null, []);
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string reason, string body, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=UTF-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(bytes, ct);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _accept; } catch { /* stopping */ }
        _http.Dispose();
        _stop.Dispose();
    }
}

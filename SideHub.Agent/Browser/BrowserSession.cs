using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SideHub.Agent.Browser;

/// <summary>What a terminal's browser shows: <c>opened</c> (its active page) or <c>closed</c> (<c>pty.browser</c>).</summary>
public sealed record BrowserState(string State, string? Url, string? Title, int? Width, int? Height, DateTime At)
{
    public const string Opened = "opened";
    public const string Closed = "closed";
}

/// <summary>An image of the active page: JPEG in base64, its size in pixels.</summary>
public sealed record BrowserImage(string Data, int Width, int Height, DateTime At);

/// <param name="Executable">The Chromium to run (<see cref="ChromiumLocator"/>).</param>
/// <param name="Environment">Added to the agent's for Chromium: the terminal's screen (<c>DISPLAY</c>…).</param>
public sealed record BrowserOptions(
    string Executable,
    bool Headless,
    bool NoSandbox,
    IReadOnlyDictionary<string, string> Environment,
    TimeSpan IdleTimeout,
    TimeSpan StartTimeout);

/// <summary>
/// The browser of one terminal (live view of the agent's browser): an endpoint for its Playwright
/// (<see cref="CdpEndpointProxy"/>), and a Chromium started only when Playwright first connects to it. The agent keeps
/// its own DevTools connection beside Playwright's: it follows the active page (<see cref="PageTracker"/>), streams it
/// while someone watches (<c>Page.startScreencast</c>, at most <see cref="MaxFramesPerSecond"/> images a second, each
/// acknowledged) and takes an image of it on demand. The browser stops when its last Playwright client leaves (the CLI
/// closed it or exited), after <see cref="BrowserOptions.IdleTimeout"/> without one, when Chromium exits, or with the
/// terminal (<see cref="DisposeAsync"/>). Its profile, temporary, is deleted then. Never logs an address nor an image.
/// </summary>
public sealed class BrowserSession : IAsyncDisposable
{
    public const int MaxFramesPerSecond = 5;
    public const int MaxImageWidth = 1280;
    public const int JpegQuality = 60;
    private static readonly TimeSpan MinFrameInterval = TimeSpan.FromMilliseconds(1000 / MaxFramesPerSecond);
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(30);

    private readonly string _ptySessionId;
    private readonly BrowserOptions _options;
    private readonly Func<BrowserState, Task> _state;
    private readonly Func<BrowserImage, Task> _frame;
    private readonly Action<string> _log;
    private readonly CdpEndpointProxy _proxy;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _idleTimer;
    private Run? _run;
    private volatile bool _watching;
    private volatile bool _disposed;
    private long _lastClientChangeTicks = DateTime.UtcNow.Ticks;
    private int _framesSent;

    /// <param name="state">Sends <c>pty.browser</c>.</param>
    /// <param name="frame">Sends <c>pty.browser.frame</c> (only while watched).</param>
    public BrowserSession(string ptySessionId, BrowserOptions options, Func<BrowserState, Task> state, Func<BrowserImage, Task> frame, Action<string> log)
    {
        _ptySessionId = ptySessionId;
        _options = options;
        _state = state;
        _frame = frame;
        _log = log;
        _proxy = new CdpEndpointProxy(EnsureStartedAsync, ClientsChanged, log);
        _idleTimer = new Timer(_ => CheckIdle(), null, IdleCheckInterval, IdleCheckInterval);
    }

    /// <summary>The value of <c>PLAYWRIGHT_MCP_CDP_ENDPOINT</c> for the terminal.</summary>
    public string Endpoint => _proxy.Endpoint;

    public bool IsOpen => _run is { Stopped: false };

    /// <summary>The browser's last <c>opened</c> state while it runs, replayed when the backend reconnects.</summary>
    public BrowserState? Opened => _run is { Stopped: false, LastState: { } state } ? state : null;

    /// <summary>The Chromium process while it runs (tests).</summary>
    public int? ProcessId => _run is { Stopped: false } run ? run.Process.Id : null;

    public string? ProfileDirectory => _run?.Profile;

    private sealed class Run(Process process, string profile, int port, CdpClient cdp)
    {
        public Process Process { get; } = process;
        public string Profile { get; } = profile;
        public int Port { get; } = port;
        public CdpClient Cdp { get; } = cdp;
        public CancellationTokenSource Cancel { get; } = new();
        public PageTracker Pages { get; } = new();
        public object PagesLock { get; } = new();
        /// <summary>The page sessions the agent attached to (target id → session id).</summary>
        public Dictionary<string, string> Sessions { get; } = new(StringComparer.Ordinal);
        /// <summary>The pages whose loads the agent hears (<c>Page.enable</c>): their title is read then.</summary>
        public HashSet<string> PageEvents { get; } = new(StringComparer.Ordinal);
        public SemaphoreSlim ScreencastGate { get; } = new(1, 1);
        public string? StreamingTarget { get; set; }
        public string? StreamingSession { get; set; }
        public DateTime LastFrameAt { get; set; }
        public string? SentTarget { get; set; }
        public BrowserState? LastState { get; set; }
        public volatile bool Stopped;
    }

    // ---- start and stop ----

    private async Task<int?> EnsureStartedAsync(CancellationToken ct)
    {
        if (_disposed)
            return null;
        await _gate.WaitAsync(ct);
        try
        {
            if (_disposed)
                return null;
            if (_run is { Stopped: false } running)
                return running.Port;
            _run = await LaunchAsync(ct);
            if (_run is null)
                return null;
            Interlocked.Exchange(ref _lastClientChangeTicks, DateTime.UtcNow.Ticks);
            var run = _run;
            _ = Task.Run(() => EventLoopAsync(run));
            run.Process.EnableRaisingEvents = true;
            run.Process.Exited += (_, _) => _ = StopAsync(run, "browser exited");
            if (run.Process.HasExited)
                _ = StopAsync(run, "browser exited");
            _log($"Browser of PTY {_ptySessionId} opened");
            return run.Port;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Run?> LaunchAsync(CancellationToken ct)
    {
        string? profile = null;
        Process? process = null;
        try
        {
            profile = Directory.CreateTempSubdirectory("sidehub-browser-").FullName;
            var psi = new ProcessStartInfo(_options.Executable)
            {
                UseShellExecute = false,
                // Chromium's own messages may name the pages it loads: read and dropped, never in the agent's log
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
            };
            foreach (var arg in BrowserLaunch.Arguments(profile, _options.Headless, _options.NoSandbox, OperatingSystem.IsLinux()))
                psi.ArgumentList.Add(arg);
            foreach (var (key, value) in _options.Environment)
                psi.Environment[key] = value;
            process = Process.Start(psi) ?? throw new InvalidOperationException("not started");
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var activePort = Path.Combine(profile, BrowserLaunch.ActivePortFile);
            var deadline = DateTime.UtcNow + _options.StartTimeout;
            (int Port, string BrowserPath)? endpoint = null;
            while (endpoint is null)
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Chromium exited with code {process.ExitCode}");
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Chromium did not open its DevTools port");
                try
                {
                    if (File.Exists(activePort))
                        endpoint = BrowserLaunch.ReadActivePort(await File.ReadAllTextAsync(activePort, ct));
                }
                catch (IOException) { /* being written */ }
                if (endpoint is null)
                    await Task.Delay(100, ct);
            }

            var cdp = await CdpClient.ConnectAsync(new Uri($"ws://127.0.0.1:{endpoint.Value.Port}{endpoint.Value.BrowserPath}"), ct);
            var run = new Run(process, profile, endpoint.Value.Port, cdp);
            await cdp.SendAsync("Target.setDiscoverTargets", new JsonObject { ["discover"] = true }, ct: ct);
            return run;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log($"Browser of PTY {_ptySessionId} could not start: {ex.GetType().Name}: {ex.Message}");
            Kill(process);
            DeleteProfile(profile);
            return null;
        }
        catch
        {
            Kill(process);
            DeleteProfile(profile);
            throw;
        }
    }

    private void ClientsChanged(int clients)
    {
        Interlocked.Exchange(ref _lastClientChangeTicks, DateTime.UtcNow.Ticks);
        // The CLI closed the browser (browser_close disconnects Playwright) or exited: nobody drives it any more
        if (clients == 0 && _run is { Stopped: false } run)
            _ = StopAsync(run, "closed by the CLI");
    }

    private void CheckIdle()
    {
        if (_run is not { Stopped: false } run || _proxy.Clients > 0)
            return;
        if (DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastClientChangeTicks), DateTimeKind.Utc) >= _options.IdleTimeout)
            _ = StopAsync(run, "idle");
    }

    /// <summary>Checks the idle rule now (tests).</summary>
    public void CheckIdleNow() => CheckIdle();

    private async Task StopAsync(Run run, string reason)
    {
        await _gate.WaitAsync();
        try
        {
            if (run.Stopped)
                return;
            run.Stopped = true;
            if (_run == run)
                _run = null;
        }
        finally
        {
            _gate.Release();
        }
        run.Cancel.Cancel();
        await run.Cdp.DisposeAsync();
        Kill(run.Process);
        DeleteProfile(run.Profile);
        run.Process.Dispose();
        _log($"Browser of PTY {_ptySessionId} closed ({reason})");
        await SafeAsync(() => _state(new BrowserState(BrowserState.Closed, run.LastState?.Url, run.LastState?.Title, null, null, DateTime.UtcNow)));
    }

    private static void Kill(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static void DeleteProfile(string? profile)
    {
        if (profile is null) return;
        // Chromium's last child processes may still hold a file a moment after the kill
        for (var attempt = 0; attempt < 5 && Directory.Exists(profile); attempt++)
        {
            try { Directory.Delete(profile, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }

    // ---- what the browser does ----

    private async Task EventLoopAsync(Run run)
    {
        try
        {
            await foreach (var e in run.Cdp.Events.ReadAllAsync(run.Cancel.Token))
            {
                switch (e.Method)
                {
                    case "Target.targetCreated":
                    case "Target.targetInfoChanged":
                        if (e.Params.TryGetProperty("targetInfo", out var info) && Str(info, "type") == "page" && Str(info, "targetId") is { } id)
                        {
                            lock (run.PagesLock)
                                run.Pages.Upsert(id, Str(info, "url"), Str(info, "title"));
                            await PagesChangedAsync(run);
                        }
                        break;
                    case "Target.targetDestroyed":
                        if (Str(e.Params, "targetId") is { } destroyed)
                        {
                            lock (run.PagesLock)
                            {
                                run.Pages.Remove(destroyed);
                                run.Sessions.Remove(destroyed);
                                run.PageEvents.Remove(destroyed);
                            }
                            await PagesChangedAsync(run);
                        }
                        break;
                    case "Target.detachedFromTarget":
                        if (Str(e.Params, "sessionId") is { } detached)
                            lock (run.PagesLock)
                                foreach (var (target, session) in run.Sessions.Where(s => s.Value == detached).ToList())
                                {
                                    run.Sessions.Remove(target);
                                    run.PageEvents.Remove(target);
                                }
                        break;
                    case "Page.screencastFrame":
                        await FrameAsync(run, e);
                        break;
                    // DevTools tells a page's new address, not the title it sets once loaded: asked then
                    case "Page.domContentEventFired":
                    case "Page.loadEventFired":
                        await RefreshTitleAsync(run, e.SessionId);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log($"Browser of PTY {_ptySessionId}: events stopped: {ex.GetType().Name}");
        }
        // The connection closed under the agent: the browser is gone
        if (!run.Stopped)
            await StopAsync(run, "browser disconnected");
    }

    /// <summary>A page opened, moved, closed: <c>pty.browser</c> when the active page or its address changed, and the
    /// screencast follows the active page.</summary>
    private async Task PagesChangedAsync(Run run)
    {
        PageTracker.Page? active;
        lock (run.PagesLock)
            active = run.Pages.Active;
        if (active is null)
            return;
        await ListenToPageAsync(run, active.Id);
        if (run.SentTarget != active.Id || run.LastState?.Url != active.Url || run.LastState?.Title != active.Title)
        {
            run.SentTarget = active.Id;
            var viewport = await ViewportAsync(run, active.Id);
            var state = new BrowserState(BrowserState.Opened, active.Url, active.Title,
                viewport?.Width, viewport?.Height, DateTime.UtcNow);
            run.LastState = state;
            await SafeAsync(() => _state(state));
        }
        if (_watching)
            await FollowActivePageAsync(run);
    }

    /// <summary>The active page's loads are heard, to read its title once it is set.</summary>
    private async Task ListenToPageAsync(Run run, string targetId)
    {
        lock (run.PagesLock)
            if (run.PageEvents.Contains(targetId))
                return;
        try
        {
            var session = await AttachAsync(run, targetId);
            await run.Cdp.SendAsync("Page.enable", sessionId: session, ct: run.Cancel.Token);
            lock (run.PagesLock)
                run.PageEvents.Add(targetId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The page closed meanwhile: its title stays the one DevTools gave
        }
    }

    private async Task RefreshTitleAsync(Run run, string? sessionId)
    {
        string? target;
        lock (run.PagesLock)
            target = run.Sessions.FirstOrDefault(s => s.Value == sessionId).Key;
        if (target is null)
            return;
        try
        {
            var result = await run.Cdp.SendAsync("Target.getTargetInfo", new JsonObject { ["targetId"] = target }, ct: run.Cancel.Token);
            if (!result.TryGetProperty("targetInfo", out var info))
                return;
            lock (run.PagesLock)
                run.Pages.Upsert(target, Str(info, "url"), Str(info, "title"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;
        }
        await PagesChangedAsync(run);
    }

    private async Task<string> AttachAsync(Run run, string targetId)
    {
        lock (run.PagesLock)
            if (run.Sessions.TryGetValue(targetId, out var known))
                return known;
        var result = await run.Cdp.SendAsync("Target.attachToTarget",
            new JsonObject { ["targetId"] = targetId, ["flatten"] = true }, ct: run.Cancel.Token);
        var session = Str(result, "sessionId") ?? throw new CdpException("no session");
        lock (run.PagesLock)
            run.Sessions[targetId] = session;
        return session;
    }

    private sealed record Viewport(double X, double Y, int Width, int Height);

    private async Task<Viewport?> ViewportAsync(Run run, string targetId)
    {
        try
        {
            var session = await AttachAsync(run, targetId);
            var metrics = await run.Cdp.SendAsync("Page.getLayoutMetrics", sessionId: session, ct: run.Cancel.Token);
            if (!metrics.TryGetProperty("cssVisualViewport", out var visual))
                return null;
            return new Viewport(Num(visual, "pageX"), Num(visual, "pageY"),
                (int)Math.Round(Num(visual, "clientWidth")), (int)Math.Round(Num(visual, "clientHeight")));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The page closed meanwhile, or the browser: the state goes without its size
            return null;
        }
    }

    // ---- watching ----

    /// <summary>
    /// <c>pty.browser.watch</c>: someone looks at the browser (frames are sent), or nobody does any more. Asked again
    /// (another viewer), the screencast starts over: Chromium sends an image at its start, the newcomer sees the page at once.
    /// </summary>
    public void Watch(bool on)
    {
        if (!on && !_watching)
            return;
        if (on && !_watching)
        {
            Interlocked.Exchange(ref _framesSent, 0);
            _log($"Browser of PTY {_ptySessionId} watched");
        }
        else if (!on)
            _log($"Browser of PTY {_ptySessionId} unwatched ({Interlocked.Exchange(ref _framesSent, 0)} frames sent)");
        _watching = on;
        if (_run is { Stopped: false } run)
            _ = Task.Run(() => FollowActivePageAsync(run, restart: on));
    }

    public bool Watching => _watching;

    /// <summary>Streams the active page while watched, and nothing otherwise.</summary>
    private async Task FollowActivePageAsync(Run run, bool restart = false)
    {
        try
        {
            await run.ScreencastGate.WaitAsync(run.Cancel.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        try
        {
            string? target = null;
            if (_watching)
                lock (run.PagesLock)
                    target = run.Pages.Active?.Id;
            if (target == run.StreamingTarget && !restart)
                return;
            if (run.StreamingSession is { } previous)
            {
                try { await run.Cdp.SendAsync("Page.stopScreencast", sessionId: previous, ct: run.Cancel.Token); }
                catch (CdpException) { /* page gone */ }
            }
            run.StreamingTarget = null;
            run.StreamingSession = null;
            if (target is null)
                return;
            var session = await AttachAsync(run, target);
            await run.Cdp.SendAsync("Page.startScreencast", new JsonObject
            {
                ["format"] = "jpeg", ["quality"] = JpegQuality, ["maxWidth"] = MaxImageWidth, ["maxHeight"] = MaxImageWidth,
            }, session, run.Cancel.Token);
            run.StreamingTarget = target;
            run.StreamingSession = session;
        }
        catch (Exception ex) when (ex is CdpException or OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException) { }
        finally
        {
            try { run.ScreencastGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task FrameAsync(Run run, CdpEvent e)
    {
        if (!e.Params.TryGetProperty("sessionId", out var frameId))
            return;
        var receivedAt = DateTime.UtcNow;
        if (_watching && e.SessionId == run.StreamingSession && Str(e.Params, "data") is { } data)
        {
            var (width, height) = ImageSize(e.Params);
            await SafeAsync(() => _frame(new BrowserImage(data, width, height, receivedAt)));
            Interlocked.Increment(ref _framesSent);
        }
        // Chromium sends the next image once this one is acknowledged: acknowledged later, they come at most 5 a second
        var wait = MinFrameInterval - (DateTime.UtcNow - run.LastFrameAt);
        run.LastFrameAt = DateTime.UtcNow;
        var ack = new JsonObject { ["sessionId"] = frameId.ValueKind == JsonValueKind.Number ? frameId.GetInt32() : 0 };
        _ = Task.Run(async () =>
        {
            try
            {
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, run.Cancel.Token);
                await run.Cdp.SendAsync("Page.screencastFrameAck", ack, e.SessionId, run.Cancel.Token);
            }
            catch (Exception ex) when (ex is CdpException or OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException) { }
        });
    }

    /// <summary>The size of a screencast image: the page's, scaled down to fit <see cref="MaxImageWidth"/> as Chromium does.</summary>
    public static (int Width, int Height) ImageSize(JsonElement frame)
    {
        if (!frame.TryGetProperty("metadata", out var metadata))
            return (0, 0);
        var width = Num(metadata, "deviceWidth");
        var height = Num(metadata, "deviceHeight");
        if (width <= 0 || height <= 0)
            return (0, 0);
        var scale = Math.Min(1, Math.Min(MaxImageWidth / width, MaxImageWidth / height));
        return ((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    /// <summary><c>pty.browser.still.request</c>: one image of the active page (Mosaic tile hovered).</summary>
    public async Task<BrowserImage> StillAsync(CancellationToken ct)
    {
        if (_run is not { Stopped: false } run)
            throw new InvalidOperationException("no browser open");
        string? target;
        lock (run.PagesLock)
            target = run.Pages.Active?.Id;
        if (target is null)
            throw new InvalidOperationException("no page open");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Cancel.Token);
        var session = await AttachAsync(run, target);
        var viewport = await ViewportAsync(run, target);
        var parameters = new JsonObject { ["format"] = "jpeg", ["quality"] = JpegQuality };
        var (width, height) = (viewport?.Width ?? 0, viewport?.Height ?? 0);
        if (viewport is { Width: > 0, Height: > 0 })
        {
            var scale = Math.Min(1.0, (double)MaxImageWidth / viewport.Width);
            parameters["clip"] = new JsonObject
            {
                ["x"] = viewport.X, ["y"] = viewport.Y, ["width"] = viewport.Width, ["height"] = viewport.Height, ["scale"] = scale,
            };
            (width, height) = ((int)Math.Round(viewport.Width * scale), (int)Math.Round(viewport.Height * scale));
        }
        var shot = await run.Cdp.SendAsync("Page.captureScreenshot", parameters, session, linked.Token);
        var data = Str(shot, "data") ?? throw new CdpException("no image");
        return new BrowserImage(data, width, height, DateTime.UtcNow);
    }

    // ---- helpers ----

    private async Task SafeAsync(Func<Task> send)
    {
        try { await send(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _log($"Browser of PTY {_ptySessionId}: send failed: {ex.GetType().Name}"); }
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double Num(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : 0;

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _idleTimer.DisposeAsync();
        // A start under way ends first: its browser is then stopped too
        await _gate.WaitAsync();
        var run = _run;
        _gate.Release();
        if (run is not null)
            await StopAsync(run, "terminal ended");
        await _proxy.DisposeAsync();
    }
}

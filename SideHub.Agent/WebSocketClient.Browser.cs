using System.Collections.Concurrent;
using System.Net.Sockets;
using SideHub.Agent.Browser;
using SideHub.Agent.Conversation;
using SideHub.Agent.Models;

namespace SideHub.Agent;

/// <summary>
/// The live view of the agent's browser: each PTY gets an endpoint for its Playwright MCP
/// (<see cref="BrowserEndpointVariable"/>), whose Chromium starts at Playwright's first connection
/// (<see cref="BrowserSession"/>). The backend learns when it opens, where its page is and when it closes
/// (<c>pty.browser</c>), and gets its images while someone watches it (<c>pty.browser.watch</c>), with the CLI's actions
/// read from its transcript (<c>pty.browser.action</c>), and one image on demand (<c>pty.browser.still.request</c>).
/// </summary>
public partial class WebSocketClient
{
    /// <summary>Read by Playwright MCP (0.0.87, <c>lib/mcp/browser/config.js</c>): it connects to that browser instead of launching one.</summary>
    public const string BrowserEndpointVariable = "PLAYWRIGHT_MCP_CDP_ENDPOINT";

    private static readonly TimeSpan BrowserIdleTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BrowserStartTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BrowserActionPollInterval = TimeSpan.FromSeconds(1);
    private const int ReplayedBrowserActions = 20;

    /// <summary>What a headed Chromium needs of the terminal's environment to open its window.</summary>
    private static readonly string[] BrowserScreenVariables = ["DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR"];

    private readonly ConcurrentDictionary<string, BrowserSession> _ptyBrowsers = new();
    private int _noChromiumLogged;
    /// <summary>The PTYs whose browser someone watches, with the token that stops following their CLI's actions.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _browserWatches = new();

    /// <summary>
    /// Before the PTY starts: its browser endpoint, set in its environment. Not when the user set the variable (in the
    /// agent's environment or as a workspace secret), nor when no Chromium is found: Playwright then does as before.
    /// </summary>
    private void OpenBrowserEndpoint(string ptySessionId, Dictionary<string, string> ptyEnv, CancellationToken ct)
    {
        if (ptyEnv.ContainsKey(BrowserEndpointVariable) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(BrowserEndpointVariable)))
        {
            Log($"Browser of PTY {ptySessionId}: {BrowserEndpointVariable} already set, left as is");
            return;
        }
        // A PTY started again under the same id (it was unhealthy) gets a browser of its own
        if (_ptyBrowsers.TryRemove(ptySessionId, out var previous))
            RunInBackground("browser close", () => previous.DisposeAsync().AsTask());
        string? Env(string key) => ptyEnv.TryGetValue(key, out var value) ? value : Environment.GetEnvironmentVariable(key);
        if (ChromiumLocator.Find(Env) is not { } executable)
        {
            if (Interlocked.Exchange(ref _noChromiumLogged, 1) == 0)
                Log("No Chromium found (Playwright's or the machine's): the terminals' Playwright launches its own browser, not shown live");
            return;
        }
        var headless = BrowserLaunch.Headless(Env, OperatingSystem.IsLinux());
        var screen = new Dictionary<string, string>();
        if (!headless)
            foreach (var key in BrowserScreenVariables)
                if (ptyEnv.TryGetValue(key, out var value))
                    screen[key] = value;
        BrowserSession browser;
        try
        {
            browser = new BrowserSession(ptySessionId,
                new BrowserOptions(executable, headless, RootPolicy.IsCurrentUserRoot(), screen, BrowserIdleTimeout, BrowserStartTimeout),
                state => SendBrowserStateAsync(ptySessionId, state, ct),
                frame => TrySendAsync(new PtyBrowserFrameMessage
                {
                    PtySessionId = ptySessionId, Data = frame.Data, Width = frame.Width, Height = frame.Height, At = frame.At,
                }, ct),
                Log);
        }
        catch (SocketException ex)
        {
            Log($"Browser of PTY {ptySessionId}: no endpoint ({ex.SocketErrorCode})");
            return;
        }
        _ptyBrowsers[ptySessionId] = browser;
        ptyEnv[BrowserEndpointVariable] = browser.Endpoint;
    }

    private Task SendBrowserStateAsync(string ptySessionId, BrowserState state, CancellationToken ct) =>
        TrySendAsync(BrowserStateMessage(ptySessionId, state), ct);

    private static PtyBrowserMessage BrowserStateMessage(string ptySessionId, BrowserState state) => new()
    {
        PtySessionId = ptySessionId,
        State = state.State,
        Url = state.Url,
        Title = state.Title,
        Viewport = state is { Width: { } width, Height: { } height } ? new PtyBrowserViewport { Width = width, Height = height } : null,
        At = state.At,
    };

    /// <summary>The PTY ended: its browser stops and its profile is deleted.</summary>
    private Task CloseBrowserAsync(string ptySessionId)
    {
        StopBrowserWatch(ptySessionId);
        return _ptyBrowsers.TryRemove(ptySessionId, out var browser) ? browser.DisposeAsync().AsTask() : Task.CompletedTask;
    }

    /// <summary>The browsers still open, told again to a backend that reconnected (it keeps them in memory).</summary>
    private async Task ReportOpenBrowserAsync(string ptySessionId, CancellationToken ct)
    {
        if (_ptyBrowsers.TryGetValue(ptySessionId, out var browser) && browser.Opened is { } opened)
            await SendAsync(BrowserStateMessage(ptySessionId, opened), ct);
    }

    /// <summary>
    /// <c>pty.browser.watch</c>: a viewer opened the PTY's browser (<c>watch: true</c>), or the last one left. Like
    /// <c>pty.conversation.watch</c>, the backend asks again for each viewer and when the agent reconnects.
    /// </summary>
    private void HandleBrowserWatch(IncomingMessage message, CancellationToken ct)
    {
        if (message.PtySessionId is not { Length: > 0 } ptySessionId) return;
        if (message.Watch != true || !_ptyBrowsers.TryGetValue(ptySessionId, out var browser))
        {
            StopBrowserWatch(ptySessionId);
            return;
        }
        // Another viewer: the actions are replayed and the screencast starts over, for the newcomer
        StopBrowserActions(ptySessionId);
        browser.Watch(true);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _browserWatches[ptySessionId] = cts;
        var token = cts.Token;
        RunInBackground("browser actions", () => FollowBrowserActionsAsync(ptySessionId, token));
    }

    private void StopBrowserWatch(string ptySessionId)
    {
        if (_ptyBrowsers.TryGetValue(ptySessionId, out var browser))
            browser.Watch(false);
        StopBrowserActions(ptySessionId);
    }

    private void StopBrowserActions(string ptySessionId)
    {
        if (!_browserWatches.TryRemove(ptySessionId, out var cts)) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void StopAllBrowserWatches()
    {
        foreach (var ptySessionId in _ptyBrowsers.Keys.Concat(_browserWatches.Keys).Distinct().ToList())
            StopBrowserWatch(ptySessionId);
    }

    /// <summary>
    /// The CLI's actions in its browser while it is watched: the last <see cref="ReplayedBrowserActions"/> of its
    /// session first (again when another session starts in the PTY), then each new one, read every second. claude and
    /// codex only: the other CLIs' transcripts are not read.
    /// </summary>
    private async Task FollowBrowserActionsAsync(string ptySessionId, CancellationToken ct)
    {
        string? followed = null;
        JsonlTail? tail = null;
        BrowserActionReader? reader = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var session = _ptyCliSessions.TryGetValue(ptySessionId, out var known) ? known : null;
                    var key = session is null ? null : $"{session.Provider}:{session.CliSessionId}";
                    if (key != followed)
                    {
                        tail = null;
                        reader = null;
                        followed = null;
                        if (session is not null && BrowserActionReader.Supports(session.Provider)
                            && _ptyCwd.TryGetValue(ptySessionId, out var cwd)
                            && _lastMessageReaders.TryGetValue(session.Provider, out var harvester)
                            && harvester.SessionFiles(cwd, session.CliSessionId).FirstOrDefault() is { } path && File.Exists(path))
                        {
                            followed = key;
                            tail = new JsonlTail(path, ConversationFeed.MaxLineBytes);
                            reader = new BrowserActionReader(session.Provider);
                            var past = tail.ReadNewLines().SelectMany(reader.Parse).ToList();
                            foreach (var action in past.TakeLast(ReplayedBrowserActions))
                                await SendBrowserActionAsync(ptySessionId, action, ct);
                        }
                    }
                    else if (tail is not null && reader is not null)
                    {
                        foreach (var action in tail.ReadNewLines().SelectMany(reader.Parse).ToList())
                            await SendBrowserActionAsync(ptySessionId, action, ct);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Transcript moved or unreadable: looked for again
                    followed = null;
                }
                await Task.Delay(BrowserActionPollInterval, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private Task SendBrowserActionAsync(string ptySessionId, BrowserAction action, CancellationToken ct)
    {
        // The label quotes what the CLI typed or clicked: the PTY's secrets are masked in it, as in its conversation
        var label = _ptySecrets.TryGetValue(ptySessionId, out var secrets) && SecretMasker.For(secrets.Env, secrets.Keys) is { } masker
            ? masker.Process(action.Label) + masker.Flush()
            : action.Label;
        return TrySendAsync(new PtyBrowserActionMessage
        {
            PtySessionId = ptySessionId, Tool = action.Tool, Label = label, At = action.At,
        }, ct);
    }

    /// <summary><c>pty.browser.still.request</c>: one image of the PTY's browser (a Mosaic tile hovered), or why not.</summary>
    private async Task HandleBrowserStillRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.RequestId is not { Length: > 0 } requestId || message.PtySessionId is not { Length: > 0 } ptySessionId)
            return;
        PtyBrowserStillMessage answer;
        if (!_ptyBrowsers.TryGetValue(ptySessionId, out var browser) || !browser.IsOpen)
            answer = new PtyBrowserStillMessage { RequestId = requestId, PtySessionId = ptySessionId, Error = "no browser open" };
        else
        {
            try
            {
                var still = await browser.StillAsync(ct);
                answer = new PtyBrowserStillMessage
                {
                    RequestId = requestId, PtySessionId = ptySessionId, Data = still.Data, Width = still.Width, Height = still.Height, At = still.At,
                };
            }
            // The browser closed meanwhile, the page did not answer: said, the tile keeps its placeholder
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                answer = new PtyBrowserStillMessage { RequestId = requestId, PtySessionId = ptySessionId, Error = ex.Message };
            }
        }
        await TrySendAsync(answer, ct);
    }
}

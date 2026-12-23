using System.Collections.Concurrent;
using System.Threading.Channels;

namespace SideHub.Agent.Lsp;

/// <summary>
/// The language servers of the code explorer on this agent (side_hub explorer design, lot 4): SideHub opens a session
/// (<c>lsp.open</c>) for a server and a place, relays its messages (<c>lsp.message</c>) and closes it (<c>lsp.close</c>).
/// A server is started on demand in the place's folder, shared by the sessions on that folder, and stopped after
/// <see cref="LspServer.IdleTimeout"/> without a message; <see cref="MaxServers"/> run at most (the least used stops).
/// </summary>
public sealed class LspManager : IAsyncDisposable
{
    public const int MaxServers = 4;
    public const int MaxSessions = 32;
    /// <summary>Messages of a session waiting for its server (it may take minutes to start).</summary>
    private const int MaxQueued = 1000;

    /// <summary>Where a session reads: its terminal's repository or the agent's folder (<c>FilesPlaceAsync</c>), null when its terminal is gone.</summary>
    public delegate Task<string?> PlaceResolver(string? ptySessionId, CancellationToken ct);

    /// <summary>Starts a server's process, or says why it cannot (for tests: a fake server).</summary>
    public delegate Task<(LspServer? Server, string? Reason)> ServerStarter(LspServerSpec spec, string directory, CancellationToken ct);

    private readonly PlaceResolver _place;
    private readonly ServerStarter _start;
    private readonly Func<string, string, Task> _send;
    private readonly Func<string, string, Task> _closed;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Server, string Directory), Task<(LspServer? Server, string? Reason)>> _servers = [];
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _sweeper;

    /// <param name="send">Sends a message of the server to a session (<c>lsp.message</c>).</param>
    /// <param name="closed">Tells SideHub a session is over and why (<c>lsp.closed</c>).</param>
    public LspManager(PlaceResolver place, ServerStarter start, Func<string, string, Task> send, Func<string, string, Task> closed, Action<string> log)
    {
        _place = place;
        _start = start;
        _send = send;
        _closed = closed;
        _log = log;
    }

    /// <summary>The real servers: the program found on this machine, started in the folder.</summary>
    public static ServerStarter ProcessStarter(Func<Func<string, string>?> mask, Action<string> log) => async (spec, directory, ct) =>
    {
        // Off the PATH but found by a login shell (nvm, ~/.dotnet/tools): started through it, as the check found it
        var program = LspCatalog.Resolve(spec);
        if (program is null && !OperatingSystem.IsWindows() && await VersionInfo.FoundByShellAsync(spec.Command, ct) == false)
            return (null, LspCloseReasons.NotInstalled);
        if (LspCatalog.StartInfo(spec, directory) is not { } psi)
            return (null, LspCloseReasons.NotInstalled);
        return LspServer.Start(spec, directory, psi, LspCatalog.InitializationOptions(spec, program), mask, log);
    };

    public int SessionCount => _sessions.Count;

    /// <summary>A page opens a session. Its messages may come at once: they wait for the server.</summary>
    public void Open(string sessionId, string? serverId, string? ptySessionId)
    {
        if (_sessions.ContainsKey(sessionId))
            return;
        if (_sessions.Count >= MaxSessions)
        {
            _ = _closed(sessionId, LspCloseReasons.Overloaded);
            return;
        }
        var session = new Session(this, sessionId);
        if (!_sessions.TryAdd(sessionId, session))
            return;
        session.Run(serverId, ptySessionId);
        EnsureSweeper();
    }

    public void Message(string sessionId, string data)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
            session.Enqueue(data);
    }

    /// <summary>The page left (<c>lsp.close</c>): its server stays for the next one.</summary>
    public void Close(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session))
            session.Leave();
    }

    /// <summary>SideHub is unreachable: every session is over (the pages reopen theirs), the servers stay.</summary>
    public void CloseAll()
    {
        foreach (var id in _sessions.Keys.ToList())
            Close(id);
    }

    private async Task<(LspServer? Server, string? Reason)> ServerForAsync(LspServerSpec spec, string directory)
    {
        Task<(LspServer? Server, string? Reason)> starting;
        LspServer? evicted = null;
        lock (_gate)
        {
            var key = (spec.Id, directory);
            if (_servers.TryGetValue(key, out var known) && !(known.IsCompletedSuccessfully && known.Result.Server is not { HasEnded: false }))
                starting = known;
            else
            {
                // Room for one more: the server used least long ago stops
                var running = _servers.Values.Where(t => t.IsCompletedSuccessfully && t.Result.Server is { HasEnded: false })
                    .Select(t => t.Result.Server!).ToList();
                if (running.Count >= MaxServers)
                    evicted = running.MinBy(s => s.LastActivity);
                starting = StartServerAsync(spec, directory);
                _servers[key] = starting;
            }
        }
        evicted?.End(LspCloseReasons.Idle, $"made room for {spec.Id} in {directory}");
        return await starting;
    }

    private async Task<(LspServer? Server, string? Reason)> StartServerAsync(LspServerSpec spec, string directory)
    {
        await Task.Yield();
        try
        {
            var (server, reason) = await _start(spec, directory, _stop.Token);
            if (server is null)
            {
                lock (_gate)
                    _servers.Remove((spec.Id, directory));
                return (null, reason ?? LspCloseReasons.Failed);
            }
            server.Ended += ended =>
            {
                lock (_gate)
                {
                    var key = (ended.ServerId, ended.Directory);
                    if (_servers.TryGetValue(key, out var task) && task.IsCompletedSuccessfully && task.Result.Server == ended)
                        _servers.Remove(key);
                }
            };
            return (server, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"Language server {spec.Id} did not start in {directory}: {ex.Message}");
            lock (_gate)
                _servers.Remove((spec.Id, directory));
            return (null, LspCloseReasons.Failed);
        }
    }

    private void EnsureSweeper()
    {
        lock (_gate)
            _sweeper ??= SweepLoopAsync();
    }

    /// <summary>Every minute: the servers idle for 15 minutes stop.</summary>
    private async Task SweepLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
                Sweep(DateTime.UtcNow);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Stops the servers idle since <see cref="LspServer.IdleTimeout"/> (or stuck in their initialize).</summary>
    public void Sweep(DateTime now)
    {
        List<LspServer> servers;
        lock (_gate)
            servers = _servers.Values.Where(t => t.IsCompletedSuccessfully && t.Result.Server is not null).Select(t => t.Result.Server!).ToList();
        foreach (var server in servers)
            server.StopIfIdle(now);
    }

    public async ValueTask DisposeAsync()
    {
        CloseAll();
        await _stop.CancelAsync();
        List<LspServer> servers;
        lock (_gate)
        {
            servers = _servers.Values.Where(t => t.IsCompletedSuccessfully && t.Result.Server is not null).Select(t => t.Result.Server!).ToList();
            _servers.Clear();
        }
        foreach (var server in servers)
            await server.DisposeAsync();
        if (_sweeper is not null)
            try { await _sweeper; } catch { }
    }

    /// <summary>One page's session: its messages, in order, to its server once started.</summary>
    private sealed class Session(LspManager manager, string id) : ILspPeer
    {
        private readonly Channel<string> _inbox = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxQueued) { SingleReader = true });
        private LspServer? _server;
        private int _over;

        public string Id { get; } = id;

        public void Run(string? serverId, string? ptySessionId) => _ = PumpAsync(serverId, ptySessionId);

        public void Enqueue(string data)
        {
            if (!_inbox.Writer.TryWrite(data))
                Close(LspCloseReasons.Overloaded);
        }

        private async Task PumpAsync(string? serverId, string? ptySessionId)
        {
            try
            {
                if (LspCatalog.Find(serverId) is not { } spec)
                {
                    Close(LspCloseReasons.UnknownServer);
                    return;
                }
                if (await manager._place(ptySessionId, manager._stop.Token) is not { } directory)
                {
                    Close(LspCloseReasons.NoPlace);
                    return;
                }
                var (server, reason) = await manager.ServerForAsync(spec, directory);
                if (server is null)
                {
                    Close(reason ?? LspCloseReasons.Failed);
                    return;
                }
                if (Volatile.Read(ref _over) != 0)
                    return;
                _server = server;
                // Ended as soon as it started: nothing would ever close this session
                if (!server.Attach(this))
                {
                    Close(LspCloseReasons.Failed);
                    return;
                }
                // Left while it was being attached
                if (Volatile.Read(ref _over) != 0)
                {
                    server.Detach(this);
                    return;
                }
                manager._log($"Language session {Id} opened on {spec.Id} in {directory}");
                await foreach (var data in _inbox.Reader.ReadAllAsync(manager._stop.Token))
                    await server.FromClientAsync(this, data);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                manager._log($"Language session {Id} failed: {ex.GetType().Name}");
                Close(LspCloseReasons.Failed);
            }
        }

        public Task SendAsync(string json) => Volatile.Read(ref _over) != 0 ? Task.CompletedTask : manager._send(Id, json);

        /// <summary>Over on the agent's side: SideHub is told why.</summary>
        public void Close(string reason)
        {
            if (Interlocked.Exchange(ref _over, 1) != 0)
                return;
            manager._sessions.TryRemove(Id, out _);
            _inbox.Writer.TryComplete();
            _server?.Detach(this);
            _ = manager._closed(Id, reason);
        }

        /// <summary>Over on SideHub's side: nothing to tell it.</summary>
        public void Leave()
        {
            if (Interlocked.Exchange(ref _over, 1) != 0)
                return;
            _inbox.Writer.TryComplete();
            _server?.Detach(this);
        }
    }
}

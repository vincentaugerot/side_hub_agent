using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace SideHub.Agent.Lsp;

/// <summary>One page of SideHub talking to a language server: the browser's end of <c>lsp.open</c>.</summary>
public interface ILspPeer
{
    string Id { get; }
    /// <summary>A message for the page (JSON-RPC text).</summary>
    Task SendAsync(string json);
    /// <summary>The server is gone for this page (<see cref="LspCloseReasons"/>).</summary>
    void Close(string reason);
}

/// <summary>Why the agent closes a session (<c>lsp.closed</c>): the page says it, and starts again when it is asked to.</summary>
public static class LspCloseReasons
{
    /// <summary>The server's program is not on this machine: the « Langages » view offers to install it.</summary>
    public const string NotInstalled = "not-installed";
    /// <summary>The terminal named as the place is gone.</summary>
    public const string NoPlace = "no-place";
    public const string UnknownServer = "unknown-server";
    /// <summary>It did not start, ended before it answered <c>initialize</c>, or did not answer it.</summary>
    public const string Failed = "failed";
    /// <summary>Stopped after <see cref="LspServer.IdleTimeout"/> without a message, or to make room for another one.</summary>
    public const string Idle = "idle";
    /// <summary>The server ended on its own, once initialized.</summary>
    public const string Exited = "exited";
    /// <summary>Too many sessions, or messages coming faster than the server takes them.</summary>
    public const string Overloaded = "overloaded";
}

/// <summary>
/// A language server started in one folder (a place of the explorer), shared by the pages that look at it: it is
/// initialized once, each page's requests are numbered for the server and answered to that page, a document opened by
/// two pages is opened once, and the server outlives its pages for <see cref="IdleTimeout"/> (Roslyn takes a minute or
/// two to load a large solution). Only what <see cref="LspFilter"/> lets through reaches it.
/// </summary>
public sealed class LspServer : IAsyncDisposable
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromMinutes(3);

    private sealed record Pending(ILspPeer Peer, JsonNode? ClientId, string Method);

    private sealed class Document
    {
        public readonly Dictionary<ILspPeer, int> Openers = [];
        public int Version;
    }

    private readonly object _gate = new();
    private readonly Process _process;
    private readonly Func<Func<string, string>?> _mask;
    private readonly Action<string> _log;
    private readonly JsonObject? _initializationOptions;
    private readonly Channel<byte[]> _toServer = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2000) { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly List<ILspPeer> _peers = [];
    private readonly Dictionary<long, Pending> _pending = [];
    private readonly Dictionary<string, Document> _documents = new(StringComparer.Ordinal);
    private readonly List<(ILspPeer Peer, JsonNode? Id)> _waitingInitialize = [];
    private long _nextId;
    private long? _initializeId;
    private long? _shutdownId;
    private JsonObject? _initializeResult;
    private DateTime _initializeSentAt;
    private TaskCompletionSource? _shutdownAnswered;
    private Task? _reader;
    private Task? _writer;
    private Task? _stopping;
    private int _closed;

    public string ServerId { get; }
    public string Directory { get; }
    public DateTime LastActivity { get; private set; } = DateTime.UtcNow;
    public bool HasEnded => Volatile.Read(ref _closed) != 0;
    /// <summary>Raised once the server is gone, whatever the reason.</summary>
    public event Action<LspServer>? Ended;

    private LspServer(string serverId, string directory, Process process, Func<Func<string, string>?> mask, Action<string> log,
        JsonObject? initializationOptions = null)
    {
        _initializationOptions = initializationOptions;
        ServerId = serverId;
        Directory = directory;
        _process = process;
        _mask = mask;
        _log = log;
    }

    /// <summary>Starts the server's process; null with the reason when it cannot (not installed, failed).</summary>
    public static (LspServer? Server, string? Reason) Start(LspServerSpec spec, string directory, ProcessStartInfo psi,
        JsonObject? initializationOptions, Func<Func<string, string>?> mask, Action<string> log)
    {
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                return (null, LspCloseReasons.Failed);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            log($"Language server {spec.Id} did not start in {directory}: {ex.Message}");
            process.Dispose();
            return (null, LspCloseReasons.NotInstalled);
        }
        var server = new LspServer(spec.Id, directory, process, mask, log, initializationOptions);
        // Before Run: a server that ends at once has its process disposed there
        log($"Language server {spec.Id} started in {directory} (pid {process.Id})");
        server.Run();
        return (server, null);
    }

    /// <summary>A server whose standard streams are given (tests: a fake server).</summary>
    public static LspServer ForStreams(string serverId, string directory, Stream fromServer, Stream toServer,
        Func<Func<string, string>?> mask, Action<string> log)
    {
        var server = new LspServer(serverId, directory, null!, mask, log);
        server._reader = server.ReadLoopAsync(fromServer);
        server._writer = server.WriteLoopAsync(toServer);
        return server;
    }

    private void Run()
    {
        // All taken first: the process is disposed as soon as the server ends, which the first read may already see
        var (output, input, errors) = (_process.StandardOutput.BaseStream, _process.StandardInput.BaseStream, _process.StandardError);
        _process.Exited += (_, _) => End(EndedReason(), $"exited with code {ExitCode()}");
        _writer = WriteLoopAsync(input);
        // Its errors are drained, never logged: they may quote the code it reads
        _ = DrainAsync(errors);
        _reader = ReadLoopAsync(output);
    }

    /// <summary>A server that ends before it is initialized failed to start: the page says so, and waits before it tries again.</summary>
    private string EndedReason()
    {
        lock (_gate)
            return _initializeResult is null ? LspCloseReasons.Failed : LspCloseReasons.Exited;
    }

    /// <summary>The exit code for the log, with what the ones of the .NET host mean for csharp-ls.</summary>
    private string ExitCode()
    {
        int code;
        try { code = _process.ExitCode; } catch (InvalidOperationException) { return "?"; }
        return ServerId == LspCatalog.CSharp && code is 131 or 150
            ? $"{code} (the .NET runtime it needs was not found: check DOTNET_ROOT)"
            : code.ToString();
    }

    /// <summary>The server's output is over: its process usually ends right after, and its code says why.</summary>
    private async Task EndOfOutputAsync()
    {
        if (HasEnded)
            return;
        var why = "closed its output";
        if (_process is not null)
        {
            try
            {
                using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _process.WaitForExitAsync(exit.Token);
                why += $", exited with code {ExitCode()}";
            }
            // Still running, or already ended and disposed by its exit
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
        }
        End(EndedReason(), why);
    }

    private static async Task DrainAsync(StreamReader errors)
    {
        var buffer = new char[4096];
        try { while (await errors.ReadAsync(buffer) > 0) { } } catch { /* gone */ }
    }

    // --- Pages ---

    /// <summary>A page joins. False when the server has ended: its pages were closed already, this one would never be.</summary>
    public bool Attach(ILspPeer peer)
    {
        lock (_gate)
        {
            if (HasEnded)
                return false;
            if (!_peers.Contains(peer))
                _peers.Add(peer);
            LastActivity = DateTime.UtcNow;
            return true;
        }
    }

    public int PeerCount
    {
        get { lock (_gate) return _peers.Count; }
    }

    /// <summary>A page left: its documents are closed (unless another page has them open), its requests canceled.</summary>
    public void Detach(ILspPeer peer)
    {
        var writes = new List<JsonObject>();
        lock (_gate)
        {
            if (!_peers.Remove(peer))
                return;
            foreach (var (uri, document) in _documents.ToList())
            {
                if (!document.Openers.Remove(peer) || document.Openers.Count > 0)
                    continue;
                _documents.Remove(uri);
                writes.Add(LspFilter.Notification("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } }));
            }
            foreach (var (id, pending) in _pending.ToList())
            {
                if (pending.Peer != peer)
                    continue;
                _pending.Remove(id);
                writes.Add(LspFilter.Notification("$/cancelRequest", new JsonObject { ["id"] = id }));
            }
            _waitingInitialize.RemoveAll(w => w.Peer == peer);
        }
        foreach (var write in writes)
            Write(write);
    }

    /// <summary>A message of a page. Answers the agent gives itself (refused method, initialize after the first) go back
    /// to it at once; the others are written to the server.</summary>
    public async Task FromClientAsync(ILspPeer peer, string json)
    {
        JsonObject? message;
        try { message = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { message = null; }
        if (message is null)
            return;
        var replies = new List<JsonObject>();
        lock (_gate)
        {
            LastActivity = DateTime.UtcNow;
            HandleClient(peer, message, replies);
        }
        foreach (var reply in replies)
            await peer.SendAsync(reply.ToJsonString());
    }

    private void HandleClient(ILspPeer peer, JsonObject message, List<JsonObject> replies)
    {
        var method = LspFilter.Text(message["method"]);
        var id = message["id"];
        // An answer of the page: the agent answers the server's requests itself
        if (method is null)
            return;
        var parameters = message["params"];

        if (id is not null)
        {
            switch (method)
            {
                case "initialize":
                    Initialize(peer, id, parameters as JsonObject, replies);
                    return;
                // The server is shared and outlives the page: the agent stops it
                case "shutdown":
                    replies.Add(LspFilter.Response(id, null));
                    return;
            }
            if (!LspFilter.Requests.Contains(method))
            {
                replies.Add(LspFilter.ErrorResponse(id, LspFilter.MethodNotFound, $"{method} is not available: the SideHub code explorer is read only."));
                return;
            }
            if (_initializeResult is null)
            {
                replies.Add(LspFilter.ErrorResponse(id, LspFilter.ServerNotInitialized, "The language server is not initialized yet."));
                return;
            }
            if (!LspFilter.ToServer(parameters, Directory))
            {
                replies.Add(LspFilter.ErrorResponse(id, LspFilter.InvalidParams, "Documents are named relative to the folder (root:///)."));
                return;
            }
            var serverId = ++_nextId;
            _pending[serverId] = new Pending(peer, id.DeepClone(), method);
            Write(LspFilter.Request(serverId, method, parameters?.DeepClone()));
            return;
        }

        if (_initializeResult is null)
            return;
        switch (method)
        {
            case "$/cancelRequest":
                var clientId = parameters?["id"];
                var target = _pending.FirstOrDefault(p => p.Value.Peer == peer && JsonNode.DeepEquals(p.Value.ClientId, clientId));
                if (target.Value is not null)
                    Write(LspFilter.Notification("$/cancelRequest", new JsonObject { ["id"] = target.Key }));
                return;
            case "textDocument/didOpen":
                DidOpen(peer, parameters?["textDocument"] as JsonObject);
                return;
            case "textDocument/didChange":
                DidChange(peer, parameters as JsonObject);
                return;
            case "textDocument/didClose":
                DidClose(peer, LspFilter.Text(parameters?["textDocument"]?["uri"]));
                return;
            // initialized: the agent sent it after the first initialize; exit and the rest: not for a shared server
        }
    }

    private void Initialize(ILspPeer peer, JsonNode id, JsonObject? parameters, List<JsonObject> replies)
    {
        if (_initializeResult is not null)
        {
            replies.Add(LspFilter.Response(id, _initializeResult.DeepClone()));
            return;
        }
        _waitingInitialize.Add((peer, id.DeepClone()));
        if (_initializeId is not null)
            return;
        _initializeId = ++_nextId;
        _initializeSentAt = DateTime.UtcNow;
        Write(LspFilter.Request(_initializeId.Value, "initialize", LspFilter.InitializeParams(parameters, Directory, _initializationOptions)));
    }

    private void DidOpen(ILspPeer peer, JsonObject? textDocument)
    {
        var uri = LspFilter.Text(textDocument?["uri"]);
        var text = LspFilter.Text(textDocument?["text"]);
        if (uri is null || text is null || LspFilter.ToFileUri(uri, Directory) is not { } fileUri)
            return;
        if (!_documents.TryGetValue(uri, out var document))
        {
            document = new Document { Version = 1 };
            _documents[uri] = document;
            Write(LspFilter.Notification("textDocument/didOpen", new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["uri"] = fileUri,
                    ["languageId"] = LspFilter.Text(textDocument!["languageId"]) ?? "plaintext",
                    ["version"] = document.Version,
                    ["text"] = text,
                },
            }));
        }
        else
        {
            // Already open for another page: the server takes this page's text, which was read last
            document.Version++;
            Write(LspFilter.Notification("textDocument/didChange", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = fileUri, ["version"] = document.Version },
                ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
            }));
        }
        document.Openers[peer] = document.Openers.GetValueOrDefault(peer) + 1;
    }

    /// <summary>The page read the file again (« Recharger »): the server takes its text. Never an edit of the file.</summary>
    private void DidChange(ILspPeer peer, JsonObject? parameters)
    {
        var uri = LspFilter.Text(parameters?["textDocument"]?["uri"]);
        if (uri is null || !_documents.TryGetValue(uri, out var document) || !document.Openers.ContainsKey(peer)
            || parameters!["contentChanges"] is not JsonArray changes || LspFilter.ToFileUri(uri, Directory) is not { } fileUri)
            return;
        document.Version++;
        Write(LspFilter.Notification("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = fileUri, ["version"] = document.Version },
            ["contentChanges"] = changes.DeepClone(),
        }));
    }

    private void DidClose(ILspPeer peer, string? uri)
    {
        if (uri is null || !_documents.TryGetValue(uri, out var document) || !document.Openers.TryGetValue(peer, out var count))
            return;
        if (count > 1)
            document.Openers[peer] = count - 1;
        else
            document.Openers.Remove(peer);
        if (document.Openers.Count > 0 || LspFilter.ToFileUri(uri, Directory) is not { } fileUri)
            return;
        _documents.Remove(uri);
        Write(LspFilter.Notification("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = fileUri } }));
    }

    // --- The server ---

    private void Write(JsonObject message)
    {
        if (!_toServer.Writer.TryWrite(LspFraming.Frame(message.ToJsonString())))
            End(LspCloseReasons.Overloaded, "took messages slower than they came");
    }

    private async Task WriteLoopAsync(Stream input)
    {
        try
        {
            await foreach (var frame in _toServer.Reader.ReadAllAsync(_stop.Token))
            {
                await input.WriteAsync(frame, _stop.Token);
                await input.FlushAsync(_stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Stopped, or the server is gone: its exit says why
        }
    }

    private async Task ReadLoopAsync(Stream output)
    {
        var framing = new LspFraming(output);
        try
        {
            while (await framing.ReadAsync(_stop.Token) is { } json)
            {
                JsonObject? message;
                try { message = JsonNode.Parse(json) as JsonObject; }
                catch (JsonException) { continue; }
                if (message is not null)
                    await FromServerAsync(message);
            }
            await EndOfOutputAsync();
        }
        catch (InvalidDataException ex)
        {
            End(LspCloseReasons.Failed, ex.Message);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            await EndOfOutputAsync();
        }
    }

    private async Task FromServerAsync(JsonObject message)
    {
        var method = LspFilter.Text(message["method"]);
        var id = message["id"];
        var sends = new List<(ILspPeer Peer, string Json)>();

        // A request of the server: answered by the agent, never by a page
        if (method is not null && id is not null)
        {
            var (result, error) = LspFilter.AnswerServerRequest(method, message["params"], Directory);
            Write(error is null ? LspFilter.Response(id, result) : LspFilter.ErrorResponse(id, LspFilter.MethodNotFound, error));
            return;
        }

        if (method is null)
        {
            if (id is not JsonValue idValue || !idValue.TryGetValue<long>(out var serverId))
                return;
            long? initializeId, shutdownId;
            lock (_gate)
                (initializeId, shutdownId) = (_initializeId, _shutdownId);
            if (serverId == shutdownId)
            {
                _shutdownAnswered?.TrySetResult();
                return;
            }
            if (serverId == initializeId)
            {
                if (message["error"] is not null || message["result"] is not JsonObject result)
                {
                    var error = LspFilter.Text(message["error"]?["message"]);
                    End(LspCloseReasons.Failed, "did not accept initialize" + (error is null ? "" : $" ({error[..Math.Min(error.Length, 200)]})"));
                    return;
                }
                var answer = LspFilter.InitializeResult(result);
                List<(ILspPeer Peer, JsonNode? Id)> waiting;
                lock (_gate)
                {
                    _initializeResult = answer;
                    waiting = [.. _waitingInitialize];
                    _waitingInitialize.Clear();
                }
                Write(LspFilter.Notification("initialized", new JsonObject()));
                _log($"Language server {ServerId} in {Directory} initialized in {(DateTime.UtcNow - _initializeSentAt).TotalSeconds:F1}s");
                foreach (var (peer, clientId) in waiting)
                    await peer.SendAsync(LspFilter.Response(clientId, answer.DeepClone()).ToJsonString());
                return;
            }
            Pending? pending;
            lock (_gate)
            {
                if (_pending.Remove(serverId, out pending) && !_peers.Contains(pending.Peer))
                    pending = null;
            }
            if (pending is null)
                return;
            message["id"] = pending.ClientId?.DeepClone();
            var mask = _mask();
            LspFilter.ToClient(message["result"], Directory, mask);
            LspFilter.ToClient(message["error"], Directory, mask);
            if (LspFilter.LocationRequests.Contains(pending.Method) && message["result"] is { } places)
                await Task.Run(() => LspFilter.AddPreviews(places, Directory, mask));
            await pending.Peer.SendAsync(message.ToJsonString());
            return;
        }

        // A notification: the diagnostics of a document, for the pages that have it open; the rest (logs, progress) stays here
        if (method != "textDocument/publishDiagnostics")
            return;
        LspFilter.ToClient(message["params"], Directory, _mask());
        var uri = LspFilter.Text(message["params"]?["uri"]);
        lock (_gate)
        {
            if (uri is null || !_documents.TryGetValue(uri, out var document))
                return;
            var json = message.ToJsonString();
            sends.AddRange(document.Openers.Keys.Select(peer => (peer, json)));
        }
        foreach (var (peer, json) in sends)
            await peer.SendAsync(json);
    }

    /// <summary>Stops the server when nothing came from a page for <see cref="IdleTimeout"/>, or when its initialize
    /// waits past three minutes. True when it was stopped.</summary>
    public bool StopIfIdle(DateTime now)
    {
        bool initializeStuck;
        lock (_gate)
            initializeStuck = _initializeResult is null && _initializeId is not null && now - _initializeSentAt > InitializeTimeout;
        if (initializeStuck)
        {
            End(LspCloseReasons.Failed, "did not answer initialize in time");
            return true;
        }
        if (now - LastActivity < IdleTimeout)
            return false;
        End(LspCloseReasons.Idle, $"idle for {IdleTimeout.TotalMinutes:F0} min");
        return true;
    }

    /// <summary>Stops the server and closes its pages with <paramref name="reason"/>.</summary>
    public void End(string reason, string why)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        List<ILspPeer> peers;
        lock (_gate)
        {
            peers = [.. _peers];
            _peers.Clear();
            _pending.Clear();
            _documents.Clear();
        }
        _log($"Language server {ServerId} in {Directory} stopped: {why}");
        foreach (var peer in peers)
            peer.Close(reason);
        _stopping = StopProcessAsync();
        Ended?.Invoke(this);
    }

    /// <summary>Asks the server to shut down (3 s), then to exit, and kills what is left of it.</summary>
    private async Task StopProcessAsync()
    {
        if (_process is null)
        {
            await _stop.CancelAsync();
            return;
        }
        try
        {
            if (!_process.HasExited && _initializeResult is not null)
            {
                _shutdownAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_gate)
                    _shutdownId = ++_nextId;
                _toServer.Writer.TryWrite(LspFraming.Frame(LspFilter.Request(_shutdownId.Value, "shutdown", null).ToJsonString()));
                await Task.WhenAny(_shutdownAnswered.Task, Task.Delay(TimeSpan.FromSeconds(3)));
                _toServer.Writer.TryWrite(LspFraming.Frame(LspFilter.Notification("exit", null).ToJsonString()));
                using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _process.WaitForExitAsync(exit.Token); } catch (OperationCanceledException) { }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            await _stop.CancelAsync();
            _process.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        End(LspCloseReasons.Idle, "the agent stops");
        if (_stopping is not null) try { await _stopping; } catch { }
        if (_reader is not null) try { await _reader; } catch { }
        if (_writer is not null) try { await _writer; } catch { }
    }
}

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace SideHub.Agent.Browser;

/// <summary>A DevTools event: its method, its parameters, and the session of the page it comes from (flat mode).</summary>
public sealed record CdpEvent(string Method, JsonElement Params, string? SessionId);

/// <summary>An error the browser answered a command with.</summary>
public sealed class CdpException(string message) : Exception(message);

/// <summary>
/// The agent's own DevTools connection to a terminal's browser, beside Playwright's: commands answered by id, events
/// read in order from <see cref="Events"/> (never handled on the receiving loop, which a handler waiting for an answer
/// would block).
/// </summary>
public sealed class CdpClient : IAsyncDisposable
{
    /// <summary>A frame is ~30 KB, a screenshot of the page a few MB.</summary>
    private const int MaxMessageBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    private readonly ClientWebSocket _ws;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Channel<CdpEvent> _events = Channel.CreateBounded<CdpEvent>(new BoundedChannelOptions(1000)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true,
    });
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _receive;
    private int _nextId;

    private CdpClient(ClientWebSocket ws) => _ws = ws;

    public static async Task<CdpClient> ConnectAsync(Uri url, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        try
        {
            await ws.ConnectAsync(url, ct);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
        var client = new CdpClient(ws);
        client._receive = Task.Run(client.ReceiveLoopAsync);
        return client;
    }

    public ChannelReader<CdpEvent> Events => _events.Reader;

    /// <summary>Sends a command (to a page when <paramref name="sessionId"/> is given) and waits for its result.</summary>
    public async Task<JsonElement> SendAsync(string method, JsonObject? parameters = null, string? sessionId = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
        if (sessionId is not null)
            message["sessionId"] = sessionId;
        try
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                await _ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            timeout.CancelAfter(CommandTimeout);
            return await answer.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CdpException($"{method}: no answer");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                var result = await _ws.ReceiveAsync(buffer, _stop.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                if (message.Length + result.Count > MaxMessageBytes)
                    break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                    continue;
                Dispatch(message.GetBuffer().AsSpan(0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException) { }
        finally
        {
            _events.Writer.TryComplete();
            foreach (var pending in _pending.Values)
                pending.TrySetException(new CdpException("the browser connection closed"));
        }
    }

    private void Dispatch(ReadOnlySpan<byte> json)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }
        if (root.TryGetProperty("id", out var idElement) && idElement.TryGetInt32(out var id))
        {
            if (!_pending.TryGetValue(id, out var answer))
                return;
            if (root.TryGetProperty("error", out var error))
                answer.TrySetException(new CdpException(error.TryGetProperty("message", out var text) ? text.GetString() ?? "error" : "error"));
            else
                answer.TrySetResult(root.TryGetProperty("result", out var result) ? result : default);
            return;
        }
        if (root.TryGetProperty("method", out var method) && method.GetString() is { } name)
            _events.Writer.TryWrite(new CdpEvent(name,
                root.TryGetProperty("params", out var parameters) ? parameters : default,
                root.TryGetProperty("sessionId", out var session) ? session.GetString() : null));
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token);
            }
        }
        catch { /* closing */ }
        if (_receive is not null)
            try { await _receive; } catch { /* stopped */ }
        _ws.Dispose();
        _stop.Dispose();
        _sendLock.Dispose();
    }
}

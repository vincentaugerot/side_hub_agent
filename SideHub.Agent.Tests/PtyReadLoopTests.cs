using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace SideHub.Agent.Tests;

/// <summary>
/// The connection drops while a terminal prints: the output that could not be sent is only missing on the screen of the
/// moment. The terminal is still read, so its history, its health check and its exit go on.
/// </summary>
[Collection(nameof(ConsoleOutputCollection))]
public sealed class PtyReadLoopTests : IDisposable
{
    /// <summary>Speaks the protocol of pty-helper/index.js without node-pty: prints its input back, "exit" ends it.</summary>
    private const string FakeHelper = """
        const send = message => console.log(JSON.stringify(message));
        require('readline').createInterface({ input: process.stdin }).on('line', line => {
          const message = JSON.parse(line);
          if (message.type === 'start') send({ type: 'started', shell: message.shell });
          if (message.type === 'ping') send({ type: 'pong', id: message.id });
          if (message.type === 'stop') process.exit(0);
          if (message.type === 'input' && message.data === 'exit') send({ type: 'exit', exitCode: 3 });
          else if (message.type === 'input') send({ type: 'output', data: message.data });
        }).on('close', () => process.exit(0));
        send({ type: 'ready' });
        """;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _directory = Directory.CreateTempSubdirectory("sidehub-pty-read-loop-").FullName;
    private readonly string _helper;
    private readonly TextWriter _stdout = Console.Out;
    private readonly StringWriter _written = new();
    private readonly TextWriter _output;

    public PtyReadLoopTests()
    {
        _helper = Path.Combine(_directory, "helper.cjs");
        File.WriteAllText(_helper, FakeHelper);
        Console.SetOut(_output = TextWriter.Synchronized(_written));
    }

    public void Dispose()
    {
        Console.SetOut(_stdout);
        Directory.Delete(_directory, recursive: true);
    }

    private string Output
    {
        // The synchronized writer locks on itself
        get { lock (_output) return _written.ToString(); }
    }

    private static async Task WaitUntilAsync(Func<bool> reached, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!reached())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not seen: {what}");
            await Task.Delay(20);
        }
    }

    public static TheoryData<string> SendFailures => [nameof(ObjectDisposedException), nameof(WebSocketException), nameof(OperationCanceledException)];

    private static Exception Failure(string name) => name switch
    {
        nameof(ObjectDisposedException) => new ObjectDisposedException("ClientWebSocket"),
        nameof(WebSocketException) => new WebSocketException(WebSocketError.ConnectionClosedPrematurely),
        _ => new OperationCanceledException("Aborted"),
    };

    [Theory]
    [MemberData(nameof(SendFailures))]
    public async Task Output_that_could_not_be_sent_does_not_stop_the_reading_of_the_terminal(string failure)
    {
        var sent = new List<string>();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var executor = new NodePtyExecutor(_directory, _helper);
        await executor.StartAsync("sh", data =>
        {
            if (data == "cut")
                throw Failure(failure);
            lock (sent) sent.Add(data);
            return Task.CompletedTask;
        }, code =>
        {
            exited.TrySetResult(code);
            return Task.CompletedTask;
        });

        await executor.WriteAsync("cut");
        await executor.WriteAsync("after");

        await WaitUntilAsync(() => { lock (sent) return sent.Contains("after"); }, "the output after the cut");
        // The output of the cut is in the history the terminal is replayed from
        Assert.Equal("cutafter", executor.GetBufferedOutput());
        Assert.True(await executor.IsHealthyAsync(Patience));
        await executor.WriteAsync("exit");
        Assert.Equal(3, await exited.Task.WaitAsync(Patience));
        Assert.Contains("[NodePty] Output not sent", Output);
        Assert.DoesNotContain("Read error", Output);
    }

    [Fact]
    public async Task Stopping_a_terminal_is_not_logged_as_a_read_error()
    {
        for (var i = 0; i < 5; i++)
        {
            var executor = new NodePtyExecutor(_directory, _helper);
            await executor.StartAsync("sh", _ => Task.CompletedTask, _ => Task.CompletedTask);
            await executor.DisposeAsync();
        }

        Assert.DoesNotContain("Read error", Output);
    }

    [Fact]
    public async Task Stopping_a_terminal_lets_the_helper_end_its_processes()
    {
        // The helper gives the CLI 1.5 s before it kills it: cut short, the CLI would outlive its terminal
        var ended = Path.Combine(_directory, "ended");
        var helper = Path.Combine(_directory, "slow-helper.cjs");
        File.WriteAllText(helper, FakeHelper.Replace("if (message.type === 'stop') process.exit(0);",
            $"if (message.type === 'stop') setTimeout(() => {{ require('fs').writeFileSync({System.Text.Json.JsonSerializer.Serialize(ended)}, ''); process.exit(0); }}, 1600);"));
        var executor = new NodePtyExecutor(_directory, helper);
        await executor.StartAsync("sh", _ => Task.CompletedTask, _ => Task.CompletedTask);

        await executor.DisposeAsync();

        Assert.True(File.Exists(ended));
    }

    [Fact]
    public async Task Stopping_the_agent_during_a_send_ends_the_reading_quietly()
    {
        using var stop = new CancellationTokenSource();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var executor = new NodePtyExecutor(_directory, _helper);
        await executor.StartAsync("sh", async _ =>
        {
            Interlocked.Increment(ref calls);
            sending.TrySetResult();
            await Task.Delay(Timeout.Infinite, stop.Token);
        }, _ => Task.CompletedTask, ct: stop.Token);

        await executor.WriteAsync("one");
        await executor.WriteAsync("two");
        await sending.Task.WaitAsync(Patience);
        stop.Cancel();

        Assert.False(await executor.IsHealthyAsync(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(1, calls);
        Assert.DoesNotContain("not sent", Output);
        Assert.DoesNotContain("Read error", Output);
    }

    /// <summary>
    /// A server that takes the handshake and reads nothing more: the first message fills the socket and stays in flight,
    /// the second waits for its turn. The socket is then aborted, as the heartbeat does, or released, as the reconnection does.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_socket_cut_during_a_send_is_a_send_that_failed_not_an_exception(bool abort)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var socket = new ClientWebSocket();
        var connecting = socket.ConnectAsync(new Uri($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"), CancellationToken.None);
        using var server = await listener.AcceptTcpClientAsync();
        await AnswerHandshakeAsync(server.GetStream());
        await connecting.WaitAsync(Patience);
        await using var client = new WebSocketClient(new AgentConfig { AgentId = $"test-{Guid.NewGuid():N}", Name = "test" },
            new CommandExecutor(_directory), _directory, "test", Path.Combine(_directory, "run"));
        typeof(WebSocketClient).GetField("_ws", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, socket);
        var trySend = typeof(WebSocketClient).GetMethod("TrySendAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(string));
        Task<bool> Send(string message) => (Task<bool>)trySend.Invoke(client, [message, CancellationToken.None])!;

        var inFlight = Send(new string('x', 32 * 1024 * 1024));
        var waiting = Send("next");
        await Task.Delay(200);
        Assert.False(inFlight.IsCompleted);
        Assert.False(waiting.IsCompleted);
        if (abort)
            socket.Abort();
        else
            socket.Dispose();

        Assert.False(await inFlight.WaitAsync(Patience));
        Assert.False(await waiting.WaitAsync(Patience));
    }

    private static async Task AnswerHandshakeAsync(NetworkStream stream)
    {
        var request = new StringBuilder();
        var buffer = new byte[4096];
        while (!request.ToString().Contains("\r\n\r\n"))
            request.Append(Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer)));
        var key = request.ToString().Split("\r\n").Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim();
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
    }
}

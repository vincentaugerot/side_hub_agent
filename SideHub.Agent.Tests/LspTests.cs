using System.IO.Pipelines;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SideHub.Agent.Lsp;

namespace SideHub.Agent.Tests;

/// <summary>
/// The language servers of the code explorer (lot 4): only what navigates passes, paths stay relative to the folder on
/// SideHub's side, one server is shared by the pages that look at the same folder.
/// </summary>
public sealed class LspTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sidehub-lsp-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string FileUri(string relative) => new Uri(Path.Combine(_root, relative)).AbsoluteUri;

    // --- Framing ---

    [Fact]
    public async Task A_frame_reads_back_as_the_message_it_carries()
    {
        var stream = new MemoryStream();
        stream.Write(LspFraming.Frame("{\"a\":\"é\"}"));
        stream.Write(LspFraming.Frame("{}"));
        stream.Position = 0;
        var framing = new LspFraming(stream);

        Assert.Equal("{\"a\":\"é\"}", await framing.ReadAsync(CancellationToken.None));
        Assert.Equal("{}", await framing.ReadAsync(CancellationToken.None));
        Assert.Null(await framing.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_message_without_length_is_refused()
    {
        var framing = new LspFraming(new MemoryStream("Content-Type: x\r\n\r\n{}"u8.ToArray()));
        await Assert.ThrowsAsync<InvalidDataException>(() => framing.ReadAsync(CancellationToken.None));
    }

    // --- Paths ---

    [Fact]
    public void A_path_relative_to_the_folder_becomes_the_servers_uri_and_back()
    {
        var fileUri = LspFilter.ToFileUri("root:///src/my%20app/x.ts", _root);

        Assert.Equal(FileUri("src/my app/x.ts"), fileUri);
        Assert.Equal("root:///src/my%20app/x.ts", LspFilter.ToRootUri(fileUri!, _root));
        Assert.Equal(LspFilter.FolderUri(_root), LspFilter.ToFileUri("root:///", _root));
    }

    [Theory]
    [InlineData("root:///../etc/passwd")]
    [InlineData("root:///src/%2E%2E/%2E%2E/x")]
    [InlineData("file:///etc/passwd")]
    public void A_path_that_leaves_the_folder_or_names_the_machine_does_not_pass(string uri)
    {
        var message = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
        Assert.False(LspFilter.ToServer(message, _root));
    }

    [Fact]
    public void A_place_outside_the_folder_keeps_its_uri_and_a_text_is_masked()
    {
        var outside = new Uri(Path.Combine(Path.GetTempPath(), "lib.d.ts")).AbsoluteUri;
        var message = new JsonObject
        {
            ["a"] = new JsonObject { ["uri"] = FileUri("src/a.ts") },
            ["b"] = new JsonArray(outside, "token s3cr3t here"),
        };

        LspFilter.ToClient(message, _root, text => text.Replace("s3cr3t", "***"));

        Assert.Equal("root:///src/a.ts", message["a"]!["uri"]!.GetValue<string>());
        Assert.Equal(outside, message["b"]![0]!.GetValue<string>());
        Assert.Equal("token *** here", message["b"]![1]!.GetValue<string>());
    }

    // --- initialize ---

    [Fact]
    public void Initialize_gets_the_folder_as_its_root_and_no_dynamic_registration_nor_workspace_edit()
    {
        var fromPage = JsonNode.Parse("""
            { "processId": null, "rootUri": null, "initializationOptions": { "x": 1 },
              "capabilities": { "textDocument": { "hover": { "dynamicRegistration": true } },
                                "workspace": { "applyEdit": true, "workspaceEdit": { "documentChanges": true } } } }
            """)!.AsObject();

        var parameters = LspFilter.InitializeParams(fromPage, _root);

        Assert.Equal(Environment.ProcessId, parameters["processId"]!.GetValue<int>());
        Assert.Equal(LspFilter.FolderUri(_root), parameters["rootUri"]!.GetValue<string>());
        Assert.Equal(LspFilter.FolderUri(_root), parameters["workspaceFolders"]![0]!["uri"]!.GetValue<string>());
        Assert.False(parameters["capabilities"]!["textDocument"]!["hover"]!["dynamicRegistration"]!.GetValue<bool>());
        Assert.False(parameters["capabilities"]!["workspace"]!["applyEdit"]!.GetValue<bool>());
        Assert.Null(parameters["capabilities"]!["workspace"]!["workspaceEdit"]);
        Assert.Null(parameters["initializationOptions"]);
    }

    [Fact]
    public void The_servers_capabilities_keep_only_what_navigates()
    {
        var result = JsonNode.Parse("""
            { "capabilities": { "textDocumentSync": 2, "hoverProvider": true, "definitionProvider": true, "referencesProvider": true,
                                "renameProvider": true, "codeActionProvider": true, "documentFormattingProvider": true,
                                "completionProvider": {}, "executeCommandProvider": { "commands": ["x"] } },
              "serverInfo": { "name": "ts" } }
            """)!.AsObject();

        var kept = LspFilter.InitializeResult(result);

        Assert.Equal(["textDocumentSync", "hoverProvider", "definitionProvider", "referencesProvider"],
            kept["capabilities"]!.AsObject().Select(p => p.Key));
        Assert.Equal("ts", kept["serverInfo"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void The_agent_answers_the_servers_requests_and_refuses_a_workspace_edit()
    {
        var (configuration, _) = LspFilter.AnswerServerRequest("workspace/configuration",
            JsonNode.Parse("""{ "items": [{}, {}] }"""), _root);
        var (edit, _) = LspFilter.AnswerServerRequest("workspace/applyEdit", null, _root);
        var (_, unknown) = LspFilter.AnswerServerRequest("workspace/somethingElse", null, _root);

        Assert.Equal(2, configuration!.AsArray().Count);
        Assert.False(edit!["applied"]!.GetValue<bool>());
        Assert.NotNull(unknown);
    }

    [Fact]
    public void A_place_found_gets_its_line_masked_but_not_in_a_file_that_may_hold_secrets()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "src", "a.ts"), "line one\n  export const key = 's3cr3t';\n");
        File.WriteAllText(Path.Combine(_root, ".env"), "KEY=s3cr3t\n");
        var result = JsonNode.Parse("""
            [ { "uri": "root:///src/a.ts", "range": { "start": { "line": 1, "character": 15 }, "end": { "line": 1, "character": 18 } } },
              { "uri": "root:///.env", "range": { "start": { "line": 0, "character": 0 }, "end": { "line": 0, "character": 3 } } } ]
            """);

        LspFilter.AddPreviews(result, _root, text => text.Replace("s3cr3t", "***"));

        Assert.Equal("export const key = '***';", result![0]!["sidehubPreview"]!.GetValue<string>());
        Assert.Null(result[1]!["sidehubPreview"]);
    }

    // --- A shared server ---

    /// <summary>A page: what the server sent it, and whether it was closed.</summary>
    private sealed class Peer(string id) : ILspPeer
    {
        public readonly Channel<JsonObject> Received = Channel.CreateUnbounded<JsonObject>();
        public string? ClosedWith;
        public string Id { get; } = id;

        public Task SendAsync(string json)
        {
            Received.Writer.TryWrite(JsonNode.Parse(json)!.AsObject());
            return Task.CompletedTask;
        }

        public void Close(string reason) => ClosedWith = reason;

        public async Task<JsonObject> NextAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await Received.Reader.ReadAsync(timeout.Token);
        }
    }

    /// <summary>The server's side of its standard streams.</summary>
    private sealed class FakeServer
    {
        private readonly Pipe _toAgent = new();
        private readonly Pipe _fromAgent = new();
        private readonly LspFraming _reader;

        public FakeServer() => _reader = new LspFraming(_fromAgent.Reader.AsStream());

        public Stream AgentReads => _toAgent.Reader.AsStream();
        public Stream AgentWrites => _fromAgent.Writer.AsStream();

        public async Task<JsonObject> NextAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return JsonNode.Parse((await _reader.ReadAsync(timeout.Token))!)!.AsObject();
        }

        public void CloseOutput() => _toAgent.Writer.Complete();

        public async Task SendAsync(string json)
        {
            await _toAgent.Writer.WriteAsync(LspFraming.Frame(json));
            await _toAgent.Writer.FlushAsync();
        }
    }

    private async Task<(LspServer Server, FakeServer Fake, Peer A, Peer B)> InitializedAsync()
    {
        var fake = new FakeServer();
        var server = LspServer.ForStreams("typescript", _root, fake.AgentReads, fake.AgentWrites, () => null, _ => { });
        Peer a = new("a"), b = new("b");
        server.Attach(a);
        server.Attach(b);
        await server.FromClientAsync(a, """{ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": { "capabilities": {} } }""");
        var initialize = await fake.NextAsync();
        Assert.Equal("initialize", initialize["method"]!.GetValue<string>());
        Assert.Equal(LspFilter.FolderUri(_root), initialize["params"]!["rootUri"]!.GetValue<string>());
        await fake.SendAsync($$"""{ "jsonrpc": "2.0", "id": {{initialize["id"]!.ToJsonString()}}, "result": { "capabilities": { "hoverProvider": true, "renameProvider": true } } }""");
        Assert.Equal("initialized", (await fake.NextAsync())["method"]!.GetValue<string>());
        var answer = await a.NextAsync();
        Assert.Equal(1, answer["id"]!.GetValue<int>());
        Assert.Null(answer["result"]!["capabilities"]!["renameProvider"]);
        return (server, fake, a, b);
    }

    [Fact]
    public async Task A_second_page_is_initialized_by_the_agent_without_the_server()
    {
        var (server, fake, _, b) = await InitializedAsync();

        await server.FromClientAsync(b, """{ "jsonrpc": "2.0", "id": 7, "method": "initialize", "params": {} }""");
        await server.FromClientAsync(b, """{ "jsonrpc": "2.0", "method": "initialized", "params": {} }""");
        await server.FromClientAsync(b, """{ "jsonrpc": "2.0", "id": 8, "method": "textDocument/hover", "params": { "textDocument": { "uri": "root:///a.ts" }, "position": { "line": 0, "character": 0 } } }""");

        var answer = await b.NextAsync();
        Assert.Equal(7, answer["id"]!.GetValue<int>());
        Assert.True(answer["result"]!["capabilities"]!["hoverProvider"]!.GetValue<bool>());
        // The next thing the server gets is the hover: neither the second initialize nor its initialized
        var hover = await fake.NextAsync();
        Assert.Equal("textDocument/hover", hover["method"]!.GetValue<string>());
        Assert.Equal(FileUri("a.ts"), hover["params"]!["textDocument"]!["uri"]!.GetValue<string>());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task A_request_that_edits_is_refused_by_the_agent()
    {
        var (server, _, a, _) = await InitializedAsync();

        await server.FromClientAsync(a, """{ "jsonrpc": "2.0", "id": 2, "method": "textDocument/rename", "params": {} }""");
        await server.FromClientAsync(a, """{ "jsonrpc": "2.0", "id": 3, "method": "textDocument/hover", "params": { "textDocument": { "uri": "file:///etc/passwd" } } }""");

        var rename = await a.NextAsync();
        Assert.Equal(LspFilter.MethodNotFound, rename["error"]!["code"]!.GetValue<int>());
        var absolute = await a.NextAsync();
        Assert.Equal(LspFilter.InvalidParams, absolute["error"]!["code"]!.GetValue<int>());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Each_page_gets_the_answer_to_its_own_request_with_the_line_found()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "src", "b.ts"), "export class Thing {}\n");
        var (server, fake, a, b) = await InitializedAsync();
        const string definition = """{ "jsonrpc": "2.0", "id": 5, "method": "textDocument/definition", "params": { "textDocument": { "uri": "root:///src/a.ts" }, "position": { "line": 0, "character": 3 } } }""";

        await server.FromClientAsync(a, definition);
        await server.FromClientAsync(b, definition);
        var first = await fake.NextAsync();
        var second = await fake.NextAsync();
        Assert.NotEqual(first["id"]!.ToJsonString(), second["id"]!.ToJsonString());
        var location = $$"""[ { "uri": "{{FileUri("src/b.ts")}}", "range": { "start": { "line": 0, "character": 13 }, "end": { "line": 0, "character": 18 } } } ]""";
        await fake.SendAsync($$"""{ "jsonrpc": "2.0", "id": {{second["id"]!.ToJsonString()}}, "result": {{location}} }""");
        await fake.SendAsync($$"""{ "jsonrpc": "2.0", "id": {{first["id"]!.ToJsonString()}}, "result": {{location}} }""");

        foreach (var peer in new[] { a, b })
        {
            var answer = await peer.NextAsync();
            Assert.Equal(5, answer["id"]!.GetValue<int>());
            Assert.Equal("root:///src/b.ts", answer["result"]![0]!["uri"]!.GetValue<string>());
            Assert.Equal("export class Thing {}", answer["result"]![0]!["sidehubPreview"]!.GetValue<string>());
        }
        await server.DisposeAsync();
    }

    [Fact]
    public async Task A_document_open_in_two_pages_is_closed_for_the_server_when_both_closed_it()
    {
        var (server, fake, a, b) = await InitializedAsync();
        const string open = """{ "jsonrpc": "2.0", "method": "textDocument/didOpen", "params": { "textDocument": { "uri": "root:///x.ts", "languageId": "typescript", "version": 3, "text": "let x = 1;" } } }""";
        const string close = """{ "jsonrpc": "2.0", "method": "textDocument/didClose", "params": { "textDocument": { "uri": "root:///x.ts" } } }""";

        await server.FromClientAsync(a, open);
        await server.FromClientAsync(b, open);
        await server.FromClientAsync(a, close);
        await server.FromClientAsync(b, close);

        var opened = await fake.NextAsync();
        Assert.Equal("textDocument/didOpen", opened["method"]!.GetValue<string>());
        Assert.Equal(1, opened["params"]!["textDocument"]!["version"]!.GetValue<int>());
        var again = await fake.NextAsync();
        Assert.Equal("textDocument/didChange", again["method"]!.GetValue<string>());
        Assert.Equal(2, again["params"]!["textDocument"]!["version"]!.GetValue<int>());
        var closed = await fake.NextAsync();
        Assert.Equal("textDocument/didClose", closed["method"]!.GetValue<string>());
        Assert.Equal(FileUri("x.ts"), closed["params"]!["textDocument"]!["uri"]!.GetValue<string>());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task The_diagnostics_of_a_document_go_to_the_pages_that_have_it_open()
    {
        var (server, fake, a, b) = await InitializedAsync();
        await server.FromClientAsync(a, """{ "jsonrpc": "2.0", "method": "textDocument/didOpen", "params": { "textDocument": { "uri": "root:///x.ts", "languageId": "typescript", "version": 1, "text": "" } } }""");
        await fake.NextAsync();

        await fake.SendAsync($$"""{ "jsonrpc": "2.0", "method": "window/logMessage", "params": { "message": "{{_root}}" } }""");
        await fake.SendAsync($$"""{ "jsonrpc": "2.0", "method": "textDocument/publishDiagnostics", "params": { "uri": "{{FileUri("x.ts")}}", "diagnostics": [] } }""");

        var diagnostics = await a.NextAsync();
        Assert.Equal("root:///x.ts", diagnostics["params"]!["uri"]!.GetValue<string>());
        Assert.False(b.Received.Reader.TryRead(out _));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task The_servers_requests_are_answered_by_the_agent()
    {
        var (server, fake, a, _) = await InitializedAsync();

        await fake.SendAsync("""{ "jsonrpc": "2.0", "id": 40, "method": "workspace/applyEdit", "params": { "edit": {} } }""");

        var answer = await fake.NextAsync();
        Assert.Equal(40, answer["id"]!.GetValue<int>());
        Assert.False(answer["result"]!["applied"]!.GetValue<bool>());
        Assert.False(a.Received.Reader.TryRead(out _));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task An_idle_server_stops_and_closes_its_pages()
    {
        var (server, _, a, b) = await InitializedAsync();

        Assert.False(server.StopIfIdle(DateTime.UtcNow.AddMinutes(14)));
        Assert.True(server.StopIfIdle(DateTime.UtcNow.AddMinutes(16)));

        Assert.Equal(LspCloseReasons.Idle, a.ClosedWith);
        Assert.Equal(LspCloseReasons.Idle, b.ClosedWith);
        Assert.True(server.HasEnded);
        await server.DisposeAsync();
    }

    // --- A server that ends as soon as it starts ---

    private static LspServer StartShell(string command, Action<string> log)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", command },
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var (server, reason) = LspServer.Start(LspCatalog.Find(LspCatalog.CSharp)!, Path.GetTempPath(), psi, null, () => null, log);
        Assert.Null(reason);
        return server!;
    }

    private static async Task EndedAsync(LspServer server)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!server.HasEnded)
            await Task.Delay(5, timeout.Token);
    }

    [Fact]
    public async Task A_server_that_exits_at_once_fails_its_page_or_refuses_it()
    {
        if (OperatingSystem.IsWindows())
            return;
        for (var i = 0; i < 50; i++)
        {
            var server = StartShell("exit 1", _ => { });
            var page = new Peer("a");
            var attached = server.Attach(page);
            await EndedAsync(server);
            await server.DisposeAsync();

            Assert.Equal(attached ? LspCloseReasons.Failed : null, page.ClosedWith);
            Assert.False(server.Attach(new Peer("b")));
        }
    }

    [Theory]
    [InlineData("exit 131", "exited with code 131 (the .NET runtime it needs was not found: check DOTNET_ROOT)")]
    [InlineData("exec 1>&-; sleep 0.2; exit 3", "exited with code 3")]
    public async Task The_log_says_the_code_a_server_ended_with(string command, string expected)
    {
        if (OperatingSystem.IsWindows())
            return;
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var server = StartShell(command, log.Enqueue);
        await EndedAsync(server);
        await server.DisposeAsync();

        Assert.Equal(2, log.Count);
        Assert.Contains(" started in ", log.First());
        Assert.EndsWith(expected, log.Last());
    }

    [Fact]
    public async Task A_server_that_ends_once_initialized_exited()
    {
        var (server, fake, a, _) = await InitializedAsync();

        fake.CloseOutput();
        await EndedAsync(server);
        await server.DisposeAsync();

        Assert.Equal(LspCloseReasons.Exited, a.ClosedWith);
    }

    // --- DOTNET_ROOT ---

    private string DotnetFolder(string name, bool runtime = true)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(runtime ? Path.Combine(folder, "host", "fxr") : folder);
        File.WriteAllText(Path.Combine(folder, "dotnet"), "");
        return folder;
    }

    private static string? DotnetRoot(string? dotnet, string home, string? known = null)
    {
        var environment = new Dictionary<string, string?>();
        if (known is not null)
            environment["DOTNET_ROOT"] = known;
        LspCatalog.AddDotnetRoot(environment, dotnet, home);
        return environment.GetValueOrDefault("DOTNET_ROOT");
    }

    [Fact]
    public void The_dotnet_root_is_the_folder_of_the_dotnet_found_else_the_one_of_the_home()
    {
        var installed = DotnetFolder("installed");
        var inHome = DotnetFolder(Path.Combine("home", ".dotnet"));
        var noRuntime = DotnetFolder("bin", runtime: false);
        var home = Path.Combine(_root, "home");

        Assert.Equal(installed, DotnetRoot(Path.Combine(installed, "dotnet"), home));
        Assert.Equal(inHome, DotnetRoot(Path.Combine(noRuntime, "dotnet"), home));
        Assert.Equal(inHome, DotnetRoot(null, home));
        Assert.Null(DotnetRoot(Path.Combine(noRuntime, "dotnet"), _root));
        Assert.Null(DotnetRoot(null, _root));
        Assert.Equal("/opt/dotnet", DotnetRoot(Path.Combine(installed, "dotnet"), home, known: "/opt/dotnet"));
    }

    [Fact]
    public void The_dotnet_root_follows_the_link_of_the_path()
    {
        if (OperatingSystem.IsWindows())
            return;
        var installed = DotnetFolder("installed");
        var link = Path.Combine(DotnetFolder("bin", runtime: false), "dotnet-link");
        File.CreateSymbolicLink(link, Path.Combine(installed, "dotnet"));

        Assert.Equal(installed, DotnetRoot(link, _root));
    }

    // --- Sessions ---

    private sealed class Relay
    {
        public readonly Channel<(string Session, string Json)> Sent = Channel.CreateUnbounded<(string, string)>();
        public readonly Channel<(string Session, string Reason)> Closed = Channel.CreateUnbounded<(string, string)>();

        public async Task<(string Session, string Reason)> ClosedAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await Closed.Reader.ReadAsync(timeout.Token);
        }
    }

    private LspManager Manager(Relay relay, LspManager.ServerStarter start, string? place = "") => new(
        (_, _) => Task.FromResult(place is null ? null : _root),
        start,
        (session, json) => { relay.Sent.Writer.TryWrite((session, json)); return Task.CompletedTask; },
        (session, reason) => { relay.Closed.Writer.TryWrite((session, reason)); return Task.CompletedTask; },
        _ => { });

    [Fact]
    public async Task A_session_says_why_it_cannot_open()
    {
        var relay = new Relay();
        await using var manager = Manager(relay, (_, _, _) => Task.FromResult<(LspServer?, string?)>((null, LspCloseReasons.NotInstalled)));
        await using var noPlace = Manager(relay, (_, _, _) => throw new InvalidOperationException(), place: null);

        manager.Open("s1", "nope", null);
        Assert.Equal(("s1", LspCloseReasons.UnknownServer), await relay.ClosedAsync());
        manager.Open("s2", LspCatalog.CSharp, null);
        Assert.Equal(("s2", LspCloseReasons.NotInstalled), await relay.ClosedAsync());
        noPlace.Open("s3", LspCatalog.TypeScript, "gone");
        Assert.Equal(("s3", LspCloseReasons.NoPlace), await relay.ClosedAsync());
        Assert.Equal(0, manager.SessionCount);
    }

    [Fact]
    public async Task A_session_on_a_server_already_ended_is_told_it_failed()
    {
        var relay = new Relay();
        await using var manager = Manager(relay, async (spec, directory, _) =>
        {
            var server = LspServer.ForStreams(spec.Id, directory, new MemoryStream(), new MemoryStream(), () => null, _ => { });
            await EndedAsync(server);
            return (server, null);
        });

        manager.Open("s1", LspCatalog.CSharp, null);

        Assert.Equal(("s1", LspCloseReasons.Failed), await relay.ClosedAsync());
        Assert.Equal(0, manager.SessionCount);
    }

    [Fact]
    public async Task Two_sessions_on_one_folder_share_one_server_and_their_first_messages_wait_for_it()
    {
        var relay = new Relay();
        var fake = new FakeServer();
        var started = 0;
        var gate = new TaskCompletionSource();
        await using var manager = Manager(relay, async (spec, directory, _) =>
        {
            Interlocked.Increment(ref started);
            await gate.Task;
            return (LspServer.ForStreams(spec.Id, directory, fake.AgentReads, fake.AgentWrites, () => null, _ => { }), null);
        });

        manager.Open("s1", LspCatalog.TypeScript, null);
        manager.Message("s1", """{ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {} }""");
        manager.Open("s2", LspCatalog.TypeScript, null);
        manager.Message("s2", """{ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {} }""");
        gate.SetResult();

        var initialize = await fake.NextAsync();
        Assert.Equal("initialize", initialize["method"]!.GetValue<string>());
        await fake.SendAsync($$"""{ "jsonrpc": "2.0", "id": {{initialize["id"]!.ToJsonString()}}, "result": { "capabilities": {} } }""");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var answered = new[] { await relay.Sent.Reader.ReadAsync(timeout.Token), await relay.Sent.Reader.ReadAsync(timeout.Token) };
        Assert.Equal(["s1", "s2"], answered.Select(s => s.Session).Order());
        Assert.Equal(1, started);
    }
}

/// <summary>With a real typescript-language-server on the PATH (skipped without it): a definition in another file.</summary>
public sealed class LspTypeScriptTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sidehub-lsp-ts-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task The_definition_of_an_imported_class_is_found_in_its_file()
    {
        if (OperatingSystem.IsWindows() || ExecutableResolver.Resolve("typescript-language-server") is null)
            return;
        File.WriteAllText(Path.Combine(_root, "tsconfig.json"), "{ \"compilerOptions\": { \"module\": \"esnext\", \"moduleResolution\": \"bundler\" } }\n");
        File.WriteAllText(Path.Combine(_root, "b.ts"), "export class Thing {}\n");
        File.WriteAllText(Path.Combine(_root, "a.ts"), "import { Thing } from './b';\nconst t = new Thing();\n");
        var sent = Channel.CreateUnbounded<string>();
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var manager = new LspManager(
            (_, _) => Task.FromResult<string?>(_root),
            LspManager.ProcessStarter(() => null, log.Enqueue),
            (_, json) => { sent.Writer.TryWrite(json); return Task.CompletedTask; },
            (_, reason) => { sent.Writer.TryWrite("closed:" + reason); return Task.CompletedTask; },
            log.Enqueue);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        async Task<JsonObject> AnswerAsync(int id)
        {
            while (true)
            {
                var json = await sent.Reader.ReadAsync(timeout.Token);
                Assert.False(json.StartsWith("closed:"), json + ": " + string.Join(" | ", log));
                var message = JsonNode.Parse(json)!.AsObject();
                if (message["id"]?.GetValue<int>() == id)
                    return message;
            }
        }

        manager.Open("s", LspCatalog.TypeScript, null);
        manager.Message("s", """{ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": { "capabilities": {} } }""");
        Assert.NotNull((await AnswerAsync(1))["result"]!["capabilities"]!["definitionProvider"]);
        manager.Message("s", """{ "jsonrpc": "2.0", "method": "initialized", "params": {} }""");
        manager.Message("s", """{ "jsonrpc": "2.0", "method": "textDocument/didOpen", "params": { "textDocument": { "uri": "root:///a.ts", "languageId": "typescript", "version": 1, "text": "import { Thing } from './b';\nconst t = new Thing();\n" } } }""");
        manager.Message("s", """{ "jsonrpc": "2.0", "id": 2, "method": "textDocument/definition", "params": { "textDocument": { "uri": "root:///a.ts" }, "position": { "line": 1, "character": 16 } } }""");

        var definition = await AnswerAsync(2);
        var places = definition["result"] is JsonArray list ? list.Select(p => p!).ToList() : [definition["result"]!];
        var place = places.FirstOrDefault(p => (p["uri"] ?? p["targetUri"])!.GetValue<string>() == "root:///b.ts");
        Assert.True(place is not null, definition.ToJsonString());
        Assert.Equal("export class Thing {}", place!["sidehubPreview"]!.GetValue<string>());
    }
}

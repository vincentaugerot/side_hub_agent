using System.Text.Json;
using SideHub.Agent.Models;

namespace SideHub.Agent.Tests;

/// <summary>A run whose stdio MCP server has no command on this machine is refused at pty.start, naming the server and
/// the command, instead of a CLI started to fail on it.</summary>
public class McpCommandCheckTests
{
    private static PtyMcpServer Stdio(string name, string command) =>
        new() { Name = name, Revision = 1, Transport = "stdio", Command = command };

    private static Func<string, CancellationToken, Task<bool>> Installed(params string[] commands) =>
        (command, _) => Task.FromResult(commands.Contains(command));

    [Fact]
    public async Task The_first_stdio_server_whose_command_is_missing_is_named_with_its_command()
    {
        var missing = await McpCommandCheck.MissingAsync(
            [Stdio("fs", "npx"), new PtyMcpServer { Name = "github", Transport = "http", Url = "https://api.githubcopilot.com/mcp/" },
             Stdio("railway", " railway "), Stdio("other", "absent")],
            Installed("npx"), CancellationToken.None);

        Assert.Equal("the server 'railway' runs the command 'railway', which is not found there.", missing);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData(" HTTP ")]
    [InlineData("sse")]
    public async Task A_transport_name_typed_as_the_command_is_refused_as_such_even_when_a_program_has_that_name(string command)
    {
        var missing = await McpCommandCheck.MissingAsync([Stdio("railway", command)], Installed(command.Trim()), CancellationToken.None);

        Assert.Equal($"the server 'railway' has '{command.Trim()}' as its command, which is the name of a transport, not a program: " +
            "its command is the program that starts the server (npx, uvx, docker...).", missing);
    }

    [Fact]
    public async Task Nothing_is_missing_when_every_command_is_found_or_there_is_no_stdio_server()
    {
        Assert.Null(await McpCommandCheck.MissingAsync([Stdio("fs", "npx")], Installed("npx"), CancellationToken.None));
        Assert.Null(await McpCommandCheck.MissingAsync(null, Installed(), CancellationToken.None));
        Assert.Null(await McpCommandCheck.MissingAsync([Stdio("blank", " ")], Installed(), CancellationToken.None));
    }

    [Fact]
    public async Task A_path_is_checked_when_absolute_and_left_to_the_cli_when_relative()
    {
        var file = Path.GetTempFileName();
        try
        {
            Assert.True(await McpCommandCheck.IsFoundAsync(file, CancellationToken.None));
            Assert.False(await McpCommandCheck.IsFoundAsync(file + ".gone", CancellationToken.None));
            Assert.True(await McpCommandCheck.IsFoundAsync("./bin/server", CancellationToken.None));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_program_of_the_path_is_found_and_an_unknown_one_is_not()
    {
        if (OperatingSystem.IsWindows())
            return;
        Assert.True(await McpCommandCheck.IsFoundAsync("sh", CancellationToken.None));
        Assert.False(await McpCommandCheck.IsFoundAsync("sidehub-no-such-mcp-command", CancellationToken.None));
    }

    [Fact]
    public void Windows_looks_a_bare_name_up_with_the_extensions_of_pathext()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Program Files\nodejs\npx.cmd" };
        const string path = @"C:\Windows\system32;C:\Program Files\nodejs";

        Assert.True(McpCommandCheck.IsFoundOnWindows("npx", path, ".COM;.EXE;.BAT;.CMD", files.Contains));
        Assert.True(McpCommandCheck.IsFoundOnWindows("npx", path, null, files.Contains));
        Assert.True(McpCommandCheck.IsFoundOnWindows("npx.cmd", path, ".EXE", files.Contains));
        Assert.False(McpCommandCheck.IsFoundOnWindows("npx", path, ".EXE", files.Contains));
        Assert.False(McpCommandCheck.IsFoundOnWindows("railway", path, null, files.Contains));
    }

    [Fact]
    public void The_refusal_carries_the_reason_and_the_sentence()
    {
        var json = JsonSerializer.Serialize(new PtyStartRefusedMessage
        {
            PtySessionId = "run-1", Reason = PtyStartRefusedMessage.McpCommandMissing,
            Detail = "the server 'railway' runs the command 'railway', which is not found there.",
        });

        using var sent = JsonDocument.Parse(json);
        Assert.Equal("pty.start-refused", sent.RootElement.GetProperty("type").GetString());
        Assert.Equal("mcp-command-missing", sent.RootElement.GetProperty("reason").GetString());
        Assert.Equal("the server 'railway' runs the command 'railway', which is not found there.", sent.RootElement.GetProperty("detail").GetString());
    }
}

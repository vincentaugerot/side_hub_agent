using SideHub.Cli;
using SideHub.Cli.Commands;

namespace SideHub.Agent.Tests;

/// <summary><c>workspace list</c> and <c>task create --workspace</c>: a task sent to another workspace of the user.</summary>
public sealed class CliOtherWorkspaceTests : IDisposable
{
    private const string Home = "11111111-1111-1111-1111-111111111111";
    private const string Rose = "22222222-2222-2222-2222-222222222222";
    private const string List = $$"""
        [{"id":"{{Rose}}","name":"Rose d'Or","canQueue":true,"repositories":[{"id":"r1","name":"rose-api"}],
          "agents":[{"id":"a1","name":"rose-vps","repositoryId":"r1","online":true},{"id":"a2","name":"lost","repositoryId":null,"online":false}]}]
        """;

    private readonly FakeSideHubApi _api = new();
    private readonly SideHubApiClient _client;

    public CliOtherWorkspaceTests()
    {
        _client = new SideHubApiClient(_api.Url, "sh_pty_test", Home, "agent-1");
        _api.Respond("/other-workspaces", List);
    }

    public void Dispose()
    {
        _client.Dispose();
        _api.Dispose();
    }

    private void RespondCreated(string queuedOn = "null", string queueError = "null") => _api.Respond("/tasks",
        $$"""{"taskId":"t1","title":"Fix","workspaceId":"{{Rose}}","workspaceName":"Rose d'Or","queuedOn":{{queuedOn}},"queueError":{{queueError}}}""");

    [Fact]
    public async Task Lists_the_workspaces_with_an_agent_of_no_repository()
    {
        Assert.Equal(0, await WorkspaceCommands.ListAsync(_client, json: false));
        Assert.Equal("GET /api/agent/other-workspaces", Assert.Single(_api.Methods));
    }

    [Fact]
    public async Task Creates_the_task_in_the_workspace_named_whatever_the_case()
    {
        RespondCreated();

        Assert.Equal(0, await TaskCommands.CreateAsync(_client,
            ["--title", "Fix", "--description", "--queue", "--workspace", "rose d'or", "--repository", "rose-api"], json: false));

        Assert.Equal($"POST /api/agent/other-workspaces/{Rose}/tasks", _api.Methods.Last());
        var body = _api.Calls.Last().Json;
        Assert.Equal("--queue", body.GetProperty("description").GetString());
        Assert.Equal("rose-api", body.GetProperty("repository").GetString());
        Assert.False(body.GetProperty("queue").GetBoolean());
    }

    [Fact]
    public async Task Queues_it_on_the_agent_and_cli_asked()
    {
        RespondCreated(queuedOn: "\"rose-vps\"");

        Assert.Equal(0, await TaskCommands.CreateAsync(_client,
            ["--title", "Fix", $"--workspace={Rose}", "--queue", "--agent", "rose-vps", "--cli", "codex", "--no-commit"], json: false));

        var body = _api.Calls.Last().Json;
        Assert.True(body.GetProperty("queue").GetBoolean());
        Assert.Equal("rose-vps", body.GetProperty("agent").GetString());
        Assert.Equal("codex", body.GetProperty("cli").GetString());
        Assert.False(body.GetProperty("commit").GetBoolean());
    }

    [Fact]
    public async Task A_task_created_but_not_queued_is_a_failure_that_says_not_to_create_it_again()
    {
        RespondCreated(queueError: "\"This workspace imposes its method\"");

        Assert.Equal(1, await TaskCommands.CreateAsync(_client, ["--title", "Fix", "--workspace", "Rose d'Or", "--queue"], json: false));
    }

    [Theory]
    [InlineData("--workspace", "unknown")]
    [InlineData("--workspce", "Rose d'Or")]
    [InlineData("--workspace")]
    [InlineData("--queue")]
    [InlineData("--workspace", "Rose d'Or", "--cli", "codex")]
    public async Task Never_falls_back_to_this_workspace(params string[] options)
    {
        Assert.Equal(1, await TaskCommands.CreateAsync(_client, ["--title", "Fix", .. options], json: false));

        Assert.DoesNotContain(_api.Methods, m => m.StartsWith("POST"));
    }

    [Fact]
    public async Task Without_a_workspace_the_task_is_created_in_this_one()
    {
        _api.Respond("/tasks", """{"id":"t1"}""");

        Assert.Equal(0, await TaskCommands.CreateAsync(_client, ["--title", "Fix", "--type", "feature"], json: false));

        Assert.Equal($"POST /api/workspaces/{Home}/tasks", Assert.Single(_api.Methods));
    }
}

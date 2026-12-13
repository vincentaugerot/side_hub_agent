using SideHub.Cli;
using SideHub.Cli.Commands;

namespace SideHub.Agent.Tests;

/// <summary>
/// What follows an option is its value, whatever it starts with: an OKF page opens on <c>---</c>, a SQL script on a
/// <c>--</c> comment. Checked on the request that reaches a local fake API.
/// </summary>
public sealed class CliDashValuesTests : IDisposable
{
    private const string WorkspaceId = "11111111-1111-1111-1111-111111111111";
    private const string OkfPage = "---\ntype: Decision\ntitle: Retry policy\n---\n\n# Decision\n";

    private readonly FakeSideHubApi _api = new();
    private readonly SideHubApiClient _client;

    public CliDashValuesTests()
    {
        _client = new SideHubApiClient(_api.Url, "sh_pty_test", WorkspaceId, "agent-1");
        foreach (var path in new[] { "/drive", "/drive/page-1", "/json", "/exec", "/tasks", "/tasks/task-1", "/comments" })
            _api.Respond(path, """{"id":"page-1"}""");
    }

    public void Dispose()
    {
        _client.Dispose();
        _api.Dispose();
    }

    [Fact]
    public async Task Drive_create_takes_a_page_that_opens_on_a_front_matter()
    {
        Assert.Equal(0, await DriveCommands.CreateAsync(_client, ["--title", "Retry policy", "--content", OkfPage, "--parent", "f-1"], json: false));

        var body = Assert.Single(_api.Calls).Json;
        Assert.Equal("Retry policy", body.GetProperty("title").GetString());
        Assert.Equal(OkfPage, body.GetProperty("content").GetString());
        Assert.Equal("f-1", body.GetProperty("parentId").GetString());
    }

    [Fact]
    public async Task Drive_create_takes_the_value_after_an_equals_sign()
    {
        Assert.Equal(0, await DriveCommands.CreateAsync(_client, ["--title=a=b", "--content=" + OkfPage], json: false));

        var body = Assert.Single(_api.Calls).Json;
        Assert.Equal("a=b", body.GetProperty("title").GetString());
        Assert.Equal(OkfPage, body.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Drive_update_takes_a_front_matter_and_never_a_value_for_the_page_id()
    {
        Assert.Equal(0, await DriveCommands.UpdateAsync(_client, ["--title", "Retry policy", "--content", OkfPage, "page-1"], json: false));

        Assert.Equal("PUT /api/drive/page-1", Assert.Single(_api.Methods));
        Assert.Equal(OkfPage, _api.Calls[0].Json.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Drive_content_that_is_the_name_of_an_option_stays_a_content()
    {
        Assert.Equal(0, await DriveCommands.UpdateAsync(_client, ["page-1", "--content", "--title"], json: false));

        var body = Assert.Single(_api.Calls).Json;
        Assert.Equal("--title", body.GetProperty("content").GetString());
        Assert.False(body.TryGetProperty("title", out _));
    }

    [Fact]
    public async Task Drive_patch_keeps_its_operations_in_order()
    {
        Assert.Equal(0, await DriveCommands.PatchAsync(_client, ["page-1", "--delete", "/old", "--set", "/a=--b=c"], json: false));

        var ops = Assert.Single(_api.Calls).Json;
        Assert.Equal("remove", ops[0].GetProperty("op").GetString());
        Assert.Equal("/old", ops[0].GetProperty("path").GetString());
        Assert.Equal("/a", ops[1].GetProperty("path").GetString());
        Assert.Equal("--b=c", ops[1].GetProperty("value").GetString());
    }

    [Fact]
    public async Task Sqlite_exec_takes_a_script_that_opens_on_a_comment()
    {
        const string sql = "-- one row a day\nINSERT INTO log VALUES (?)";
        Assert.Equal(0, await SqliteCommands.ExecAsync(_client, ["db-1", "--sql", sql, "--param", "--dry-run", "--allow-ddl", "--timeout", "5"], json: false));

        var body = Assert.Single(_api.Calls).Json;
        Assert.Equal(sql, body.GetProperty("sql").GetString());
        Assert.Equal("--dry-run", body.GetProperty("parameters")[0].GetString());
        Assert.True(body.GetProperty("allowDdl").GetBoolean());
        Assert.Equal(5, body.GetProperty("timeoutSeconds").GetInt32());
    }

    [Fact]
    public async Task Task_commands_take_a_text_that_opens_on_dashes()
    {
        Assert.Equal(0, await TaskCommands.CreateAsync(_client, ["--title", "T", "--description", OkfPage], json: false));
        Assert.Equal(0, await TaskCommands.UpdateAsync(_client, ["task-1", "--description", OkfPage], json: false));
        Assert.Equal(0, await TaskCommands.CommentAsync(_client, ["--text", OkfPage], "task-1", json: false));

        var written = _api.Calls.Where(c => c.Method != "GET").ToList(); // an update reads the task first
        Assert.Equal(3, written.Count);
        Assert.Equal(OkfPage, written[0].Json.GetProperty("description").GetString());
        Assert.Equal(OkfPage, written[1].Json.GetProperty("description").GetString());
        Assert.Contains("/task-1/", written[2].PathAndQuery);
        Assert.Contains("type: Decision", written[2].Body);
    }

    [Theory]
    [InlineData("--contnet", "--contnet")]
    [InlineData("--contnet=---\ntype: Decision", "--contnet")]
    [InlineData("--json=true", "--json")]
    public async Task An_unknown_option_is_still_refused_by_its_name(string arg, string named)
    {
        var stderr = new StringWriter();
        var previous = Console.Error;
        Console.SetError(stderr);
        try
        {
            Assert.Equal(1, await DriveCommands.CreateAsync(_client, ["--title", "T", arg], json: false));
        }
        finally
        {
            Console.SetError(previous);
        }
        Assert.Contains($"unknown flag '{named}'", stderr.ToString());
        Assert.Empty(_api.Calls);
    }
}

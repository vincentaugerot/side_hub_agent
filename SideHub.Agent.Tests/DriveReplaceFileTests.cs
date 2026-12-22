using System.Net;
using SideHub.Cli;
using SideHub.Cli.Commands;

namespace SideHub.Agent.Tests;

/// <summary><c>drive update --file</c> on an uploaded file replaces its content in place, instead of claiming a page was updated.</summary>
public sealed class DriveReplaceFileTests : IDisposable
{
    private const string Id = "item-1";

    private readonly FakeSideHubApi _api = new();
    private readonly SideHubApiClient _client;
    private readonly string _dir = Directory.CreateTempSubdirectory("sidehub-replace-").FullName;

    public DriveReplaceFileTests() =>
        _client = new SideHubApiClient(_api.Url, "sh_pty_test", "11111111-1111-1111-1111-111111111111", "agent-1");

    public void Dispose()
    {
        _client.Dispose();
        _api.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private string LocalFile(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private void ServeItem(string type, string fileName, string mimeType) =>
        _api.Respond($"/drive/{Id}", $$"""{"id":"{{Id}}","type":"{{type}}","title":"Report","fileName":"{{fileName}}","mimeType":"{{mimeType}}"}""");

    [Fact]
    public async Task An_html_file_is_sent_to_the_file_route_even_over_the_100_KB_of_a_page()
    {
        ServeItem("file", "report.html", "text/html");
        _api.Respond($"/drive/{Id}/file", "{}", method: "PUT");
        var path = LocalFile("v2.html", "<p>second</p>" + new string('x', 150 * 1024));

        Assert.Equal(0, await DriveCommands.UpdateAsync(_client, [Id, "--file", path], json: false));

        Assert.Equal([$"GET /api/drive/{Id}", $"PUT /api/drive/{Id}/file"], _api.Methods);
        var body = _api.Calls[1].Body;
        Assert.Contains("<p>second</p>", body);
        Assert.Contains("v2.html", body);
    }

    [Fact]
    public async Task A_title_given_with_the_file_renames_it_without_touching_its_content()
    {
        ServeItem("file", "report.html", "text/html");
        _api.Respond($"/drive/{Id}/file", "{}", method: "PUT");

        Assert.Equal(0, await DriveCommands.UpdateAsync(_client, [Id, "--file", LocalFile("v2.html", "x"), "--title", "Final"], json: false));

        var rename = _api.Calls[2];
        Assert.Equal($"PUT /api/drive/{Id}", _api.Methods[2]);
        Assert.Equal("Final", rename.Json.GetProperty("title").GetString());
        Assert.False(rename.Json.TryGetProperty("content", out _));
    }

    [Fact]
    public async Task A_json_file_goes_through_its_own_route()
    {
        ServeItem("file", "data.json", "application/json");
        _api.Respond($"/drive/{Id}/json", "{}", method: "PUT");

        Assert.Equal(0, await DriveCommands.UpdateAsync(_client, [Id, "--file", LocalFile("data.json", """{"a":1}""")], json: false));

        Assert.Equal($"PUT /api/drive/{Id}/json", _api.Methods[1]);
        Assert.Equal("""{"a":1}""", _api.Calls[1].Body);
    }

    [Fact]
    public async Task A_page_still_takes_the_text_of_the_file()
    {
        ServeItem("page", "", "");

        Assert.Equal(0, await DriveCommands.UpdateAsync(_client, [Id, "--file", LocalFile("page.md", "# Hello")], json: false));

        Assert.Equal($"PUT /api/drive/{Id}", _api.Methods[1]);
        Assert.Equal("# Hello", _api.Calls[1].Json.GetProperty("content").GetString());
    }

    [Fact]
    public async Task A_refusal_of_the_server_is_reported()
    {
        ServeItem("file", "report.html", "text/html");
        _api.Respond($"/drive/{Id}/file", """{"message":"same extension"}""", HttpStatusCode.BadRequest, method: "PUT");

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => DriveCommands.UpdateAsync(_client, [Id, "--file", LocalFile("photo.png", "x")], json: false));

        Assert.Equal("same extension", error.Message);
    }
}

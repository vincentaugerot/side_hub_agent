using SideHub.Cli.Launch;
using Server = SideHub.Cli.Launch.McpServers.Server;

namespace SideHub.Agent.Tests;

/// <summary>
/// codex hands its MCP servers only the variables they list: `sidehub-cli launch` adds the terminal's browser endpoint
/// (PLAYWRIGHT_MCP_CDP_ENDPOINT) to the env_vars of each Playwright server codex knows, and only to those.
/// </summary>
public class CodexBrowserEndpointTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("codex-browser-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private const string UserConfig = """
        model = "gpt"

        [mcp_servers.playwright]
        command = "npx"
        args = ["-y", "@playwright/mcp@latest", "--no-sandbox"]

        [mcp_servers.playwright.env]
        DEBUG = "pw:*"

        [mcp_servers.railway]
        command = "railway"
        args = ["mcp"]

        [mcp_servers."pw-keys"]
        command = "npx"
        args = ["@playwright/mcp"]
        env_vars = ["API_KEY",
          'OTHER']

        [mcp_servers.remote]
        url = "https://playwright.example.com/mcp"

        [projects."/root/Github"]
        trust_level = "trusted"
        """;

    [Fact]
    public void Playwright_stdio_servers_are_found_with_their_env_vars()
    {
        var servers = CodexBrowserEndpoint.PlaywrightServers(UserConfig);
        Assert.Equal(["playwright", "pw-keys"], servers.Select(s => s.Name));
        Assert.Empty(servers[0].EnvVars);
        Assert.Equal(["API_KEY", "OTHER"], servers[1].EnvVars);
    }

    [Fact]
    public void Each_server_gets_the_variable_after_its_own()
    {
        var args = CodexBrowserEndpoint.Arguments(CodexBrowserEndpoint.PlaywrightServers(UserConfig), []);
        Assert.Equal(
        [
            "-c", """mcp_servers.playwright.env_vars=["PLAYWRIGHT_MCP_CDP_ENDPOINT"]""",
            "-c", """mcp_servers.pw-keys.env_vars=["API_KEY","OTHER","PLAYWRIGHT_MCP_CDP_ENDPOINT"]""",
        ], args);
    }

    [Fact]
    public void A_server_that_passes_it_or_a_run_server_is_left_alone()
    {
        var servers = new[]
        {
            new CodexBrowserEndpoint.Server("done", ["PLAYWRIGHT_MCP_CDP_ENDPOINT"]),
            new CodexBrowserEndpoint.Server("playwright", []),
        };
        Assert.Empty(CodexBrowserEndpoint.Arguments(servers, ["playwright"]));
    }

    [Fact]
    public void A_project_file_redefining_a_server_replaces_it()
    {
        var user = Path.Combine(_root, "user.toml");
        File.WriteAllText(user, UserConfig);
        var project = Path.Combine(_root, "project.toml");
        File.WriteAllText(project, """
            [mcp_servers.playwright]
            command = "node"
            args = ["tools/other-server.js"]

            [mcp_servers.browser]
            command = "npx"
            args = ["@playwright/mcp", "--headless"]
            """);
        var servers = CodexBrowserEndpoint.FromFiles([user, project, Path.Combine(_root, "missing.toml")]);
        Assert.Equal(["browser", "pw-keys"], servers.Select(s => s.Name).Order());
    }

    [Fact]
    public void Project_files_are_read_from_the_repository_root_down()
    {
        var repo = Path.Combine(_root, "repo");
        var sub = Path.Combine(repo, "app", "web");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var paths = CodexBrowserEndpoint.ConfigPaths(sub);
        var project = paths.Where(p => p.StartsWith(_root, StringComparison.Ordinal)).ToList();
        Assert.Equal(
        [
            Path.Combine(repo, ".codex", "config.toml"),
            Path.Combine(repo, "app", ".codex", "config.toml"),
            Path.Combine(sub, ".codex", "config.toml"),
        ], project);
    }

    [Fact]
    public void Codex_launch_passes_the_variable_to_known_and_run_playwright_servers()
    {
        var runServer = new Server("pw", McpServers.Stdio, Command: "npx", Args: ["-y", "@playwright/mcp@latest"]);
        var other = new Server("fs", McpServers.Stdio, Command: "npx", Args: ["server-filesystem"]);
        var plan = CliLaunchPlan.For("codex", [], null, null, Guid.NewGuid, null,
            new CliLaunchPlan.McpSetup([runServer, other], PosixShell: true, null),
            codexBrowserServers: [new CodexBrowserEndpoint.Server("playwright", [])]);
        var args = string.Join(' ', plan.Arguments);
        Assert.Contains("""mcp_servers.playwright.env_vars=["PLAYWRIGHT_MCP_CDP_ENDPOINT"]""", args);
        Assert.Contains("""mcp_servers.pw={command="npx",args=["-y","@playwright/mcp@latest"],env_vars=["PLAYWRIGHT_MCP_CDP_ENDPOINT"]}""", args);
        Assert.Contains("""mcp_servers.fs={command="npx",args=["server-filesystem"]}""", args);
    }

    [Fact]
    public void Without_an_endpoint_codex_launch_is_unchanged()
    {
        var plan = CliLaunchPlan.For("codex", [], null, null, Guid.NewGuid);
        Assert.DoesNotContain(plan.Arguments, a => a.Contains("PLAYWRIGHT", StringComparison.Ordinal));
        var claude = CliLaunchPlan.For("claude", [], null, null, Guid.NewGuid,
            codexBrowserServers: [new CodexBrowserEndpoint.Server("playwright", [])]);
        Assert.DoesNotContain(claude.Arguments, a => a.Contains("PLAYWRIGHT", StringComparison.Ordinal));
    }
}

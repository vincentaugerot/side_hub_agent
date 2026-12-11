using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideHub.Cli.Launch;

/// <summary>
/// The agent gives each terminal a browser of its own for Playwright MCP to drive (<see cref="Variable"/>, so SideHub can
/// show it live). claude, copilot and agy hand their environment to their MCP servers; codex hands them only a few
/// variables, and those of a server's <c>env_vars</c>. So codex is launched with
/// <c>-c mcp_servers.&lt;name&gt;.env_vars=[…, "PLAYWRIGHT_MCP_CDP_ENDPOINT"]</c> for each Playwright server it knows: those
/// of its config files (<c>~/.codex/config.toml</c>, the project's <c>.codex/config.toml</c>), whose own <c>env_vars</c>
/// are kept. A name codex does not know would stop it (« invalid transport »): only names read in its files are given.
/// The run's own servers (<see cref="McpServers"/>) carry the variable in their table.
/// </summary>
public static partial class CodexBrowserEndpoint
{
    public const string Variable = "PLAYWRIGHT_MCP_CDP_ENDPOINT";

    /// <summary>A Playwright server of a codex config file, and the variables its <c>env_vars</c> already lists.</summary>
    public sealed record Server(string Name, IReadOnlyList<string> EnvVars);

    [GeneratedRegex("""^\s*\[\s*mcp_servers\s*\.\s*(?<name>[A-Za-z0-9_-]+|"[A-Za-z0-9_-]+")\s*\]\s*(?:#.*)?$""")]
    private static partial Regex ServerHeader();

    [GeneratedRegex(@"^\s*\[")]
    private static partial Regex AnyHeader();

    [GeneratedRegex(@"^\s*command\s*=", RegexOptions.Multiline)]
    private static partial Regex StdioCommand();

    [GeneratedRegex(@"^\s*env_vars\s*=\s*\[(?<items>[^\]]*)\]", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex EnvVars();

    [GeneratedRegex("""
        "((?:[^"\\]|\\.)*)"|'([^']*)'
        """)]
    private static partial Regex QuotedString();

    /// <summary>The stdio servers of a codex config whose definition names Playwright (<c>@playwright/mcp</c>).</summary>
    public static IReadOnlyList<Server> PlaywrightServers(string toml)
    {
        var bodies = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        StringBuilder? current = null;
        foreach (var line in toml.Split('\n'))
        {
            if (AnyHeader().IsMatch(line))
            {
                var header = ServerHeader().Match(line);
                current = header.Success ? bodies[header.Groups["name"].Value.Trim('"')] = new StringBuilder() : null;
                continue;
            }
            current?.Append(line).Append('\n');
        }
        var servers = new List<Server>();
        foreach (var (name, builder) in bodies)
        {
            var body = builder.ToString();
            if (!StdioCommand().IsMatch(body) || !body.Contains("playwright", StringComparison.OrdinalIgnoreCase))
                continue;
            var envVars = new List<string>();
            if (EnvVars().Match(body) is { Success: true } list)
            {
                // A table entry ({ name = …, source = … }) cannot be written back as it was: the server is left alone
                if (list.Groups["items"].Value.Contains('{'))
                    continue;
                envVars.AddRange(QuotedString().Matches(list.Groups["items"].Value)
                    .Select(m => m.Groups[1].Success ? Regex.Unescape(m.Groups[1].Value) : m.Groups[2].Value));
            }
            servers.Add(new Server(name, envVars));
        }
        return servers;
    }

    /// <summary>The Playwright servers of every file, a later file (the project's) replacing an earlier one's definition.</summary>
    public static IReadOnlyList<Server> FromFiles(IEnumerable<string> paths)
    {
        var servers = new Dictionary<string, Server>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            string text;
            try
            {
                if (!File.Exists(path))
                    continue;
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            // A table defined again in a later file replaces the server, Playwright or not
            foreach (var redefined in DefinedServers(text))
                servers.Remove(redefined);
            foreach (var server in PlaywrightServers(text))
                servers[server.Name] = server;
        }
        return servers.Values.ToList();
    }

    private static IEnumerable<string> DefinedServers(string toml) =>
        toml.Split('\n').Select(line => ServerHeader().Match(line)).Where(m => m.Success).Select(m => m.Groups["name"].Value.Trim('"'));

    /// <summary>
    /// The config files codex reads: its own (<c>$CODEX_HOME/config.toml</c>, else <c>~/.codex/config.toml</c>), then the
    /// <c>.codex/config.toml</c> of each folder from the project's root (the first with a <c>.git</c>) down to
    /// <paramref name="directory"/>, the nearest last.
    /// </summary>
    public static IReadOnlyList<string> ConfigPaths(string directory)
    {
        var paths = new List<string>();
        if (CodexWorkspaceTrust.ConfigPath() is { } user)
            paths.Add(user);
        var project = new List<string>();
        for (var folder = new DirectoryInfo(Path.GetFullPath(directory)); folder is not null; folder = folder.Parent)
        {
            project.Add(Path.Combine(folder.FullName, ".codex", "config.toml"));
            var dotGit = Path.Combine(folder.FullName, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
                break;
            if (folder.Parent is null)
                project.RemoveRange(1, project.Count - 1); // outside a repository: the folder itself is the project
        }
        project.Reverse();
        paths.AddRange(project.Where(p => !paths.Contains(p)));
        return paths;
    }

    /// <summary>
    /// <c>-c mcp_servers.&lt;name&gt;.env_vars=[…]</c> for each server that does not pass the variable yet, except those the
    /// launch defines itself (<paramref name="ownServers"/>, the run's: their table already carries it).
    /// </summary>
    public static IReadOnlyList<string> Arguments(IReadOnlyList<Server> servers, IReadOnlyCollection<string> ownServers)
    {
        var args = new List<string>();
        foreach (var server in servers)
        {
            if (ownServers.Contains(server.Name) || server.EnvVars.Contains(Variable))
                continue;
            var envVars = server.EnvVars.Append(Variable).Select(v => JsonSerializer.Serialize(v));
            args.AddRange(["-c", $"mcp_servers.{server.Name}.env_vars=[{string.Join(",", envVars)}]"]);
        }
        return args;
    }

    /// <summary>A run's own stdio server that starts Playwright MCP.</summary>
    public static bool IsPlaywright(McpServers.Server server) =>
        server.Transport == McpServers.Stdio
        && new[] { server.Command ?? "" }.Concat(server.Args).Any(v => v.Contains("playwright", StringComparison.OrdinalIgnoreCase));
}

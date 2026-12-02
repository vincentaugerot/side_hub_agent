using System.Text.RegularExpressions;
using SideHub.Agent.Models;

namespace SideHub.Agent;

/// <summary>
/// Whether the stdio MCP servers of a run can start on this machine: the CLI spawns their command, which must be found.
/// Checked at <c>pty.start</c>, so a run whose server cannot start is refused at once with the server and its command
/// (<c>pty.start-refused</c>, <see cref="PtyStartRefusedMessage.McpCommandMissing"/>) instead of a CLI started for
/// nothing that fails the run in its own words. Only a command surely missing, or a transport name typed as the command,
/// refuses: what cannot be judged passes.
/// </summary>
public static partial class McpCommandCheck
{
    /// <summary>A program name safe to type in a shell command line.</summary>
    [GeneratedRegex("^[A-Za-z0-9._+@-]{1,128}$")]
    private static partial Regex PlainName();

    /// <summary>Whether <paramref name="command"/> is a bare program name, nothing a shell would read otherwise.</summary>
    public static bool IsPlainName(string command) => PlainName().IsMatch(command);

    /// <summary>Names of MCP transports: typed as the command (<c>stdio</c> in place of <c>npx</c>), the CLI looks for a
    /// program of that name and the server never starts.</summary>
    private static readonly string[] TransportNames = ["stdio", "http", "sse"];

    /// <summary>The sentence of the refusal for the first stdio server whose command is not found; null when all are.</summary>
    public static async Task<string?> MissingAsync(
        IReadOnlyList<PtyMcpServer>? servers, Func<string, CancellationToken, Task<bool>> isFound, CancellationToken ct)
    {
        foreach (var server in servers ?? [])
        {
            if (server.Transport != "stdio" || string.IsNullOrWhiteSpace(server.Command))
                continue;
            var command = server.Command.Trim();
            if (TransportNames.Contains(command, StringComparer.OrdinalIgnoreCase))
                return $"the server '{server.Name}' has '{command}' as its command, which is the name of a transport, not a program: " +
                    "its command is the program that starts the server (npx, uvx, docker...).";
            if (!await isFound(command, ct))
                return $"the server '{server.Name}' runs the command '{command}', which is not found there.";
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="command"/> is found: the daemon's PATH first, then (Unix) a login shell, whose profile may
    /// add folders the daemon does not have. False only when it is surely missing.
    /// </summary>
    public static async Task<bool> IsFoundAsync(string command, CancellationToken ct)
    {
        // A path: an absolute one must exist; a relative one resolves against the folder of the run, not judged here.
        if (command.IndexOfAny(['/', '\\']) >= 0)
            return !Path.IsPathFullyQualified(command) || File.Exists(command);
        // Windows: the registry PATH too, as the agent's terminals get it (WindowsPath): a tool installed since the
        // daemon started is found, by this check and by the CLI of the run.
        if (OperatingSystem.IsWindows())
            return IsFoundOnWindows(command, WindowsPath.WithRegistry(Environment.GetEnvironmentVariable("PATH") ?? ""),
                Environment.GetEnvironmentVariable("PATHEXT"), File.Exists);
        if (ExecutableResolver.Resolve(command) is not null)
            return true;
        if (!PlainName().IsMatch(command))
            return true;
        return await VersionInfo.FoundByShellAsync(command, ct) != false;
    }

    /// <summary>Windows: a name without extension is looked up with each extension of PATHEXT (<c>npx</c> is
    /// <c>npx.cmd</c>), as cmd.exe does.</summary>
    public static bool IsFoundOnWindows(string command, string? pathVariable, string? pathExt, Func<string, bool> fileExists)
    {
        var names = Path.GetExtension(command).Length > 0
            ? [command]
            : (string.IsNullOrWhiteSpace(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ext => command + ext.ToLowerInvariant());
        return names.Any(name => ExecutableResolver.ResolveWindows(name, pathVariable, [], fileExists) is not null);
    }
}

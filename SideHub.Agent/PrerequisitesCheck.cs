using System.Text.RegularExpressions;

namespace SideHub.Agent;

/// <summary>
/// Whether this machine has what a workflow needs (side_hub doc 78), asked by its launch dialog: a program found like
/// the command of an MCP server (<see cref="McpCommandCheck.IsFoundAsync"/>), a file of the repository on the default
/// branch (<c>origin/HEAD</c>, where the worktree of a task starts), or in this folder when the repository has no remote.
/// Nothing is run but git and the lookup of a name; nothing of the repository is read but whether the path exists.
/// </summary>
public static partial class PrerequisitesCheck
{
    public const int MaxItems = 10;

    [GeneratedRegex(@"^[A-Za-z0-9._@+ -]+(/[A-Za-z0-9._@+ -]+)*$")]
    private static partial Regex RelativePath();

    public static async Task<(Dictionary<string, bool> Commands, Dictionary<string, bool> Files)> CheckAsync(
        string directory, IReadOnlyList<string>? commands, IReadOnlyList<string>? files,
        Func<string, CancellationToken, Task<bool>> isFound, CancellationToken ct)
    {
        var foundCommands = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var command in (commands ?? []).Distinct().Take(MaxItems))
            foundCommands[command] = McpCommandCheck.IsPlainName(command) && await isFound(command, ct);

        var foundFiles = new Dictionary<string, bool>(StringComparer.Ordinal);
        var asked = (files ?? []).Distinct().Take(MaxItems).ToList();
        if (asked.Count > 0)
        {
            var onDefaultBranch = await GitCommand.RunAsync(directory, GitCommand.DefaultTimeout,
                ["rev-parse", "--verify", "--quiet", "refs/remotes/origin/HEAD^{commit}"], ct: ct) is { Succeeded: true };
            foreach (var file in asked)
                foundFiles[file] = IsRelative(file) && (onDefaultBranch
                    ? await GitCommand.RunAsync(directory, GitCommand.DefaultTimeout,
                        ["cat-file", "-e", $"refs/remotes/origin/HEAD:{file}"], ct: ct) is { Succeeded: true }
                    : ExistsInFolder(directory, file));
        }
        return (foundCommands, foundFiles);
    }

    /// <summary>A path inside the repository, never above it nor absolute (the backend checks it too).</summary>
    public static bool IsRelative(string path) =>
        path.Length <= 260 && RelativePath().IsMatch(path) && path.Split('/').All(part => part.Trim() is not ("." or ".." or ""));

    private static bool ExistsInFolder(string directory, string file)
    {
        var root = Path.GetFullPath(directory);
        var full = Path.GetFullPath(Path.Combine(root, file));
        return full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && (File.Exists(full) || Directory.Exists(full));
    }
}

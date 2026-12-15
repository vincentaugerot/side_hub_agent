namespace SideHub.Agent;

/// <summary>
/// The files of a worktree the agent keeps (the queue's, a task's). The worktree is added without them
/// (<c>git worktree add --no-checkout</c>, at once), then filled here: writing those of a large repository can take tens
/// of seconds on Windows, and a fill cut short (time limit, connection lost, agent stopped) starts again at the next run
/// instead of leaving a folder that looks ready with half of its files.
/// </summary>
internal static class WorktreeFiles
{
    /// <summary>The backend waits 60 s for the pty.started of a run in a worktree (<c>PtySessionLauncher.WorktreeStartTimeout</c>):
    /// the fetch, the rest of the preparation and the terminal must fit beside it.</summary>
    public static readonly TimeSpan FillTimeout = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Writes the files of <paramref name="path"/> at its HEAD unless it was already done; null when they are there, else
    /// why not. Git writes a worktree's index last: without one, the files were never all written. Files git does not
    /// know are left alone.
    /// </summary>
    public static async Task<string?> FillAsync(string path, Action<string> log, CancellationToken ct)
    {
        if (GitDirectory(path) is not { } gitDirectory)
            return $"{path} has no readable .git file";
        if (File.Exists(Path.Combine(gitDirectory, "index")))
            return null;
        // Left by a git killed while it wrote the files: nothing else works in a worktree that was never filled.
        File.Delete(Path.Combine(gitDirectory, "index.lock"));
        await AllowLongPathsAsync(path, log);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var filled = await GitCommand.RunAsync(path, FillTimeout, ["reset", "--hard", "--quiet"], ct: ct);
        if (filled is not { Succeeded: true })
            return filled is null
                ? $"writing its files did not finish within {FillTimeout.TotalSeconds:0} s"
                : $"writing its files failed ({QueueWorktree.FirstLine(filled.Error) ?? $"git exited with code {filled.ExitCode}"})";
        log($"Worktree {path}: files written in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s");
        return null;
    }

    /// <summary>
    /// Windows: git refuses paths over 260 characters unless <c>core.longpaths</c> is set, and a worktree's folder is
    /// deeper than the developer's. The agent's own commands set it (<see cref="GitCommand"/>); written in the repository's
    /// config too, for the git the person and the CLI type there, which would otherwise see those files as deleted. Never
    /// cut while it writes: a killed <c>git config</c> leaves a <c>config.lock</c>.
    /// </summary>
    private static async Task AllowLongPathsAsync(string path, Action<string> log)
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (await GitCommand.RunAsync(path, GitCommand.DefaultTimeout, ["config", "--local", "--type=bool", "--get", "core.longpaths"])
            is { Succeeded: true } current && current.Output.Trim() == "true")
            return;
        var set = await GitCommand.RunAsync(path, GitCommand.DefaultTimeout, ["config", "--local", "core.longpaths", "true"]);
        log(set is { Succeeded: true }
            ? $"Worktree {path}: core.longpaths enabled in its repository"
            : $"Worktree {path}: core.longpaths not enabled in its repository ({QueueWorktree.FirstLine(set?.Error) ?? "timed out"})");
    }

    /// <summary>The worktree's own git directory (<c>.git/worktrees/&lt;name&gt;</c>), named by its <c>.git</c> file.</summary>
    private static string? GitDirectory(string path)
    {
        const string prefix = "gitdir:";
        var link = Path.Combine(path, ".git");
        if (!File.Exists(link) || File.ReadAllText(link).Trim() is not { } text || !text.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        return Path.GetFullPath(text[prefix.Length..].Trim(), Path.GetFullPath(path));
    }
}

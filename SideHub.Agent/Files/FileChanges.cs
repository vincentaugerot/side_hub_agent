namespace SideHub.Agent.Files;

/// <summary>A changed file of the repository, as the « Changements » view of the explorer lists it.</summary>
/// <param name="Path">From the repository's top folder, with <c>/</c>.</param>
/// <param name="Git">One of <see cref="GitStatus"/>'s states.</param>
/// <param name="OriginalPath">For a rename or a copy, where it came from.</param>
public sealed record FileChange(string Path, string Git, string? OriginalPath);

/// <summary>The changed files of a repository, or why they could not be listed (<see cref="Error"/>).</summary>
public sealed record ChangesListing(IReadOnlyList<FileChange>? Changes, bool Truncated, string? Error);

/// <summary>The version of a file in the last commit (HEAD), for the diff of the explorer; or why it is not sent.</summary>
public sealed record OriginalContent(string? Content, string? Error);

/// <summary>
/// The « Changements » view of the code explorer (side_hub docs/plans/2026-12-10-explorateur-de-code-design.md, lot 2):
/// the files that differ from the last commit, and the last commit's version of one of them for its diff. Read with git,
/// nothing written: the working tree against HEAD, as a review reads it (staged or not).
/// </summary>
public static class FileChanges
{
    /// <summary>A task's worktree rarely holds more; past it the view says the list is cut.</summary>
    public const int MaxChanges = 1000;

    // Why the changes or a file's last version are not sent
    public const string NoRepository = "no-repository";
    /// <summary>The file is not in the last commit (added, untracked, or no commit yet): its diff is all additions.</summary>
    public const string NotInHead = "not-in-head";
    public const string GitFailed = "git-failed";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The changed files below <paramref name="root"/> (the repository's top folder), by path: one
    /// <c>git status --porcelain=v1 -z --untracked-files=all</c>, ignored files left out, the files of a new folder one
    /// by one. <see cref="GitFailed"/> when git did not answer.
    /// </summary>
    public static async Task<ChangesListing> ListAsync(string root, CancellationToken ct)
    {
        var result = await GitCommand.RunAsync(root, Timeout,
            ["--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=all"], ct: ct);
        return result is { Succeeded: true } ? Parse(result.Output) : new ChangesListing(null, false, GitFailed);
    }

    /// <summary>The output of <c>git status --porcelain=v1 -z</c>.</summary>
    public static ChangesListing Parse(string output)
    {
        var changes = new List<FileChange>();
        var truncated = false;
        var records = output.Split('\0');
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 4 || record[2] != ' ')
                continue;
            var code = record[..2];
            var path = record[3..];
            // A rename or a copy names where it came from in the next record
            string? from = null;
            if (code[0] is 'R' or 'C' && i + 1 < records.Length)
                from = records[++i];
            if (code == "!!" || path.EndsWith('/'))
                continue;
            if (changes.Count == MaxChanges)
            {
                truncated = true;
                break;
            }
            changes.Add(new FileChange(path, GitStatus.Meaning(code), string.IsNullOrEmpty(from) ? null : from));
        }
        changes.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new ChangesListing(changes, truncated, null);
    }

    /// <summary>
    /// <paramref name="path"/> as the last commit holds it, below <paramref name="root"/> (the repository's top folder):
    /// its text (UTF-8, masked by <paramref name="mask"/>), or why it is not sent. Read from git's objects, never from
    /// the disk, so nothing is followed. Same limits as a file read: 1 MB, no binary.
    /// </summary>
    public static async Task<OriginalContent> ReadOriginalAsync(string root, string path, Func<string, string>? mask, CancellationToken ct)
    {
        if (FileExplorer.Segments(path) is not { Length: > 0 } segments)
            return new(null, FileExplorer.InvalidPath);
        // A path from the top folder; :(literal) is not taken by HEAD:<path>, which never reads a pattern
        var spec = "HEAD:" + string.Join('/', segments);
        var size = await GitCommand.RunAsync(root, Timeout, ["cat-file", "-s", spec], ct: ct);
        if (size is null)
            return new(null, GitFailed);
        if (!size.Succeeded || !long.TryParse(size.Output.Trim(), out var bytes))
            return new(null, NotInHead);
        if (bytes > FileExplorer.MaxFileBytes)
            return new(null, FileExplorer.TooLarge);
        var blob = await GitCommand.RunAsync(root, Timeout, ["cat-file", "blob", spec], ct: ct);
        if (blob is not { Succeeded: true })
            return new(null, GitFailed);
        var text = blob.Output;
        if (text.Contains('\0'))
            return new(null, FileExplorer.Binary);
        if (text.StartsWith('﻿'))
            text = text[1..];
        return new(mask is null ? text : mask(text), null);
    }
}

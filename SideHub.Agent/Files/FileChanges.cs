using System.Security.Cryptography;
using System.Text;

namespace SideHub.Agent.Files;

/// <summary>A changed file of the repository, as the « Changements » view of the explorer lists it.</summary>
/// <param name="Path">From the place's root, with <c>/</c> (the repository's top folder, or the agent's folder holding
/// repositories one level below: then it starts with the repository's folder).</param>
/// <param name="Git">One of <see cref="GitStatus"/>'s states.</param>
/// <param name="OriginalPath">For a rename or a copy, where it came from.</param>
public sealed record FileChange(string Path, string Git, string? OriginalPath)
{
    /// <summary>The index differs from the last commit (<c>git add</c> done).</summary>
    public bool Staged { get; init; }
    /// <summary>The disk differs from the index, or the file is not tracked.</summary>
    public bool Unstaged { get; init; }
    /// <summary>Lines added and removed since the last commit; null for a binary file or when unknown.</summary>
    public int? Added { get; init; }
    public int? Removed { get; init; }
    /// <summary>When the file last changed on the disk; null for a deleted file.</summary>
    public DateTime? ModifiedAt { get; init; }
}

/// <summary>The changed files of a place, or why they could not be listed (<see cref="Error"/>).</summary>
/// <param name="Fingerprint">Changes whenever the list would: HEAD, git status, and the size and time of each file listed.</param>
/// <param name="Unchanged">The fingerprint is the one the page sent: no list is sent.</param>
/// <param name="Repositories">The agent's folder is not a repository: the repositories one level below, listed together.</param>
public sealed record ChangesListing(IReadOnlyList<FileChange>? Changes, bool Truncated, string? Error)
{
    public string? Fingerprint { get; init; }
    public bool Unchanged { get; init; }
    public IReadOnlyList<string>? Repositories { get; init; }
}

/// <summary>The version of a file in the last commit (HEAD), for the diff of the explorer; or why it is not sent.</summary>
public sealed record OriginalContent(string? Content, string? Error);

/// <summary>
/// The « Changements » view of the code explorer (side_hub docs/plans/2026-12-10-explorateur-de-code-design.md, lot 2
/// and « Changements en direct »): the files that differ from the last commit, and the last commit's version of one of
/// them for its diff. Read with git, nothing written: the working tree against HEAD, as a review reads it (staged or
/// not). The page polls it while a CLI works: a light fingerprint first (git status and a stat of the files listed), the
/// lines counted only when it moved.
/// </summary>
public static class FileChanges
{
    /// <summary>A task's worktree rarely holds more; past it the view says the list is cut.</summary>
    public const int MaxChanges = 1000;
    /// <summary>Repositories one level below the agent's folder read together, at most.</summary>
    public const int MaxRepositories = 20;
    /// <summary>Bytes read on the disk to count the lines of new files, for one listing.</summary>
    private const long CountBudgetBytes = 20 * 1024 * 1024;

    // Why the changes or a file's last version are not sent
    public const string NoRepository = "no-repository";
    /// <summary>The file is not in the last commit (added, untracked, or no commit yet): its diff is all additions.</summary>
    public const string NotInHead = "not-in-head";
    public const string GitFailed = "git-failed";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>One repository read: its changes (paths from its top folder) and what the fingerprint takes of it.</summary>
    private sealed record RepositoryState(string Root, string Prefix, string Head, string Status, List<FileChange> Changes, bool Truncated);

    /// <summary>
    /// The changed files below <paramref name="root"/> (the repository's top folder), by path: one
    /// <c>git status --porcelain=v1 -z --untracked-files=all</c>, ignored files left out, the files of a new folder one
    /// by one. <see cref="GitFailed"/> when git did not answer. <paramref name="since"/>: the fingerprint of the list
    /// the page shows; the same one answers <see cref="ChangesListing.Unchanged"/>.
    /// </summary>
    public static async Task<ChangesListing> ListAsync(string root, CancellationToken ct, string? since = null)
    {
        var state = await ReadStateAsync(root, string.Empty, MaxChanges, ct);
        return state is null ? new ChangesListing(null, false, GitFailed) : await CompleteAsync([state], since, null, ct);
    }

    /// <summary>
    /// The agent's folder is not a repository: the changes of the repositories one level below it (the folders holding a
    /// <c>.git</c>, links never followed), together, each path starting with its repository's folder.
    /// <see cref="NoRepository"/> when there is none.
    /// </summary>
    public static async Task<ChangesListing> ListBelowAsync(string folder, CancellationToken ct, string? since = null)
    {
        var names = RepositoriesBelow(folder);
        if (names.Count == 0)
            return new ChangesListing(null, false, NoRepository);
        var states = new List<RepositoryState>();
        var room = MaxChanges;
        foreach (var name in names)
        {
            var state = await ReadStateAsync(Path.Combine(folder, name), name + "/", room, ct);
            if (state is null)
                return new ChangesListing(null, false, GitFailed);
            states.Add(state);
            room -= state.Changes.Count;
        }
        return await CompleteAsync(states, since, names, ct);
    }

    /// <summary>The folders one level below <paramref name="folder"/> that are repositories, by name.</summary>
    public static IReadOnlyList<string> RepositoriesBelow(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateDirectories()
                .Where(d => d.LinkTarget is null && !d.Attributes.HasFlag(FileAttributes.ReparsePoint) && !d.Name.StartsWith('.')
                            && (Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git"))))
                .Select(d => d.Name)
                .Order(StringComparer.Ordinal)
                .Take(MaxRepositories)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }

    private static async Task<RepositoryState?> ReadStateAsync(string root, string prefix, int room, CancellationToken ct)
    {
        var status = await GitCommand.RunAsync(root, Timeout,
            ["--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=all"], ct: ct);
        if (status is not { Succeeded: true })
            return null;
        // No commit yet: no HEAD, every file is new
        var head = await GitCommand.RunAsync(root, Timeout, ["rev-parse", "--verify", "--quiet", "HEAD"], ct: ct);
        if (head is null)
            return null;
        var parsed = Parse(status.Output, room);
        return new RepositoryState(root, prefix, head.Succeeded ? head.Output.Trim() : string.Empty, status.Output, [.. parsed.Changes!], parsed.Truncated);
    }

    /// <summary>The fingerprint of the states, then, unless it is <paramref name="since"/>, the lines and times of each file.</summary>
    private static async Task<ChangesListing> CompleteAsync(
        List<RepositoryState> states, string? since, IReadOnlyList<string>? repositories, CancellationToken ct)
    {
        var hash = new StringBuilder();
        var stamped = new List<(RepositoryState State, List<FileChange> Changes)>();
        foreach (var state in states)
        {
            hash.Append(state.Prefix).Append('\0').Append(state.Head).Append('\0').Append(state.Status).Append('\0');
            var changes = new List<FileChange>(state.Changes.Count);
            foreach (var change in state.Changes)
            {
                var (modifiedAt, size) = Stat(state.Root, change.Path);
                hash.Append(change.Path).Append('\0').Append(modifiedAt?.Ticks).Append('\0').Append(size).Append('\0');
                changes.Add(change with { ModifiedAt = modifiedAt });
            }
            stamped.Add((state, changes));
        }
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hash.ToString())))[..32];
        if (since == fingerprint)
            return new ChangesListing(null, false, null) { Fingerprint = fingerprint, Unchanged = true, Repositories = repositories };

        var all = new List<FileChange>();
        var budget = CountBudgetBytes;
        foreach (var (state, changes) in stamped)
        {
            var lines = state.Head.Length > 0 ? await NumstatAsync(state.Root, ct) : new Dictionary<string, (int?, int?)>();
            foreach (var change in changes)
            {
                var counted = change;
                if (lines.TryGetValue(change.Path, out var numbers))
                    counted = change with { Added = numbers.Item1, Removed = numbers.Item2 };
                else if (change.Git is GitStatus.Untracked or GitStatus.Added && CountLines(state.Root, change.Path, ref budget) is { } count)
                    counted = change with { Added = count, Removed = 0 };
                all.Add(counted with
                {
                    Path = state.Prefix + counted.Path,
                    OriginalPath = counted.OriginalPath is null ? null : state.Prefix + counted.OriginalPath,
                });
            }
        }
        all.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new ChangesListing(all, states.Any(s => s.Truncated), null) { Fingerprint = fingerprint, Repositories = repositories };
    }

    /// <summary>When a file listed last changed and its size: null for one that is gone (deleted) or a link.</summary>
    private static (DateTime? ModifiedAt, long? Size) Stat(string root, string path)
    {
        try
        {
            var info = new FileInfo(Path.Combine(root, path));
            if (!info.Exists || info.LinkTarget is not null)
                return (null, null);
            return (DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc), info.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Lines added and removed by each file since the last commit, the index and the disk together:
    /// <c>git diff HEAD --numstat -z -M</c>, by path (a rename by its new path). Empty when git did not answer.
    /// </summary>
    private static async Task<Dictionary<string, (int?, int?)>> NumstatAsync(string root, CancellationToken ct)
    {
        var result = await GitCommand.RunAsync(root, Timeout,
            ["--no-optional-locks", "diff", "HEAD", "--numstat", "-z", "-M", "--no-color", "--no-ext-diff", "--no-textconv"], ct: ct);
        return result is { Succeeded: true } ? ParseNumstat(result.Output) : [];
    }

    /// <summary>The output of <c>git diff --numstat -z</c>: <c>added\tremoved\tpath\0</c>, or for a rename
    /// <c>added\tremoved\t\0from\0to\0</c>; <c>-</c> for a binary file.</summary>
    public static Dictionary<string, (int?, int?)> ParseNumstat(string output)
    {
        var lines = new Dictionary<string, (int?, int?)>(StringComparer.Ordinal);
        var records = output.Split('\0');
        for (var i = 0; i < records.Length; i++)
        {
            var parts = records[i].Split('\t', 3);
            if (parts.Length != 3)
                continue;
            var path = parts[2];
            if (path.Length == 0)
            {
                // A rename: from, then to
                if (i + 2 >= records.Length)
                    break;
                path = records[i + 2];
                i += 2;
            }
            lines[path] = (Count(parts[0]), Count(parts[1]));
        }
        return lines;

        static int? Count(string text) => int.TryParse(text, out var n) && n >= 0 ? n : null;
    }

    /// <summary>The lines of a new file on the disk, as git counts them; null for a binary, a link, or past the budget.</summary>
    private static int? CountLines(string root, string path, ref long budget)
    {
        try
        {
            var info = new FileInfo(Path.Combine(root, path));
            if (!info.Exists || info.LinkTarget is not null || info.Length > FileExplorer.MaxFileBytes || info.Length > budget)
                return null;
            budget -= info.Length;
            var bytes = File.ReadAllBytes(info.FullName);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
                return null;
            var count = bytes.Count(b => b == (byte)'\n');
            return bytes.Length > 0 && bytes[^1] != (byte)'\n' ? count + 1 : count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The output of <c>git status --porcelain=v1 -z</c>, <paramref name="max"/> files at most.</summary>
    public static ChangesListing Parse(string output, int max = MaxChanges)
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
            if (changes.Count >= max)
            {
                truncated = true;
                break;
            }
            var git = GitStatus.Meaning(code);
            var untracked = code == "??";
            changes.Add(new FileChange(path, git, string.IsNullOrEmpty(from) ? null : from)
            {
                Staged = !untracked && (code[0] != ' ' || git == GitStatus.Conflict),
                Unstaged = untracked || code[1] != ' ' || git == GitStatus.Conflict,
            });
        }
        changes.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new ChangesListing(changes, truncated, null);
    }

    /// <summary>
    /// The agent's folder is not a repository: <paramref name="path"/>'s last committed version in the repository one
    /// level below that holds it (<see cref="ListBelowAsync"/>), or <see cref="NoRepository"/>.
    /// </summary>
    public static Task<OriginalContent> ReadOriginalBelowAsync(string folder, string path, Func<string, string>? mask, CancellationToken ct)
    {
        if (FileExplorer.Segments(path) is not { Length: > 1 } segments)
            return Task.FromResult(new OriginalContent(null, NoRepository));
        if (!RepositoriesBelow(folder).Contains(segments[0], StringComparer.Ordinal))
            return Task.FromResult(new OriginalContent(null, NoRepository));
        return ReadOriginalAsync(Path.Combine(folder, segments[0]), string.Join('/', segments[1..]), mask, ct);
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

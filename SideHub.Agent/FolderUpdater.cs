using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace SideHub.Agent;

/// <summary>What the repository's folder became when a session opened in it, told to the person by SideHub
/// (<c>pty.started.folder</c>).</summary>
/// <param name="Result"><see cref="FolderSync"/>.</param>
/// <param name="Branch">The branch checked out in the folder.</param>
/// <param name="Target">The remote branch it follows ("origin/develop").</param>
/// <param name="Commits">How many commits it was behind.</param>
public sealed record FolderUpdate(
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("branch")] string Branch,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("commits")] int Commits);

/// <summary>
/// Brings the repository's folder up to date before a session a person opens starts in it, as a <c>git pull</c> would,
/// so that someone who works from several machines never starts from an old version (doc 71). Fast-forward only, by the
/// rules of <see cref="QueueWorktree.FastForwardFolderAsync"/>: whatever is in the way leaves the folder as it is, and
/// the person reads why. The session starts in every case.
/// <para>Shared by the agents of the process: several can have the same folder, and their tabs reopen together after a
/// restart. One update at a time per folder, and one fetch for the sessions opened together.</para>
/// </summary>
public static class FolderUpdater
{
    // The person waits for the terminal.
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FetchReuse = TimeSpan.FromSeconds(10);

    private sealed class Folder
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public (string Target, DateTime At, bool Fetched)? LastFetch;
        /// <summary>What was said last, not repeated for each of the sessions opened together.</summary>
        public FolderUpdate? Told;
    }

    private static readonly ConcurrentDictionary<string, Folder> Folders = new();

    /// <param name="busy">Whether a CLI is at work in the folder: its files must not change under it.</param>
    /// <returns>What to tell the person; null when there is nothing to say (already up to date, not a repository, a
    /// branch the remote does not have, or the same thing just said to a session opened along with this one).</returns>
    public static async Task<FolderUpdate?> UpdateAsync(string directory, Func<bool> busy, Action<string> log, CancellationToken ct)
    {
        if (await GitRepository.OpenAsync(directory) is not { } repository)
            return null;
        var top = repository.TopLevel;
        var folder = Folders.GetOrAdd(top, _ => new Folder());
        await folder.Gate.WaitAsync(ct);
        try
        {
            if (await QueueWorktree.FolderBranchAsync(top, ct) is not { Branch: { } branch, Upstream: { } upstream })
                return null;
            var target = $"{upstream.Remote}/{upstream.RemoteBranch}";

            var reused = folder.LastFetch is { } last && last.Target == target && DateTime.UtcNow - last.At < FetchReuse;
            if (!reused)
            {
                // In English, to tell a branch the remote does not have (never pushed, deleted once merged) from a failure.
                var fetch = await GitCommand.RunAsync(top, FetchTimeout,
                    ["-c", "gc.auto=0", "-c", "maintenance.auto=false",
                     "fetch", "--quiet", "--no-tags", "--no-recurse-submodules", "--no-write-fetch-head", upstream.Remote, upstream.RemoteBranch],
                    keepSshEnvironment: true, ct, new Dictionary<string, string> { ["LC_ALL"] = "C" });
                ct.ThrowIfCancellationRequested();
                if (fetch is { Succeeded: false } && fetch.Error.Contains("couldn't find remote ref", StringComparison.Ordinal))
                    return null;
                if (fetch is not { Succeeded: true })
                    log($"Folder {top}: fetch of {target} failed ({OriginBranch.FirstLine(fetch?.Error) ?? "timed out"})");
                folder.LastFetch = (target, DateTime.UtcNow, fetch is { Succeeded: true });
            }

            // Without the remote's answer, nothing moves: said once, until a fetch succeeds again.
            var unreachable = folder.LastFetch is { Fetched: false };
            var (result, commits) = unreachable
                ? (FolderSync.NotFetched, 0)
                : await QueueWorktree.FastForwardFolderAsync(top, branch, upstream, log, ct, busy);
            var update = new FolderUpdate(result, branch, target, commits);
            var said = update == folder.Told && (reused || unreachable);
            folder.Told = update;
            return said || update is { Result: FolderSync.Updated, Commits: 0 } ? null : update;
        }
        finally
        {
            folder.Gate.Release();
        }
    }
}

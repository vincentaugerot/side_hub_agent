using SideHub.Agent.Outgoing;

namespace SideHub.Agent;

/// <summary>A file of a task's worktree that is not committed: its path from the worktree's root, and
/// <see cref="TaskWorktreeChangeKinds"/>.</summary>
public sealed record TaskWorktreeChange(string Path, string Status);

public static class TaskWorktreeChangeKinds
{
    public const string Modified = "modified";
    public const string Added = "added";
    public const string Deleted = "deleted";
    public const string Renamed = "renamed";
    public const string Untracked = "untracked";
    public const string Conflicted = "conflicted";
}

/// <summary>What a task's worktree holds right now, for "Passer la main" (<c>task.worktree.status</c>).</summary>
/// <param name="Branch">The ticket's branch: checked out there, or the one the worktree is detached on (its tip is HEAD);
/// null when HEAD is on no branch.</param>
/// <param name="Ahead">Commits of HEAD not on its upstream (not on any branch of origin without one); null when git cannot tell.</param>
/// <param name="Upstream">What the branch follows (<c>origin/feature/x</c>); null when it follows nothing.</param>
/// <param name="Error"><see cref="TaskWorktreeStatusErrors"/>; null when read.</param>
public sealed record TaskWorktreeStatus(
    string TaskId, string Path, string? Branch, string? Head, IReadOnlyList<TaskWorktreeChange> Changes,
    bool ChangesTruncated, int? Ahead, string? Upstream, string? Error);

public static class TaskWorktreeStatusErrors
{
    public const string NoWorktree = "no-worktree";
    public const string GitFailed = "git-failed";
}

/// <summary>How "Passer la main" ended (<c>task.handoff</c>).</summary>
/// <param name="Outcome"><see cref="TaskHandoffOutcomes"/>.</param>
/// <param name="Detail">Why it did not push: a sentence, or the last line git wrote (credentials of URLs masked).</param>
public sealed record TaskHandoffResult(string Outcome, string Path, string? Branch, string? Head, string? Detail);

public static class TaskHandoffOutcomes
{
    /// <summary>The branch is on origin as it is here (committed first when files were changed).</summary>
    public const string Pushed = "pushed";
    /// <summary>Nothing to commit and nothing origin does not have already.</summary>
    public const string Nothing = "nothing";
    /// <summary>origin's branch has commits this one does not have: never forced.</summary>
    public const string Rejected = "rejected";
    /// <summary>git failed (credentials, network, no identity to commit with, a protected branch): see the detail.</summary>
    public const string Failed = "failed";
    /// <summary>This agent has no worktree for the task.</summary>
    public const string NoWorktree = "no-worktree";
    /// <summary>The worktree is on no branch and no name was given to make one.</summary>
    public const string NoBranch = "no-branch";
}

public sealed partial class TaskWorktrees
{
    /// <summary>Most changed files listed by <see cref="StatusAsync"/>.</summary>
    public const int MaxChanges = 200;
    /// <summary>The commit message of a hand-over that gives none.</summary>
    public const string DefaultHandoffMessage = "Work in progress handed over from SideHub";

    /// <summary>The state of the task's worktree, read locally (no fetch): its branch, its uncommitted files, its
    /// unpushed commits. Never touches anything.</summary>
    public async Task<TaskWorktreeStatus> StatusAsync(string taskId, CancellationToken ct)
    {
        var path = PathOf(taskId);
        if (!File.Exists(System.IO.Path.Combine(path, ".git")))
            return new TaskWorktreeStatus(taskId, path, null, null, [], false, null, null, TaskWorktreeStatusErrors.NoWorktree);
        var gate = _locks.GetOrAdd(Key(taskId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var state = LoadState(path);
            var head = await Git(path, ct, "rev-parse", "--verify", "--quiet", "HEAD") is { Succeeded: true } rev ? rev.Output.Trim() : null;
            var (branch, _) = await BranchOfAsync(path, state, head, ct);
            if (await ChangesAsync(path, ct) is not { } changes)
                return new TaskWorktreeStatus(taskId, path, branch, head, [], false, null, null, TaskWorktreeStatusErrors.GitFailed);
            var (ahead, upstream) = head is null ? ((int?)0, (string?)null) : await AheadAsync(path, branch, ct);
            return new TaskWorktreeStatus(taskId, path, branch, head, changes.Take(MaxChanges).ToList(),
                changes.Count > MaxChanges, ahead, upstream, null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// "Passer la main": the task's work sent to <c>origin</c> so that the next person's agent fetches it. Changed files
    /// are committed (<c>git add -A</c>, with the machine's git identity, never an imposed author), the branch is made
    /// from HEAD when the worktree is on none (<paramref name="branch"/>), then <c>git push -u origin &lt;branch&gt;</c>,
    /// never forced. Only the task's worktree is touched, never the developer's folder. The caller announces the
    /// worktree's state afterwards, as at the end of a run (<see cref="ReleaseAsync"/>).
    /// </summary>
    public async Task<TaskHandoffResult> HandOverAsync(string taskId, string? branch, string? message, CancellationToken ct)
    {
        var path = PathOf(taskId);
        if (!File.Exists(System.IO.Path.Combine(path, ".git")))
        {
            _log($"Task worktree {path} not handed over: there is none for task {taskId}");
            return new TaskHandoffResult(TaskHandoffOutcomes.NoWorktree, path, null, null, null);
        }
        var gate = _locks.GetOrAdd(Key(taskId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var state = LoadState(path) ?? new State { TaskId = taskId };
            var head = await Git(path, ct, "rev-parse", "--verify", "--quiet", "HEAD") is { Succeeded: true } rev ? rev.Output.Trim() : null;
            var (name, checkedOut) = await BranchOfAsync(path, state, head, ct);
            if (name is null)
            {
                if (branch is not { Length: > 0 } given || string.IsNullOrWhiteSpace(given))
                {
                    _log($"Task worktree {path} not handed over: it is on no branch and no name was given");
                    return new TaskHandoffResult(TaskHandoffOutcomes.NoBranch, path, null, head, null);
                }
                if (!await ValidBranchNameAsync(path, given.Trim(), ct))
                    return Failed(path, null, head, $"{given} is not a valid branch name.");
                name = given.Trim();
            }
            if (!checkedOut && await TakeBranchAsync(path, name, head, ct) is { } notTaken)
                return Failed(path, name, head, notTaken);
            state.Branch = name;
            state.LastUsedAt = DateTimeOffset.UtcNow;
            SaveState(path, state);

            // Changed files committed as they are, with the identity this machine's git has (user.name, user.email).
            if (await ChangesAsync(path, ct) is not { } changes)
                return Failed(path, name, head, "git status failed.");
            var committed = changes.Count > 0;
            if (committed)
            {
                var added = await Git(path, ct, "add", "-A");
                if (added is not { Succeeded: true })
                    return Failed(path, name, head, LastLine(added?.Error) ?? "git add timed out.");
                var commit = await QueueWorktree.Git(path, LocalTimeout * 3, ct, "commit", "--quiet",
                    "-m", string.IsNullOrWhiteSpace(message) ? DefaultHandoffMessage : message.Trim());
                if (commit is not { Succeeded: true })
                    return Failed(path, name, head, LastLine(commit?.Error) ?? LastLine(commit?.Output) ?? "git commit timed out.");
                head = await Git(path, ct, "rev-parse", "HEAD") is { Succeeded: true } after ? after.Output.Trim() : head;
                _log($"Task worktree {path}: {changes.Count} changed file(s) committed on {name} ({Short(head)})");
            }
            if (head is null)
            {
                _log($"Task worktree {path} handed over: nothing (no commit on {name})");
                return new TaskHandoffResult(TaskHandoffOutcomes.Nothing, path, name, null, null);
            }

            // Already on origin as of the last fetch: nothing to send, no network.
            var tracking = $"refs/remotes/{Remote}/{name}";
            if (!committed && await Git(path, ct, "rev-parse", "--verify", "--quiet", $"{tracking}^{{commit}}") is { Succeeded: true }
                && await Git(path, ct, "merge-base", "--is-ancestor", head, tracking) is { ExitCode: 0 })
            {
                _log($"Task worktree {path} handed over: nothing to push, {Remote}/{name} has {Short(head)}");
                return new TaskHandoffResult(TaskHandoffOutcomes.Nothing, path, name, head, null);
            }

            // "--" before the remote, as for git.push: never taken for an option.
            var push = await QueueWorktree.Git(path, OutgoingCommitsReader.PushTimeout, ct, keepSsh: true,
                "push", "--porcelain", "-u", "--", Remote, $"refs/heads/{name}:refs/heads/{name}");
            if (push is null)
                return Failed(path, name, head, $"git push to {Remote} timed out.");
            if (!push.Succeeded)
            {
                var output = push.Output + "\n" + push.Error;
                if (output.Contains("[rejected]", StringComparison.Ordinal))
                {
                    _log($"Task worktree {path} not handed over: {Remote}/{name} has commits this machine does not have, push rejected");
                    return new TaskHandoffResult(TaskHandoffOutcomes.Rejected, path, name, head,
                        $"{Remote}/{name} has commits this machine does not have. In a folder of this repository, check out {name}, integrate {Remote}/{name} (git pull), push it, then hand over again. The agent never forces a push.");
                }
                return Failed(path, name, head, LastLine(push.Error) ?? LastLine(push.Output) ?? "git push failed.");
            }
            if (!committed && push.Output.Split('\n').Any(line => line.StartsWith("=\t", StringComparison.Ordinal)))
            {
                _log($"Task worktree {path} handed over: nothing to push, {Remote}/{name} is up to date");
                return new TaskHandoffResult(TaskHandoffOutcomes.Nothing, path, name, head, null);
            }
            _log($"Task worktree {path} handed over: pushed {name} at {Short(head)} to {Remote}");
            return new TaskHandoffResult(TaskHandoffOutcomes.Pushed, path, name, head, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed(path, null, null, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    private TaskHandoffResult Failed(string path, string? branch, string? head, string detail)
    {
        _log($"Task worktree {path} not handed over: {detail}");
        return new TaskHandoffResult(TaskHandoffOutcomes.Failed, path, branch, head, detail);
    }

    /// <summary>The ticket's branch of the worktree: the one checked out there, else the noted one when the worktree is
    /// detached on its tip (between two runs); null when HEAD is on no branch.</summary>
    private async Task<(string? Branch, bool CheckedOut)> BranchOfAsync(string path, State? state, string? head, CancellationToken ct)
    {
        if (await Git(path, ct, "symbolic-ref", "--quiet", "--short", "HEAD") is { Succeeded: true } symbolic
            && symbolic.Output.Trim() is { Length: > 0 } current)
            return (current, true);
        if (state?.Branch is { } noted && head is not null
            && await Git(path, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{noted}^{{commit}}") is { Succeeded: true } tip
            && tip.Output.Trim() == head)
            return (noted, false);
        return (null, false);
    }

    /// <summary>The worktree detached on HEAD put on <paramref name="branch"/>: the existing branch when its tip is HEAD,
    /// else a new one made there. Why not, for the person; null when done.</summary>
    private async Task<string?> TakeBranchAsync(string path, string branch, string? head, CancellationToken ct)
    {
        if (await Git(path, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}^{{commit}}") is { Succeeded: true } tip)
        {
            if (tip.Output.Trim() != head)
                return $"The branch {branch} already exists on this machine at another commit than the task's worktree. Give another name.";
            if (await QueueWorktree.CheckedOutElsewhereAsync(path, branch, path, ct) is { } elsewhere)
                return $"The branch {branch} of this task is checked out in {elsewhere}. Check out another branch there (commit or stash first), then hand over again.";
            var checkedOut = await Git(path, ct, "checkout", "--quiet", branch);
            return checkedOut is { Succeeded: true } ? null : LastLine(checkedOut?.Error) ?? $"git checkout {branch} timed out.";
        }
        var created = await Git(path, ct, "checkout", "--quiet", "-b", branch);
        if (created is not { Succeeded: true })
            return LastLine(created?.Error) ?? $"git checkout -b {branch} timed out.";
        _log($"Task worktree {path}: branch {branch} created at {Short(head)}");
        return null;
    }

    /// <summary>The files not committed (<c>git status</c>, ignored files left out); null when git fails. A folder git
    /// does not follow yet is listed file by file (<c>--untracked-files=all</c>): the person sees what the hand-over
    /// will commit, not only the folder's name.</summary>
    private static async Task<List<TaskWorktreeChange>?> ChangesAsync(string path, CancellationToken ct)
    {
        if (await Git(path, ct, "status", "--porcelain=v1", "-z", "--untracked-files=all") is not { Succeeded: true } status)
            return null;
        var changes = new List<TaskWorktreeChange>();
        var entries = status.Output.Split('\0');
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4)
                continue;
            var code = entry[..2];
            changes.Add(new TaskWorktreeChange(entry[3..], ChangeKind(code)));
            // A rename or copy is followed by its old path.
            if (code.Contains('R') || code.Contains('C'))
                i++;
        }
        return changes;
    }

    private static string ChangeKind(string code) => code switch
    {
        "??" => TaskWorktreeChangeKinds.Untracked,
        _ when code.Contains('U') || code is "AA" or "DD" => TaskWorktreeChangeKinds.Conflicted,
        _ when code.Contains('R') => TaskWorktreeChangeKinds.Renamed,
        _ when code.Contains('A') || code.Contains('C') => TaskWorktreeChangeKinds.Added,
        _ when code.Contains('D') => TaskWorktreeChangeKinds.Deleted,
        _ => TaskWorktreeChangeKinds.Modified,
    };

    /// <summary>Commits of HEAD not on the branch's upstream (as of the last fetch), else not on any branch of origin;
    /// and the upstream's name. Null when git cannot tell.</summary>
    private static async Task<(int? Ahead, string? Upstream)> AheadAsync(string path, string? branch, CancellationToken ct)
    {
        string? upstream = null;
        var (read, failed) = branch is null ? default : await OutgoingCommitsReader.UpstreamAsync(path, branch, ct);
        if (failed)
            return (null, null);
        if (read is { } followed)
        {
            upstream = $"{followed.Remote}/{followed.RemoteBranch}";
            if (await Git(path, ct, "rev-parse", "--verify", "--quiet", $"{followed.Ref}^{{commit}}") is { Succeeded: true })
                return (await CountAsync(path, ct, "rev-list", "--count", "HEAD", "--not", followed.Ref), upstream);
        }
        if (await Git(path, ct, "remote") is not { Succeeded: true } remotes
            || !remotes.Output.Split('\n', StringSplitOptions.TrimEntries).Contains(Remote))
            return (null, upstream);
        return (await CountAsync(path, ct, "rev-list", "--count", "HEAD", "--not", $"--remotes={Remote}"), upstream);
    }

    private static async Task<int?> CountAsync(string path, CancellationToken ct, params string[] args) =>
        await Git(path, ct, args) is { Succeeded: true } counted && int.TryParse(counted.Output.Trim(), out var count) ? count : null;

    /// <summary>The last line git wrote, hints left out, credentials of URLs masked.</summary>
    private static string? LastLine(string? output) =>
        output?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => !line.StartsWith("hint:", StringComparison.Ordinal)) is { } line
            ? OutgoingCommitsReader.MaskCredentials(line)
            : null;

    private static string Short(string? sha) => sha is null ? "no commit" : sha[..Math.Min(8, sha.Length)];
}

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SideHub.Agent;

/// <summary>What <see cref="TaskWorktrees.PrepareAsync"/> decided for a run of a task: its worktree, a refusal said to
/// the person (nothing starts), or neither (the run goes to the agent's folder, as before).</summary>
public sealed record TaskWorktreePreparation(PreparedWorktree? Worktree, string? Refusal)
{
    public static TaskWorktreePreparation InFolder { get; } = new(null, null);
}

/// <summary>What a task's worktree held when its run ended: announced to the backend (<c>task.worktree</c>).</summary>
public sealed record TaskWorktreeState(string TaskId, string Path, string? Branch, string? Head);

/// <summary>
/// Where the agent steps of a workflow execution that leads a task run: a git worktree of the agent's repository for
/// that task, at <c>~/.sidehub/worktrees/&lt;agentId&gt;-tasks/&lt;task&gt;</c>, kept from one step to the next
/// (implementation, review fixes, changes asked at delivery or acceptance), never the folder the developer works in.
/// <para>Created detached at the tip of the default branch (<c>origin/HEAD</c>, fetched): the CLI makes the ticket's branch
/// as the project names them. The branch is checked out there only while a run works: when it ends, the agent notes it
/// and detaches the worktree on the same commit, so the developer can check it out in their own folder between two steps.
/// The next run checks it out again at its tip of the moment, with whatever the developer committed on it; when it is
/// checked out elsewhere at that moment, the run is refused with where, never started detached under the developer.</para>
/// <para>When the backend names the ticket's branch (<see cref="BranchVariable"/>: a step by hand on another person's
/// agent), it is fetched from <c>origin</c> first: created here to follow <c>origin/&lt;branch&gt;</c>, or fast-forwarded to it;
/// a branch that diverged refuses the run with what to do, never rewritten. The branch travels from one machine to the
/// next through <c>origin</c>: the person who finishes hands it over (<see cref="HandOverAsync"/>), the next one fetches it.</para>
/// <para>Removed when the backend no longer lists its task as active (<c>task.worktrees.active</c>), or after 30 days
/// unused, only when it holds no uncommitted change: the branch stays, with its commits. Never <c>git worktree prune</c>.</para>
/// </summary>
public sealed partial class TaskWorktrees
{
    /// <summary>In a pty.start's environment (<see cref="QueueWorktree.PlaceVariable"/>): the run works in its task's worktree.</summary>
    public const string TaskPlace = "task";
    /// <summary>In a pty.start's environment: the ticket's branch as the backend knows it, to fetch from <c>origin</c>.</summary>
    public const string BranchVariable = "SIDEHUB_TASK_BRANCH";
    private const string Remote = "origin";
    public static readonly TimeSpan Unused = TimeSpan.FromDays(30);

    // Someone waits for the terminal: a slow remote must not hold it (the last fetched state will do).
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(4);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    /// <summary>The folder of this agent's task worktrees, each with a <c>.json</c> state and a <c>.setup</c> marker beside it.</summary>
    public string Directory { get; }

    /// <param name="agentKey">The agent's id: each agent of a repository has its own worktrees.</param>
    /// <param name="baseDirectory">Folder of the agents' worktrees; <c>~/.sidehub/worktrees</c> by default. Not inside
    /// the queue's worktree, which is <c>&lt;base&gt;/&lt;agentId&gt;</c> itself.</param>
    public TaskWorktrees(string agentKey, Action<string> log, string? baseDirectory = null)
    {
        _log = log;
        baseDirectory ??= System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sidehub", "worktrees");
        Directory = System.IO.Path.Combine(baseDirectory, $"{agentKey}-tasks");
    }

    /// <summary>The worktree of a task (a GUID, any format): 12 hex digits keep Windows paths short.</summary>
    public string PathOf(string taskId) =>
        System.IO.Path.Combine(Directory, Key(taskId));

    /// <summary>
    /// The task's worktree, ready for a run: created the first time, its branch checked out again after. A refusal when
    /// the branch is checked out elsewhere or cannot be checked out, or when the worktree's files could not be written
    /// (the person reads it as the run's failure).
    /// <see cref="TaskWorktreePreparation.InFolder"/> when no worktree can be used (not a repository, git failing): the
    /// run works in the agent's folder, as before.
    /// </summary>
    /// <param name="taskBranch">The ticket's branch named by the backend (<see cref="BranchVariable"/>), fetched from
    /// <c>origin</c> and taken as the task's; null, or absent from <c>origin</c>: the branch this machine noted, if any.</param>
    public async Task<TaskWorktreePreparation> PrepareAsync(
        string repositoryDirectory, string taskId, CancellationToken ct, string? taskBranch = null)
    {
        var path = PathOf(taskId);
        var gate = _locks.GetOrAdd(Key(taskId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await GitRepository.OpenAsync(repositoryDirectory) is not { } repository)
                return InFolder($"the agent's folder is not a git repository");
            var top = repository.TopLevel;
            var state = LoadState(path) ?? new State { TaskId = taskId };

            // Fetched before the worktree is made: a new one then starts from the ticket's branch, without a second fetch.
            string? remoteBranch = null;
            if (taskBranch is { Length: > 0 })
            {
                if (await ValidBranchNameAsync(top, taskBranch, ct))
                    remoteBranch = await FetchTaskBranchAsync(top, path, taskBranch, ct);
                else
                    _log($"Task worktree {path}: {taskBranch} is not a valid branch name, ignored");
            }

            if (!File.Exists(System.IO.Path.Combine(path, ".git")) && await CreateAsync(top, path, remoteBranch, ct) is { } failure)
                return InFolder(failure);
            // Refused, never sent to the developer's folder: the next start goes on with the files.
            if (await WorktreeFiles.FillAsync(path, _log, ct) is { } unfilled)
            {
                _log($"Task worktree {path} not used: {unfilled}");
                return new TaskWorktreePreparation(null,
                    $"The agent's worktree of this task ({path}) is not ready: {unfilled}. Run the step again.");
            }

            if (remoteBranch is not null)
            {
                if (await FollowOriginAsync(top, path, taskBranch!, remoteBranch, ct) is { } diverged)
                    return new TaskWorktreePreparation(null, diverged);
                state.Branch = taskBranch;
            }

            if (state.Branch is not null && await CheckOutAsync(top, path, state, ct) is { } refusal)
                return new TaskWorktreePreparation(null, refusal);

            state.LastUsedAt = DateTimeOffset.UtcNow;
            SaveState(path, state);
            await QueueWorktree.LinkClaudeLocalSettingsAsync(top, path, _log, ct);
            var setup = QueueWorktree.PendingSetup(top, SetupMarker(path), _log);
            return new TaskWorktreePreparation(new PreparedWorktree(path, state.Branch ?? "", setup), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return InFolder(ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The environment of a run's terminal in the task's worktree (setup, and the repository's folder).</summary>
    public IReadOnlyDictionary<string, string> TerminalEnvironment(string repositoryDirectory, string path, string? setup) =>
        QueueWorktree.TerminalEnvironment(repositoryDirectory, setup, SetupMarker(path));

    /// <summary>
    /// A run of the task ended in <paramref name="path"/>: the branch its CLI checked out is noted as the task's, and the
    /// worktree detached on the same commit (its files and changes stay) so that the branch is free. Nothing while
    /// another run still works there (<paramref name="othersWorking"/>), nor for a folder that is not a task's worktree.
    /// </summary>
    public async Task<TaskWorktreeState?> ReleaseAsync(string path, bool othersWorking, CancellationToken ct)
    {
        if (!IsTaskWorktree(path) || LoadState(path) is not { } state)
            return null;
        var gate = _locks.GetOrAdd(System.IO.Path.GetFileName(path), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var branch = await Git(path, ct, "symbolic-ref", "--quiet", "--short", "HEAD") is { Succeeded: true } symbolic
                         && symbolic.Output.Trim() is { Length: > 0 } name ? name : null;
            var head = await Git(path, ct, "rev-parse", "HEAD") is { Succeeded: true } rev ? rev.Output.Trim() : null;
            if (branch is not null)
            {
                state.Branch = branch;
                if (othersWorking)
                    _log($"Task worktree {path} keeps {branch} checked out: another run works there");
                else if (await Git(path, ct, "checkout", "--quiet", "--detach") is { Succeeded: true })
                    _log($"Task worktree {path}: {branch} at {head?[..Math.Min(8, head.Length)]} is free again");
                else
                    _log($"Task worktree {path} keeps {branch} checked out: git checkout --detach failed");
            }
            state.LastUsedAt = DateTimeOffset.UtcNow;
            SaveState(path, state);
            return new TaskWorktreeState(state.TaskId, path, state.Branch, head);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"Task worktree {path} not released: {ex.Message}");
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Removes the worktrees of the tasks no longer active (<paramref name="activeTaskIds"/>, null to keep them all) and
    /// those unused for <see cref="Unused"/>, unless a run works there (<paramref name="inUse"/>) or they hold
    /// uncommitted changes (kept, and said). The branch and its commits stay. Returns the tasks whose worktree was removed.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveInactiveAsync(
        string repositoryDirectory, IReadOnlyCollection<string>? activeTaskIds, Func<string, bool> inUse, CancellationToken ct)
    {
        if (!System.IO.Directory.Exists(Directory) || await GitRepository.OpenAsync(repositoryDirectory) is not { } repository)
            return [];
        var active = activeTaskIds?.Select(Key).ToHashSet(StringComparer.Ordinal);
        var removed = new List<string>();
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            var path = file[..^".json".Length];
            if (LoadState(path) is not { } state)
                continue;
            var stale = DateTimeOffset.UtcNow - state.LastUsedAt > Unused;
            if (!stale && (active is null || active.Contains(Key(state.TaskId))))
                continue;
            if (inUse(path))
                continue;
            if (await RemoveAsync(repository.TopLevel, path, stale ? "unused for 30 days" : "its task is no longer led by a workflow", ct))
                removed.Add(state.TaskId);
        }
        return removed;
    }

    private async Task<bool> RemoveAsync(string top, string path, string why, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(System.IO.Path.GetFileName(path), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(System.IO.Path.Combine(path, ".git")))
            {
                // Ignored files (dependencies, builds) go with it; anything else not committed is someone's work.
                if (await Git(path, ct, "status", "--porcelain") is not { Succeeded: true } status)
                {
                    _log($"Task worktree {path} kept ({why}): git status failed");
                    return false;
                }
                if (status.Output.Trim().Length > 0)
                {
                    _log($"Task worktree {path} kept ({why}): it holds uncommitted changes");
                    return false;
                }
                var removed = await QueueWorktree.Git(top, LocalTimeout * 3, ct, "worktree", "remove", "--force", path);
                if (removed is not { Succeeded: true })
                {
                    _log($"Task worktree {path} kept ({why}): git worktree remove failed ({QueueWorktree.FirstLine(removed?.Error) ?? "timed out"})");
                    return false;
                }
            }
            File.Delete(path + ".json");
            File.Delete(SetupMarker(path));
            _log($"Task worktree {path} removed ({why}), its branch stays");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"Task worktree {path} kept ({why}): {ex.Message}");
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Whether <paramref name="path"/> is one of this agent's task worktrees.</summary>
    public bool IsTaskWorktree(string path) =>
        System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) is { } parent && QueueWorktree.SamePath(parent, Directory);

    /// <summary>Created detached at <paramref name="startAt"/> (the ticket's branch on origin, just fetched), else at the
    /// tip of the default branch (fetched), else of the folder's HEAD, its files not written yet
    /// (<see cref="WorktreeFiles"/>); null when done.</summary>
    private async Task<string?> CreateAsync(string top, string path, string? startAt, CancellationToken ct)
    {
        if (System.IO.Directory.Exists(path) && System.IO.Directory.EnumerateFileSystemEntries(path).Any())
            return $"{path} exists and is not a worktree";
        PrivateFiles.CreateDirectory(Directory);

        var start = startAt ?? "HEAD";
        if (startAt is null && await QueueWorktree.Git(top, LocalTimeout, ct, "symbolic-ref", "--quiet", "refs/remotes/origin/HEAD") is { Succeeded: true } originHead
            && originHead.Output.Trim() is { Length: > 0 } remoteRef && remoteRef.StartsWith("refs/remotes/origin/", StringComparison.Ordinal))
        {
            var branch = remoteRef["refs/remotes/origin/".Length..];
            var fetched = await QueueWorktree.Git(top, FetchTimeout, ct, keepSsh: true, "fetch", "--quiet", "--no-tags", "origin", branch);
            if (fetched is not { Succeeded: true })
                _log($"Task worktree {path}: fetch of origin/{branch} failed ({QueueWorktree.FirstLine(fetched?.Error) ?? "timed out"}), the last fetched state is used");
            start = remoteRef;
        }
        // --force reuses the registration of a worktree deleted by hand. Never "worktree prune": it would also drop the
        // developer's own worktrees that are only missing for now.
        var add = await QueueWorktree.Git(top, LocalTimeout * 3, ct, "worktree", "add", "--quiet", "--force", "--no-checkout", "--detach", path, start);
        if (add is not { Succeeded: true })
            return $"git worktree add failed ({QueueWorktree.FirstLine(add?.Error) ?? "timed out"})";
        _log($"Task worktree created at {path}, detached at {start}");
        return null;
    }

    /// <summary>The task's branch checked out in its worktree; a refusal for the person when it cannot be. A branch gone
    /// (merged and deleted) is forgotten: the worktree stays where it is, and the CLI makes a new one.</summary>
    private async Task<string?> CheckOutAsync(string top, string path, State state, CancellationToken ct)
    {
        var branch = state.Branch!;
        if (await Git(path, ct, "symbolic-ref", "--quiet", "--short", "HEAD") is { Succeeded: true } current && current.Output.Trim() == branch)
            return null;
        if (await Git(path, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}") is not { Succeeded: true })
        {
            _log($"Task worktree {path}: its branch {branch} is gone, the run starts from where the worktree is");
            state.Branch = null;
            return null;
        }
        if (await CheckedOutElsewhereAsync(top, path, branch, ct) is { } refusal)
            return refusal;
        var checkedOut = await Git(path, ct, "checkout", "--quiet", branch);
        if (checkedOut is not { Succeeded: true })
        {
            var error = QueueWorktree.FirstLine(checkedOut?.Error) ?? "timed out";
            _log($"Task worktree {path} not used: git checkout {branch} failed ({error})");
            return $"The agent's worktree of this task ({path}) could not check out its branch {branch}: {error}.";
        }
        _log($"Task worktree {path} back on {branch}");
        return null;
    }

    /// <summary>The refusal said when <paramref name="branch"/> is checked out in another folder than the task's worktree
    /// (the developer's); null when it is not.</summary>
    private async Task<string?> CheckedOutElsewhereAsync(string top, string path, string branch, CancellationToken ct)
    {
        if (await QueueWorktree.CheckedOutElsewhereAsync(top, branch, path, ct) is not { } elsewhere)
            return null;
        _log($"Task worktree {path} not used: its branch {branch} is checked out in {elsewhere}");
        return $"The branch {branch} of this task is checked out in {elsewhere}. Check out another branch there (commit or stash first), then run the step again: the agent works on the branch in its own worktree.";
    }

    /// <summary>
    /// <c>git fetch origin &lt;branch&gt;</c>, within the short delay of a run's start: the remote-tracking ref of the
    /// ticket's branch (<c>refs/remotes/origin/&lt;branch&gt;</c>) when this machine has it afterwards (the last fetched
    /// state when the fetch fails); null when origin has no such branch, or this machine never fetched it.
    /// </summary>
    private async Task<string?> FetchTaskBranchAsync(string top, string path, string branch, CancellationToken ct)
    {
        var tracking = $"refs/remotes/{Remote}/{branch}";
        var fetched = await QueueWorktree.Git(top, FetchTimeout, ct, keepSsh: true,
            "fetch", "--quiet", "--no-tags", Remote, $"+refs/heads/{branch}:{tracking}");
        var known = await Git(top, ct, "rev-parse", "--verify", "--quiet", $"{tracking}^{{commit}}") is { Succeeded: true };
        if (fetched is { Succeeded: true })
            _log($"Task worktree {path} fetched {Remote}/{branch}");
        else if (known)
            _log($"Task worktree {path}: fetch of {Remote}/{branch} failed ({QueueWorktree.FirstLine(fetched?.Error) ?? "timed out"}), the last fetched state is used");
        else
            _log($"Task worktree {path}: {Remote}/{branch} not found ({QueueWorktree.FirstLine(fetched?.Error) ?? "timed out"}), the run starts as before");
        return known ? tracking : null;
    }

    /// <summary>
    /// The local <paramref name="branch"/> brought to <paramref name="tracking"/> (its tip on origin, just fetched):
    /// created to follow it when this machine has none, fast-forwarded when it is behind, left alone when it is ahead
    /// (commits of this machine not pushed yet). A refusal for the person when it diverged, or when it is checked out in
    /// another folder (never moved under the developer); null otherwise.
    /// </summary>
    private async Task<string?> FollowOriginAsync(string top, string path, string branch, string tracking, CancellationToken ct)
    {
        var local = $"refs/heads/{branch}";
        if (await Git(top, ct, "rev-parse", "--verify", "--quiet", $"{local}^{{commit}}") is not { Succeeded: true } localTip)
        {
            var created = await Git(top, ct, "branch", "--quiet", "--track", branch, tracking);
            if (created is not { Succeeded: true })
            {
                var error = QueueWorktree.FirstLine(created?.Error) ?? "timed out";
                _log($"Task worktree {path} not used: git branch {branch} failed ({error})");
                return $"The agent could not create the branch {branch} of this task from {Remote}/{branch}: {error}.";
            }
            _log($"Task worktree {path}: {branch} created from {Remote}/{branch}, which it follows");
            return null;
        }
        if (await CheckedOutElsewhereAsync(top, path, branch, ct) is { } elsewhere)
            return elsewhere;

        var localSha = localTip.Output.Trim();
        var remoteSha = await Git(top, ct, "rev-parse", $"{tracking}^{{commit}}") is { Succeeded: true } r ? r.Output.Trim() : null;
        if (remoteSha is null || remoteSha == localSha)
            return null;
        if (await Git(top, ct, "merge-base", "--is-ancestor", remoteSha, localSha) is { ExitCode: 0 })
        {
            _log($"Task worktree {path}: {branch} is ahead of {Remote}/{branch} (commits of this machine not pushed yet), kept");
            return null;
        }
        if (await Git(top, ct, "merge-base", "--is-ancestor", localSha, remoteSha) is not { ExitCode: 0 })
        {
            var counts = await Git(top, ct, "rev-list", "--left-right", "--count", $"{localSha}...{remoteSha}") is { Succeeded: true } c
                         && c.Output.Split('\t', StringSplitOptions.TrimEntries) is [var mine, var theirs] ? (mine, theirs) : ("some", "some");
            _log($"Task worktree {path} not used: {branch} diverged from {Remote}/{branch} ({counts.Item1} commit(s) here, {counts.Item2} there)");
            return $"The branch {branch} of this task diverged: this machine has {counts.Item1} commit(s) that {Remote} does not have, and {Remote} has {counts.Item2} that this machine does not have."
                   + $" In a folder of this repository, check out {branch}, integrate {Remote}/{branch} (git pull, merging or rebasing as your team does), push it, then run the step again."
                   + " The agent never rewrites the ticket's branch by itself.";
        }

        // Checked out in the task's worktree (a run still works there): moved with its files. Otherwise only the ref moves,
        // and only if nothing else moved it meanwhile.
        var forwarded = await Git(path, ct, "symbolic-ref", "--quiet", "--short", "HEAD") is { Succeeded: true } current
                        && current.Output.Trim() == branch
            ? await Git(path, ct, "merge", "--ff-only", "--quiet", tracking)
            : await Git(top, ct, "update-ref", local, remoteSha, localSha);
        if (forwarded is not { Succeeded: true })
        {
            var error = QueueWorktree.FirstLine(forwarded?.Error) ?? "timed out";
            _log($"Task worktree {path} not used: fast-forward of {branch} to {Remote}/{branch} failed ({error})");
            return $"The agent could not bring the branch {branch} of this task up to {Remote}/{branch}: {error}.";
        }
        _log($"Task worktree {path}: {branch} fast-forwarded to {Remote}/{branch} ({remoteSha[..Math.Min(8, remoteSha.Length)]})");
        return null;
    }

    /// <summary>A name git takes for a branch (never an option, never a ref outside refs/heads).</summary>
    private static async Task<bool> ValidBranchNameAsync(string top, string branch, CancellationToken ct) =>
        !branch.StartsWith('-') && await Git(top, ct, "check-ref-format", $"refs/heads/{branch}") is { Succeeded: true };

    private TaskWorktreePreparation InFolder(string reason)
    {
        _log($"Task worktree not used, the run works in the agent's folder: {reason}");
        return TaskWorktreePreparation.InFolder;
    }

    private static string Key(string taskId) =>
        (Guid.TryParse(taskId, out var id) ? id.ToString("N") : new string(taskId.Where(char.IsAsciiLetterOrDigit).ToArray()))[..12];

    private static string SetupMarker(string path) => path + ".setup";

    private static Task<GitCommand.Result?> Git(string directory, CancellationToken ct, params string[] args) =>
        QueueWorktree.Git(directory, LocalTimeout, ct, args);

    private sealed class State
    {
        [JsonPropertyName("taskId")]
        public string TaskId { get; set; } = "";

        /// <summary>The ticket's branch, as the CLI named it; null until a run made one.</summary>
        [JsonPropertyName("branch")]
        public string? Branch { get; set; }

        [JsonPropertyName("lastUsedAt")]
        public DateTimeOffset LastUsedAt { get; set; }
    }

    private State? LoadState(string path)
    {
        try
        {
            return File.Exists(path + ".json") ? JsonSerializer.Deserialize<State>(File.ReadAllText(path + ".json")) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _log($"Task worktree state {path}.json unreadable: {ex.Message}");
            return null;
        }
    }

    private static void SaveState(string path, State state) =>
        PrivateFiles.WriteAllText(path + ".json", JsonSerializer.Serialize(state, Json));
}

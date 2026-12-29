using System.Text.Json;
using SideHub.Agent.Outgoing;

namespace SideHub.Agent;

/// <summary>The queue's worktree, ready for a task: its path, its branch, and the setup command to run in the task's
/// terminal before the CLI (null when there is none, or when it already succeeded there).</summary>
/// <param name="Behind">Commits of <paramref name="Base"/> the branch lacks because it could not be fast-forwarded
/// (diverged, or local changes in the way); 0 when it is up to date.</param>
/// <param name="Base">What the branch follows (<c>origin/main</c>), named when it stays behind.</param>
public sealed record PreparedWorktree(string Path, string Branch, string? Setup, int Behind = 0, string? Base = null);

/// <summary>What became of the folder's own branch after a push of the queue's work (<see cref="QueueWorktree.CatchUpFolderAsync"/>)
/// or when a session opens in it (<see cref="FolderUpdater"/>).</summary>
public static class FolderSync
{
    /// <summary>It has everything the remote branch has.</summary>
    public const string Updated = "updated";
    /// <summary>Left as it was: it has commits the remote branch lacks.</summary>
    public const string LocalCommits = "local-commits";
    /// <summary>Left as it was: files changed or created there would be overwritten.</summary>
    public const string LocalChanges = "local-changes";
    /// <summary>Left as it was for another reason (the agent's log says which).</summary>
    public const string Failed = "failed";
    /// <summary>Left as it was: a CLI is at work in it. Only when a session opens.</summary>
    public const string Busy = "busy";
    /// <summary>The remote could not be reached, so nobody knows whether it is behind. Only when a session opens.</summary>
    public const string NotFetched = "not-fetched";
}

/// <summary>
/// Where the tasks of the agent's queue run (doc 71): a git worktree of the agent's repository at
/// <c>~/.sidehub/worktrees/&lt;agentId&gt;</c>, on its own branch <c>sidehub/queue-&lt;id&gt;</c> that follows the
/// upstream of the branch checked out in the repository's folder (usually <c>origin/main</c>), so that its push lands
/// there. A folder's branch that follows nothing stands for the branch of the same name on its remote
/// (<see cref="FolderBranchAsync"/>): never the branch the worktree was made from. Kept from one task to the next: dependencies are installed once (<see cref="ConfigFile"/>). The tabs opened by
/// hand stay in the repository's folder, so the queue's work never mixes with the user's, nor in its reviews.
/// <para>Before each task the branch is fetched and fast-forwarded, never rebased nor merged: commits already reviewed
/// keep their hashes (doc 58 links them to their review). A branch that diverged (unpushed work while the remote moved
/// on) stays where it is; "Intégrer et pousser" integrates it. The task is still launched, but told so
/// (<see cref="BehindNote"/>), and SideHub shows the lag on the queue at once.</para>
/// </summary>
public sealed class QueueWorktree
{
    /// <summary>In a pty.start's environment: the terminal runs in the queue's worktree (<see cref="QueuePlace"/>).</summary>
    public const string PlaceVariable = "SIDEHUB_WORKTREE";
    public const string QueuePlace = "queue";
    /// <summary>The setup command and the file its success is written to, for the line typed before the CLI.</summary>
    public const string SetupVariable = "SIDEHUB_WORKTREE_SETUP";
    public const string SetupMarkerVariable = "SIDEHUB_WORKTREE_SETUP_MARKER";
    /// <summary>The repository's folder, for a setup that copies or links files from it (a <c>.env</c>).</summary>
    public const string RepositoryVariable = "SIDEHUB_REPOSITORY_ROOT";
    /// <summary><c>&lt;repository&gt;/.sidehub/worktree.json</c>: <c>{ "setup": "&lt;shell command&gt;" }</c>, local to the
    /// machine like the agent's own config.</summary>
    public const string ConfigFile = "worktree.json";
    /// <summary>The task's prompt, read by <c>sidehub-cli launch --prompt-env</c> (the CLI's <c>LaunchCommand</c>).</summary>
    public const string PromptVariable = "SIDEHUB_PTY_PROMPT";

    // The task waits for its terminal: a slow remote must not hold it (the last fetched state will do).
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(4);

    // The files of the person's folder: long enough never to kill git while it writes them.
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(60);

    private readonly Action<string> _log;
    // One preparation at a time: they all move the same worktree.
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string Path { get; }
    public string Branch { get; }
    private string SetupMarker => Path + ".setup";

    /// <param name="agentKey">The agent's id: each agent of a repository has its own worktree and branch.</param>
    /// <param name="baseDirectory">Folder of the agents' worktrees; <c>~/.sidehub/worktrees</c> by default.</param>
    public QueueWorktree(string agentKey, Action<string> log, string? baseDirectory = null)
    {
        _log = log;
        baseDirectory ??= System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sidehub", "worktrees");
        Path = System.IO.Path.Combine(baseDirectory, agentKey);
        var id = new string(agentKey.Where(char.IsAsciiLetterOrDigit).Take(8).ToArray());
        Branch = $"sidehub/queue-{(id.Length > 0 ? id : "agent")}";
    }

    /// <summary>Whether the worktree was created (its <c>.git</c> file is there).</summary>
    public bool Exists => File.Exists(System.IO.Path.Combine(Path, ".git"));

    /// <summary>
    /// Creates the worktree from <paramref name="repositoryDirectory"/> the first time, then brings it up to date.
    /// Null when it cannot be used (not a git repository, git failing, the folder taken by something else): the task then
    /// runs in the repository's folder, as before.
    /// </summary>
    public async Task<PreparedWorktree?> PrepareAsync(string repositoryDirectory, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (await GitRepository.OpenAsync(repositoryDirectory) is not { } repository)
                return Fail("the agent's folder is not a git repository");
            var top = repository.TopLevel;
            var (folderBranch, upstream) = await FolderBranchAsync(top, ct);

            if (!Exists && await CreateAsync(top, folderBranch, upstream, ct) is { } failure)
                return Fail(failure);
            if (await WorktreeFiles.FillAsync(Path, _log, ct) is { } unfilled)
                return Fail(unfilled);
            if (upstream is { } followed)
                await FollowAsync(followed, ct);

            // Never rewrites: a diverged branch, or local changes in the way, leave it where it is.
            if (upstream is { } remote)
            {
                var fetched = await Git(Path, FetchTimeout, ct, keepSsh: true, "fetch", "--quiet", "--no-tags", remote.Remote, remote.RemoteBranch);
                if (fetched is not { Succeeded: true })
                    _log($"Queue worktree {Path}: fetch of {remote.Remote}/{remote.RemoteBranch} failed ({FirstLine(fetched?.Error) ?? "timed out"}), the last fetched state is used");
            }
            var target = await StartPointAsync(Path, folderBranch, upstream, ct);
            var behind = 0;
            if (target is not null)
            {
                var merged = await Git(Path, LocalTimeout, ct, "merge", "--ff-only", "--quiet", target);
                if (merged is not { Succeeded: true })
                {
                    behind = await BehindAsync(target, ct);
                    _log($"Queue worktree {Path} stays where it is: no fast-forward to {target} ({FirstLine(merged?.Error) ?? "timed out"}), {behind} commit(s) behind");
                }
            }

            await LinkClaudeLocalSettingsAsync(top, Path, _log, ct);
            var baseName = upstream is { } u ? $"{u.Remote}/{u.RemoteBranch}" : folderBranch;
            return new PreparedWorktree(Path, Branch, PendingSetup(top, SetupMarker, _log), behind, behind > 0 ? baseName : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(ex.Message);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Makes the branch follow the upstream of the folder's branch again when something made it follow another one, such
    /// as a <c>git push -u origin sidehub/queue-…</c> typed in a terminal of the worktree: SideHub's push goes to the
    /// branch's upstream, so the queue's work would land on a remote branch of its own instead of the folder's (usually
    /// <c>main</c>). Called before each task and before the unpushed commits are read or pushed. Nothing when there is no
    /// worktree yet or when the folder's branch follows nothing.
    /// </summary>
    public async Task FollowFolderUpstreamAsync(string repositoryDirectory, CancellationToken ct)
    {
        if (!Exists)
            return;
        await _lock.WaitAsync(ct);
        try
        {
            if (await GitRepository.OpenAsync(repositoryDirectory) is not { } repository)
                return;
            if ((await FolderBranchAsync(repository.TopLevel, ct)).Upstream is { } upstream)
                await FollowAsync(upstream, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Once the queue's work is on the remote branch, brings the folder's own branch there too, as a <c>git pull</c>
    /// would, so that the person's <c>main</c> does not stay behind the one just pushed. Fast-forward only: never a merge
    /// commit, a rebase nor a stash, and no file changed or created locally is overwritten, not even an ignored one
    /// (git refuses before it writes anything). No fetch: the push moved the remote-tracking branch, which the worktree
    /// and the folder share.
    /// </summary>
    /// <returns><see cref="FolderSync"/>; null when it does not apply: no worktree (the push left from the folder
    /// itself), a detached HEAD, or a folder whose branch is not the one the queue pushes to.</returns>
    public async Task<string?> CatchUpFolderAsync(string repositoryDirectory, CancellationToken ct)
    {
        if (!Exists)
            return null;
        await _lock.WaitAsync(ct);
        try
        {
            if (await GitRepository.OpenAsync(repositoryDirectory) is not { } repository)
                return null;
            var top = repository.TopLevel;
            if (await FolderBranchAsync(top, ct) is not { Branch: { } branch, Upstream: { } upstream }
                || (await OutgoingCommitsReader.UpstreamAsync(Path, Branch, ct)).Upstream is not { } pushed
                || (pushed.Remote, pushed.RemoteBranch) != (upstream.Remote, upstream.RemoteBranch))
                return null;

            return (await FastForwardFolderAsync(top, branch, upstream, _log, ct)).Result;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Moves the branch checked out in <paramref name="top"/> forward to what this machine last fetched of
    /// <paramref name="upstream"/>, or leaves it exactly as it is (<see cref="FolderSync"/>), with the number of commits
    /// it was behind.
    /// </summary>
    /// <param name="busy">Whether a CLI is at work in the folder, asked only when there is something to bring.</param>
    internal static async Task<(string Result, int Behind)> FastForwardFolderAsync(
        string top, string branch, (string Ref, string Remote, string RemoteBranch) upstream, Action<string> log, CancellationToken ct,
        Func<bool>? busy = null)
    {
        var target = $"{upstream.Remote}/{upstream.RemoteBranch}";
        var counts = await Git(top, LocalTimeout, ct, "rev-list", "--left-right", "--count", $"{upstream.Ref}...HEAD");
        if (counts is not { Succeeded: true }
            || counts.Output.Split('\t', StringSplitOptions.TrimEntries) is not [var behindText, var ahead]
            || !int.TryParse(behindText, out var behind))
            return Stays(FolderSync.Failed, 0, FirstLine(counts?.Error) ?? "git could not compare them");
        if (behind == 0)
            return (FolderSync.Updated, 0);
        if (ahead != "0")
            return Stays(FolderSync.LocalCommits, behind, $"it has {ahead} commit(s) of its own");
        if (busy?.Invoke() == true)
            return Stays(FolderSync.Busy, behind, "a CLI is at work in it");

        // Not cut by the connection: a git killed while it writes would leave the person's folder half updated and
        // locked. In English, to tell local changes from any other refusal.
        var merged = await GitCommand.RunAsync(top, CatchUpTimeout,
            ["merge", "--ff-only", "--no-autostash", "--no-overwrite-ignore", "--quiet", upstream.Ref],
            ct: CancellationToken.None, environment: new Dictionary<string, string> { ["LC_ALL"] = "C" });
        if (merged is { Succeeded: true })
        {
            log($"Folder {top}: {branch} moved forward by {behind} commit(s) to {target}");
            return (FolderSync.Updated, behind);
        }
        return Stays(
            merged?.Error.Contains("would be overwritten", StringComparison.Ordinal) == true ? FolderSync.LocalChanges : FolderSync.Failed,
            behind, FirstLine(merged?.Error) ?? "timed out");

        (string, int) Stays(string result, int commits, string reason)
        {
            log($"Folder {top}: {branch} stays behind {target} ({reason})");
            return (result, commits);
        }
    }

    /// <summary>
    /// The branch checked out in the repository's folder and where its work goes: its upstream, or, when it follows
    /// nothing (a <c>develop</c> made by <c>git checkout -b</c> then pushed without <c>-u</c>), the branch of the same
    /// name on the folder's remote (<c>origin</c>, else its only one), which a push creates if it is not there yet.
    /// Otherwise the queue's branch would keep following the branch it was made from (<c>origin/main</c>) while catching
    /// up with the folder's: the work of <c>develop</c> pushed onto <c>main</c>. Each null when there is none, the
    /// upstream also when git could not read it: the queue's branch then keeps the one it has.
    /// </summary>
    internal static async Task<(string? Branch, (string Ref, string Remote, string RemoteBranch)? Upstream)> FolderBranchAsync(
        string top, CancellationToken ct)
    {
        var branch = await Git(top, LocalTimeout, ct, "symbolic-ref", "--quiet", "--short", "HEAD")
            is { Succeeded: true } symbolic && symbolic.Output.Trim() is { Length: > 0 } name ? name : null;
        if (branch is null)
            return (null, null);
        var (upstream, failed) = await OutgoingCommitsReader.UpstreamAsync(top, branch, ct);
        if (upstream is not null || failed)
            return (branch, upstream);
        return (branch, await FolderRemoteAsync(top, ct) is { } remote ? ($"refs/remotes/{remote}/{branch}", remote, branch) : null);
    }

    /// <summary>The remote a push goes to when the branch follows none: <c>origin</c>, else the only one; null otherwise.</summary>
    private static async Task<string?> FolderRemoteAsync(string top, CancellationToken ct)
    {
        if (await Git(top, LocalTimeout, ct, "remote") is not { Succeeded: true } remotes)
            return null;
        var names = remotes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return names.Contains("origin") ? "origin" : names.Length == 1 ? names[0] : null;
    }

    /// <summary>Where the worktree starts from and catches up with: the remote branch when this machine has it, else the
    /// folder's branch; null when neither.</summary>
    private static async Task<string?> StartPointAsync(
        string directory, string? folderBranch, (string Ref, string Remote, string RemoteBranch)? upstream, CancellationToken ct)
    {
        if (upstream is { } remote
            && await Git(directory, LocalTimeout, ct, "rev-parse", "--verify", "--quiet", $"{remote.Ref}^{{commit}}") is { Succeeded: true })
            return remote.Ref;
        return folderBranch is null ? null : $"refs/heads/{folderBranch}";
    }

    /// <summary>Sets the branch's upstream to <paramref name="upstream"/> unless it is already it. Written in the config
    /// rather than by <c>--set-upstream-to</c>, which refuses a remote branch not fetched yet (or not pushed yet). Only
    /// when the current one was read, and never cut by <paramref name="ct"/> (the connection lost): a <c>git config</c>
    /// killed while it writes leaves a <c>config.lock</c> that blocks every later write to the repository's config.</summary>
    private async Task FollowAsync((string Ref, string Remote, string RemoteBranch) upstream, CancellationToken ct)
    {
        var (current, failed) = await OutgoingCommitsReader.UpstreamAsync(Path, Branch, ct);
        ct.ThrowIfCancellationRequested();
        if (failed)
            return;
        if (current is { } same && same.Remote == upstream.Remote && same.RemoteBranch == upstream.RemoteBranch)
            return;
        var name = $"{upstream.Remote}/{upstream.RemoteBranch}";
        var tracked = await Git(Path, LocalTimeout, CancellationToken.None, "config", $"branch.{Branch}.remote", upstream.Remote) is { Succeeded: true }
            ? await Git(Path, LocalTimeout, CancellationToken.None, "config", $"branch.{Branch}.merge", $"refs/heads/{upstream.RemoteBranch}")
            : null;
        if (tracked is not { Succeeded: true })
            _log($"Queue worktree {Path}: its branch does not follow {name} ({FirstLine(tracked?.Error) ?? "git config failed"})");
        else if (current is { } other)
            _log($"Queue worktree {Path}: its branch followed {other.Remote}/{other.RemoteBranch}, it follows {name} again so that its push lands there");
        else
            _log($"Queue worktree {Path}: its branch follows {name} so that its push lands there");
    }

    /// <summary>Commits of <paramref name="target"/> not in the worktree's HEAD; 0 when git cannot tell.</summary>
    private async Task<int> BehindAsync(string target, CancellationToken ct) =>
        await Git(Path, LocalTimeout, ct, "rev-list", "--count", $"HEAD..{target}") is { Succeeded: true } counted
        && int.TryParse(counted.Output.Trim(), out var count)
            ? count
            : 0;

    /// <summary>
    /// Added to the prompt of a task launched on a branch that stayed behind its base: the CLI must not "fix" it by
    /// rewriting the commits already reviewed (doc 58 links them to their review by hash). Integrating is the person's
    /// call, from "Intégrer et pousser".
    /// </summary>
    public static string BehindNote(int behind, string? baseName)
    {
        var commits = behind == 1 ? "1 commit" : $"{behind} commits";
        var of = baseName is null ? "its base" : $"`{baseName}`";
        return $"Note: this queue's branch is {commits} behind {of} (it could not be fast-forwarded). Work on it as it is:"
            + " do not rebase, merge or pull, the commits already on it were reviewed and must keep their hashes."
            + " The integration is done before the push, from SideHub.";
    }

    /// <summary>
    /// The commits of a sandbox's clone, added to the queue's branch: fast-forwarded, or merged when the branch moved on
    /// meanwhile, never rewritten. They are first kept under a ref of this repository, removed once they are in the branch.
    /// Null when there is nothing left to add, else why git could not.
    /// </summary>
    /// <param name="uploadPack">Serves the clone: nothing of its configuration may run on this machine.</param>
    public async Task<string?> BringBackAsync(string uploadPack, string source, string sandbox, CancellationToken ct)
    {
        if (!Exists)
            return "the queue's worktree is missing";
        await _lock.WaitAsync(ct);
        try
        {
            var kept = $"refs/sidehub/sandbox/{sandbox}";
            var fetched = await Git(Path, TimeSpan.FromSeconds(60), ct, "-c", "fetch.fsckObjects=true", "fetch", "--quiet", "--no-tags",
                "--no-recurse-submodules", "--no-write-fetch-head", "--upload-pack", uploadPack, source, $"+HEAD:{kept}");
            if (fetched is not { Succeeded: true })
                return FirstLine(fetched?.Error) ?? "reading them took too long";
            if (await Git(Path, LocalTimeout, ct, "merge-base", "--is-ancestor", kept, "HEAD") is not { Succeeded: true }
                && await Git(Path, LocalTimeout * 5, ct, "merge", "--quiet", "--no-edit", "--ff", "-m", "Merge the work of a sandbox", kept)
                    is not { Succeeded: true } merged)
            {
                await Git(Path, LocalTimeout, CancellationToken.None, "merge", "--abort");
                _log($"Queue worktree {Path}: the commits of sandbox {sandbox} do not merge, they are kept in {kept}");
                return $"git could not merge {kept} in {Branch}";
            }
            await Git(Path, LocalTimeout, ct, "update-ref", "-d", kept);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The worktree on its branch, made from the upstream of the folder's branch (else the folder's branch),
    /// its files not written yet (<see cref="WorktreeFiles"/>); null when done, else why not.</summary>
    private async Task<string?> CreateAsync(
        string top, string? folderBranch, (string Ref, string Remote, string RemoteBranch)? upstream, CancellationToken ct)
    {
        if (Directory.Exists(Path) && Directory.EnumerateFileSystemEntries(Path).Any())
            return $"{Path} exists and is not a worktree";
        if (System.IO.Path.GetDirectoryName(Path) is { } parent)
            PrivateFiles.CreateDirectory(parent);

        var hasBranch = await Git(top, LocalTimeout, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{Branch}")
            is { Succeeded: true };
        // --force reuses the registration of a worktree deleted by hand. Never "worktree prune": it would also drop the
        // developer's own worktrees that are only missing for now. But never for a branch checked out elsewhere.
        if (hasBranch && await CheckedOutElsewhereAsync(top, Branch, Path, ct) is { } elsewhere)
            return $"its branch {Branch} is checked out in {elsewhere}";
        var add = hasBranch
            ? await Git(top, LocalTimeout * 3, ct, "worktree", "add", "--quiet", "--force", "--no-checkout", Path, Branch)
            : await Git(top, LocalTimeout * 3, ct, "worktree", "add", "--quiet", "--force", "--no-checkout", "-b", Branch, Path,
                await StartPointAsync(top, folderBranch, upstream, ct) ?? "HEAD");
        if (add is not { Succeeded: true })
            return $"git worktree add failed ({FirstLine(add?.Error) ?? "timed out"})";
        _log($"Queue worktree created at {Path} on {Branch}{(upstream is { } u ? $", following {u.Remote}/{u.RemoteBranch}" : "")}");
        return null;
    }

    /// <summary>
    /// claude keeps the project's own permissions in <c>.claude/settings.local.json</c>, never versioned: a worktree of
    /// the agent (the queue's, a task's) links to the folder's, so its claude asks no more than in the folder (and an
    /// "always allow" given in either counts for both). Only when git ignores it there, so that it never shows in a review.
    /// </summary>
    internal static async Task LinkClaudeLocalSettingsAsync(string top, string worktree, Action<string> log, CancellationToken ct)
    {
        const string relative = ".claude/settings.local.json";
        var source = System.IO.Path.Combine(top, ".claude", "settings.local.json");
        var target = System.IO.Path.Combine(worktree, ".claude", "settings.local.json");
        if (!File.Exists(source) || File.Exists(target) || new FileInfo(target).LinkTarget is not null)
            return;
        if (await Git(worktree, LocalTimeout, ct, "check-ignore", "--quiet", relative) is not { ExitCode: 0 })
            return;
        try
        {
            Directory.CreateDirectory(System.IO.Path.Combine(worktree, ".claude"));
            File.CreateSymbolicLink(target, source);
            log($"Worktree {worktree}: {relative} links to the folder's");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Worktree {worktree}: {relative} not linked ({ex.Message}), claude may ask more there");
        }
    }

    /// <summary>The worktree, other than <paramref name="ownPath"/>, where <paramref name="branch"/> is checked out
    /// (a folder of the repository: the user's own included); null when none.</summary>
    internal static async Task<string?> CheckedOutElsewhereAsync(string top, string branch, string ownPath, CancellationToken ct)
    {
        if (await Git(top, LocalTimeout, ct, "worktree", "list", "--porcelain") is not { Succeeded: true } list)
            return null;
        string? worktree = null;
        foreach (var line in list.Output.Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
                worktree = line["worktree ".Length..];
            else if (line == $"branch refs/heads/{branch}" && worktree is not null && !SamePath(worktree, ownPath))
                return worktree;
        }
        return null;
    }

    /// <summary>git lists worktrees with forward slashes, also on Windows; paths compared as the OS does.</summary>
    internal static bool SamePath(string a, string b) =>
        string.Equals(System.IO.Path.GetFullPath(a).TrimEnd('/', '\\'), System.IO.Path.GetFullPath(b).TrimEnd('/', '\\'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The setup of <see cref="ConfigFile"/>, unless it already succeeded in the worktree (its
    /// <paramref name="setupMarker"/>) as it is written.</summary>
    internal static string? PendingSetup(string top, string setupMarker, Action<string> log)
    {
        var config = System.IO.Path.Combine(top, ".sidehub", ConfigFile);
        if (!File.Exists(config))
            return null;
        string? setup;
        try
        {
            setup = JsonDocument.Parse(File.ReadAllText(config)).RootElement is { ValueKind: JsonValueKind.Object } root
                    && root.TryGetProperty("setup", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim()
                : null;
        }
        catch (JsonException ex)
        {
            log($"Worktree setup ignored: {config} is not valid JSON ({ex.Message})");
            return null;
        }
        if (string.IsNullOrEmpty(setup))
            return null;
        return File.Exists(setupMarker) && File.ReadAllText(setupMarker) == setup ? null : setup;
    }

    /// <summary>
    /// The line typed in the task's terminal before the CLI, for a POSIX shell (null for another: the setup is then left
    /// to the user). The command comes from the environment (<see cref="SetupVariable"/>), so it is never quoted here;
    /// its success is written to <see cref="SetupMarkerVariable"/>, and a failure is said without stopping the task.
    /// </summary>
    public static string? SetupLine(string shell) =>
        shell is "bash" or "zsh" or "sh" or "dash" or "ksh"
            ? $"sh -c \"${SetupVariable}\" && printf '%s' \"${SetupVariable}\" > \"${SetupMarkerVariable}\""
              + " || echo 'SideHub: the setup of the worktree failed (see .sidehub/worktree.json), the work goes on.'\r"
            : null;

    /// <summary>The environment of a task's terminal in the worktree.</summary>
    public IReadOnlyDictionary<string, string> TerminalEnvironment(string repositoryDirectory, string? setup) =>
        TerminalEnvironment(repositoryDirectory, setup, SetupMarker);

    /// <summary>The environment of a terminal in a worktree of the agent whose setup marker is <paramref name="setupMarker"/>.</summary>
    internal static IReadOnlyDictionary<string, string> TerminalEnvironment(string repositoryDirectory, string? setup, string setupMarker)
    {
        var environment = new Dictionary<string, string> { [RepositoryVariable] = repositoryDirectory };
        if (setup is not null)
        {
            environment[SetupVariable] = setup;
            environment[SetupMarkerVariable] = setupMarker;
        }
        return environment;
    }

    private PreparedWorktree? Fail(string reason)
    {
        _log($"Queue worktree not used, the task runs in the agent's folder: {reason}");
        return null;
    }

    internal static Task<GitCommand.Result?> Git(string directory, TimeSpan timeout, CancellationToken ct, params string[] args) =>
        GitCommand.RunAsync(directory, timeout, args, ct: ct);

    internal static Task<GitCommand.Result?> Git(string directory, TimeSpan timeout, CancellationToken ct, bool keepSsh, params string[] args) =>
        GitCommand.RunAsync(directory, timeout, args, keepSshEnvironment: keepSsh, ct: ct);

    internal static string? FirstLine(string? error) =>
        error?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace SideHub.Agent;

/// <summary>The checkout of a question or peer review run, ready: its real path and the commit it is at.</summary>
/// <param name="CommitCount">Commits reachable from <paramref name="CommitSha"/>, null when not read: it lets the backend
/// tell how many commits the default branch gained since (the repository card's refresh, side_hub doc 51).</param>
public sealed record PreparedCheckout(string Path, string CommitSha, DateTimeOffset CommitDate, long? CommitCount = null);

/// <summary>What preparing the checkout of a question or peer review run gave: the checkout, or why there is none, in
/// one line for the person who launched the run (sent with <c>pty.start-refused</c>, the backend would otherwise wait
/// for a start that never comes).</summary>
public sealed record CheckoutPreparation(PreparedCheckout? Checkout, string? Failure)
{
    public static CheckoutPreparation Ready(PreparedCheckout checkout) => new(checkout, null);
    public static CheckoutPreparation Failed(string failure) => new(null, failure);

    /// <summary>
    /// <paramref name="text"/> as the person may read it: one line of 300 characters at most, the agent's folder of
    /// checkouts (<paramref name="agentDirectory"/>) written <c>~/.sidehub/qa/…</c> and the home folder <c>~</c>, whether
    /// the path is written with the system's separators or with '/' (git on Windows).
    /// </summary>
    public static string ForPerson(string text, string agentDirectory)
    {
        var line = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        line = Shorten(line, agentDirectory, "~/.sidehub/qa/…");
        line = Shorten(line, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~");
        return line.Length <= 300 ? line : line[..299] + "…";
    }

    private static string Shorten(string text, string path, string shortened)
    {
        path = System.IO.Path.TrimEndingDirectorySeparator(path);
        if (path.Length == 0)
            return text;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        text = text.Replace(path, shortened, comparison);
        return text.Replace(path.Replace('\\', '/'), shortened, comparison);
    }
}

/// <summary>
/// Where question runs (a read-only CLI answering a question about the repository) read the code: a detached git
/// worktree of the agent's repository at <c>~/.sidehub/qa/&lt;agentId&gt;/checkout</c>, moved to the tip of
/// <c>origin/&lt;branch&gt;</c> before each run. The answer must describe what was pushed, not the developer's
/// uncommitted work, and the run must not touch that work: in the developer's repository only
/// <c>refs/remotes/origin/*</c> (fetch) and the worktree's own metadata (<c>.git/worktrees/</c>) change.
/// </summary>
public sealed partial class QuestionCheckout
{
    public const string RunKindKey = "SIDEHUB_RUN_KIND";
    public const string QuestionKind = "question";
    public const string BaseBranchKey = "SIDEHUB_BASE_BRANCH";
    public const string CommitKey = "SIDEHUB_QUESTION_COMMIT";

    /// <summary>
    /// The time the whole preparation may take, waiting for another one included. The backend waits 60 s for
    /// pty.started, and the PTY still has to start after: past this, the run is refused with the step that was going on,
    /// rather than left for the backend to give up on with no reason.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    // A slow remote must not use the budget: the last fetched state will do.
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(8);

    private readonly string _agentKey;
    private readonly string _agentDirectory;
    private readonly Action<string> _log;
    private readonly TimeSpan _budget;
    // One preparation at a time per agent: they all move the same checkout.
    private readonly SemaphoreSlim _lock = new(1, 1);
    // PTYs of question runs still reading the checkout: it must not move under them. Guarded by itself.
    private readonly HashSet<string> _active = new(StringComparer.Ordinal);

    public string CheckoutPath { get; }

    /// <param name="agentKey">The agent's id: each agent of a repository has its own checkout.</param>
    /// <param name="baseDirectory">Folder of the agents' checkouts; <c>~/.sidehub/qa</c> by default.</param>
    /// <param name="budget"><see cref="Budget"/> by default.</param>
    public QuestionCheckout(string agentKey, Action<string> log, string? baseDirectory = null, TimeSpan? budget = null)
    {
        _agentKey = agentKey;
        _log = log;
        _budget = budget ?? Budget;
        baseDirectory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sidehub", "qa");
        _agentDirectory = Path.Combine(baseDirectory, agentKey);
        CheckoutPath = Path.Combine(_agentDirectory, "checkout");
    }

    /// <summary>
    /// Brings the checkout to the tip of <c>origin/<paramref name="branch"/></c> (fetched first, the last known
    /// tip when the fetch fails) with no file outside of it, and marks it in use by <paramref name="ptySessionId"/>
    /// until <see cref="Release"/>. While another question run is still in it, it stays where it is. When it cannot be
    /// prepared within <see cref="Budget"/>, the failure says the step and git's first line of error (logged too).
    /// </summary>
    /// <param name="repositoryDirectory">The agent's working directory, in the developer's repository.</param>
    public async Task<CheckoutPreparation> PrepareAsync(
        string repositoryDirectory, string branch, string ptySessionId, CancellationToken ct)
    {
        // The branch comes from the backend and ends up in git arguments.
        if (!IsValidBranch(branch))
            return Fail("the repository's default branch has an invalid name");
        if (!IsSafeSegment(_agentKey))
            return Fail("the agent's id cannot name a folder");

        // Each git command may use what is left of the budget: a canceled one is killed and reported as such.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_budget);
        string NotDone(string step, GitCommand.Result? result) =>
            result is not null ? $"{step} failed: {FirstLine(result.Error) ?? $"git exited with code {result.ExitCode}"}"
            : ct.IsCancellationRequested ? $"{step} canceled: the agent is stopping"
            : budget.IsCancellationRequested ? $"{step} did not finish within the {_budget.TotalSeconds:0} s given to prepare the checkout"
            : $"{step} failed: git could not be started";
        Task<GitCommand.Result?> Git(string directory, params string[] args) =>
            GitCommand.RunAsync(directory, _budget, args, ct: budget.Token);

        try
        {
            if (!await _lock.WaitAsync(_budget, ct))
                return Fail($"another question run was still preparing the checkout after {_budget.TotalSeconds:0} s");
        }
        catch (OperationCanceledException) { return Fail("canceled: the agent is stopping"); }
        try
        {
            var common = await Git(repositoryDirectory, "rev-parse", "--path-format=absolute", "--git-common-dir");
            if (common is not { Succeeded: true })
                return Fail(NotDone("reading the git repository of the agent's folder", common));
            var commonDirectory = common.Output.Trim();

            bool inUse;
            lock (_active)
                inUse = _active.Any(id => id != ptySessionId);
            if (inUse)
            {
                _log($"Question checkout in use by another run: {ptySessionId} reads it as it is");
            }
            else
            {
                var existing = await IsWorktreeOfAsync(commonDirectory, budget.Token);
                // Not known to be a worktree because the time ran out: it is not deleted to be created again.
                if (budget.IsCancellationRequested)
                    return Fail(NotDone($"checking the worktree {CheckoutPath}", null));
                if (!existing)
                {
                    // Agent-owned and private, with no link on the way, so the checkout cannot be redirected.
                    PrivateFiles.CreateDirectory(_agentDirectory);
                    if (Directory.Exists(CheckoutPath))
                        Directory.Delete(CheckoutPath, recursive: true);
                    else if (File.Exists(CheckoutPath))
                        File.Delete(CheckoutPath);

                    // --force reuses the registration of a checkout deleted by hand. Not "worktree prune": it would also
                    // drop the developer's own worktrees that are only missing for now (an unmounted drive).
                    // --no-checkout: the files come with the checkout of origin/<branch> that follows, no need to write
                    // those of the developer's HEAD first.
                    var add = await Git(repositoryDirectory, "worktree", "add", "--force", "--detach", "--no-checkout", CheckoutPath);
                    if (add is not { Succeeded: true })
                        return Fail(NotDone($"git worktree add {CheckoutPath}", add));
                    _log($"Question checkout created at {CheckoutPath}");
                }

                // Updates origin/<branch> only. A failure (offline, slow remote) is logged and the last fetched tip is
                // used; said again if there is none.
                var fetchError = await OriginBranch.FetchAsync(CheckoutPath, branch, FetchTimeout, budget.Token);
                if (fetchError is not null)
                    _log($"git fetch origin {branch} failed ({fetchError}); using the last fetched origin/{branch}");
                var checkout = await Git(CheckoutPath,
                    "-c", "advice.detachedHead=false", "checkout", "--quiet", "--detach", "--force", $"refs/remotes/origin/{branch}");
                if (checkout is not { Succeeded: true })
                    return Fail(NotDone($"git checkout origin/{branch}", checkout)
                                + (fetchError is null ? "" : $" (git fetch origin {branch} failed before: {fetchError})"));
                // -ff: nested repositories (an untracked clone) go too.
                var clean = await Git(CheckoutPath, "clean", "-ffdxq");
                if (clean is not { Succeeded: true })
                    return Fail(NotDone("git clean of the checkout", clean));
            }

            var head = await Git(CheckoutPath, "log", "-1", "--format=%H%n%cI");
            if (head is not { Succeeded: true })
                return Fail(NotDone("reading the checkout's commit", head));
            if (head.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is not [var sha, var date]
                || !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var commitDate))
                return Fail("reading the checkout's commit failed: git gave no commit");

            // The real path: the CLI records it as its cwd, and the run's transcript is matched against it. The count is
            // optional: null when the budget ran out.
            var prepared = new PreparedCheckout(PathConfinement.RealPath(CheckoutPath), sha, commitDate,
                await OriginBranch.CountAsync(CheckoutPath, sha, budget.Token));
            lock (_active)
                _active.Add(ptySessionId);
            return CheckoutPreparation.Ready(prepared);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"preparing {CheckoutPath} failed: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The question run of <paramref name="ptySessionId"/> is over: the checkout may move again.</summary>
    public void Release(string ptySessionId)
    {
        lock (_active)
            _active.Remove(ptySessionId);
    }

    /// <summary>
    /// A branch name as git accepts it (<c>git check-ref-format --branch</c>), restricted further to plain ASCII
    /// names: no leading '-' (an option), no "..", no empty, '.'-led or ".lock" component, no trailing '.' or '/'.
    /// </summary>
    public static bool IsValidBranch(string? branch) =>
        !string.IsNullOrEmpty(branch)
        && branch.Length <= 255
        && BranchCharacters().IsMatch(branch)
        && !branch.StartsWith('-')
        && !branch.EndsWith('.')
        && !branch.Contains("..", StringComparison.Ordinal)
        && branch.Split('/').All(c => c.Length > 0 && !c.StartsWith('.') && !c.EndsWith(".lock", StringComparison.Ordinal));

    [GeneratedRegex(@"\A[A-Za-z0-9._/-]+\z")]
    private static partial Regex BranchCharacters();

    private static bool IsSafeSegment(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !name.Contains('/') && !name.Contains('\\');

    /// <summary>Whether the checkout folder is a worktree of the developer's repository (it may have been deleted,
    /// or be left from a repository the agent no longer runs in).</summary>
    private async Task<bool> IsWorktreeOfAsync(string commonDirectory, CancellationToken ct)
    {
        // Without its .git file, git would look for a repository in the folders above the checkout.
        if (!File.Exists(Path.Combine(CheckoutPath, ".git")))
            return false;
        return await GitCommand.RunAsync(CheckoutPath, _budget, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct: ct)
            is { Succeeded: true } result
            && SamePath(result.Output.Trim(), commonDirectory);
    }

    // Links resolved: the project may be reached through a symbolic link, git does not always say it the same way.
    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(PathConfinement.RealPath(a)), Path.TrimEndingDirectorySeparator(PathConfinement.RealPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? FirstLine(string? error) => OriginBranch.FirstLine(error);

    private CheckoutPreparation Fail(string reason)
    {
        _log($"Question checkout not prepared: {reason}");
        return CheckoutPreparation.Failed(CheckoutPreparation.ForPerson(reason, _agentDirectory));
    }
}

using System.Diagnostics;

namespace SideHub.Agent.Tests;

/// <summary>
/// A step by hand runs on the agent of the person who holds its role: the ticket's branch goes from one machine to the
/// next through origin. The person who finishes hands it over (commit, push), the next one's agent fetches it before
/// its run. Two clones of a bare remote stand for the two machines.
/// </summary>
public sealed class TaskHandoffTests : IDisposable
{
    private static bool GitAvailable => !OperatingSystem.IsWindows() && ExecutableResolver.Resolve("git") is not null;
    private const string TaskId = "65252733-e16a-4210-b56a-b0bd77749cb5";
    private const string Branch = "feature/lut-7-change-readme";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sidehub-task-handoff-");
    private readonly List<string> _log = [];

    public void Dispose() => _root.Delete(recursive: true);

    private string Remote => Path.Combine(_root.FullName, "remote.git");
    /// <summary>The folder of Alice's agent, on her machine.</summary>
    private string Alice => Path.Combine(_root.FullName, "alice");
    /// <summary>The folder of Bob's agent, on his machine.</summary>
    private string Bob => Path.Combine(_root.FullName, "bob");

    private TaskWorktrees AliceWorktrees() => new("a11ce000-6054-4cf5-9d05-e9569345bb17", _log.Add, Path.Combine(_root.FullName, "alice-worktrees"));
    private TaskWorktrees BobWorktrees() => new("b0b00000-6054-4cf5-9d05-e9569345bb17", _log.Add, Path.Combine(_root.FullName, "bob-worktrees"));

    /// <summary>A bare remote whose default branch is main, cloned on both machines, each with its own git identity.</summary>
    private void TwoMachines()
    {
        Git(_root.FullName, "init", "-q", "--bare", "-b", "main", Remote);
        Git(_root.FullName, "clone", "-q", Remote, Alice);
        Git(Alice, "checkout", "-q", "-b", "main");
        Commit(Alice, "readme.txt", "initial");
        Git(Alice, "push", "-q", "-u", "origin", "main");
        Git(Alice, "remote", "set-head", "origin", "-a");
        Git(_root.FullName, "clone", "-q", Remote, Bob);
        Identity(Alice, "Alice");
        Identity(Bob, "Bob");
    }

    /// <summary>The identity the machine's git commits with: the hand-over never imposes one.</summary>
    private static void Identity(string repository, string name)
    {
        Git(repository, "config", "user.name", name);
        Git(repository, "config", "user.email", $"{name.ToLowerInvariant()}@example.com");
    }

    /// <summary>Alice's agent works on the ticket: its worktree, the branch made by the CLI, a commit, handed over.</summary>
    private async Task<string> AliceImplementsAndHandsOver()
    {
        var worktrees = AliceWorktrees();
        var path = (await worktrees.PrepareAsync(Alice, TaskId, CancellationToken.None)).Worktree!.Path;
        Git(path, "checkout", "-q", "-b", Branch);
        File.WriteAllText(Path.Combine(path, "change.txt"), "alice's work");
        var handed = await worktrees.HandOverAsync(TaskId, null, "Change the readme", CancellationToken.None);
        Assert.Equal(TaskHandoffOutcomes.Pushed, handed.Outcome);
        await worktrees.ReleaseAsync(path, othersWorking: false, CancellationToken.None);
        return path;
    }

    [Fact]
    public async Task The_next_persons_agent_takes_the_tickets_branch_from_origin_and_follows_it()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        await AliceImplementsAndHandsOver();
        var worktrees = BobWorktrees();

        var prepared = await worktrees.PrepareAsync(Bob, TaskId, CancellationToken.None, Branch);

        Assert.Null(prepared.Refusal);
        var path = prepared.Worktree!.Path;
        Assert.Equal(Branch, prepared.Worktree.Branch);
        Assert.Equal(Branch, Git(path, "symbolic-ref", "--short", "HEAD"));
        Assert.Equal("alice's work", File.ReadAllText(Path.Combine(path, "change.txt")));
        Assert.Equal($"origin/{Branch}", Git(path, "rev-parse", "--abbrev-ref", "@{upstream}"));
        Assert.Contains(_log, line => line.Contains($"fetched origin/{Branch}"));
    }

    [Fact]
    public async Task A_branch_this_machine_has_behind_origin_is_fast_forwarded()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var alicePath = await AliceImplementsAndHandsOver();
        var bob = BobWorktrees();
        var bobPath = (await bob.PrepareAsync(Bob, TaskId, CancellationToken.None, Branch)).Worktree!.Path;
        await bob.ReleaseAsync(bobPath, othersWorking: false, CancellationToken.None);

        // Alice takes the ticket back and hands over one more commit
        var alice = AliceWorktrees();
        await alice.PrepareAsync(Alice, TaskId, CancellationToken.None, Branch);
        File.WriteAllText(Path.Combine(alicePath, "second.txt"), "more of alice's work");
        Assert.Equal(TaskHandoffOutcomes.Pushed, (await alice.HandOverAsync(TaskId, null, "More", CancellationToken.None)).Outcome);

        var again = await bob.PrepareAsync(Bob, TaskId, CancellationToken.None, Branch);

        Assert.Null(again.Refusal);
        Assert.Equal(Git(Alice, "rev-parse", $"refs/heads/{Branch}"), Git(bobPath, "rev-parse", "HEAD"));
        Assert.True(File.Exists(Path.Combine(bobPath, "second.txt")));
        Assert.Contains(_log, line => line.Contains($"{Branch} fast-forwarded to origin/{Branch}"));
    }

    [Fact]
    public async Task A_branch_that_diverged_from_origin_refuses_the_run_and_says_what_to_do_without_rewriting_it()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var alicePath = await AliceImplementsAndHandsOver();
        var bob = BobWorktrees();
        var bobPath = (await bob.PrepareAsync(Bob, TaskId, CancellationToken.None, Branch)).Worktree!.Path;
        Commit(bobPath, "bob.txt", "bob's commit, never pushed");
        await bob.ReleaseAsync(bobPath, othersWorking: false, CancellationToken.None);
        var bobTip = Git(Bob, "rev-parse", $"refs/heads/{Branch}");

        var alice = AliceWorktrees();
        await alice.PrepareAsync(Alice, TaskId, CancellationToken.None, Branch);
        File.WriteAllText(Path.Combine(alicePath, "alice2.txt"), "alice goes on");
        Assert.Equal(TaskHandoffOutcomes.Pushed, (await alice.HandOverAsync(TaskId, null, "Alice goes on", CancellationToken.None)).Outcome);

        var refused = await bob.PrepareAsync(Bob, TaskId, CancellationToken.None, Branch);

        Assert.Null(refused.Worktree);
        Assert.NotNull(refused.Refusal);
        Assert.Contains("diverged", refused.Refusal);
        Assert.Contains(Branch, refused.Refusal);
        Assert.Contains("git pull", refused.Refusal);
        Assert.Equal(bobTip, Git(Bob, "rev-parse", $"refs/heads/{Branch}"));
    }

    [Fact]
    public async Task A_branch_origin_does_not_have_starts_the_run_as_before()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var worktrees = BobWorktrees();

        var prepared = await worktrees.PrepareAsync(Bob, TaskId, CancellationToken.None, "feature/not-pushed-yet");

        Assert.Null(prepared.Refusal);
        Assert.Equal("", prepared.Worktree!.Branch);
        Assert.Equal(Git(Bob, "rev-parse", "origin/main"), Git(prepared.Worktree.Path, "rev-parse", "HEAD"));
        Assert.Throws<InvalidOperationException>(() => Git(prepared.Worktree.Path, "symbolic-ref", "-q", "HEAD"));
    }

    [Fact]
    public async Task Handing_over_commits_the_changed_files_with_the_machines_identity_and_pushes_the_branch()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var worktrees = AliceWorktrees();
        var path = (await worktrees.PrepareAsync(Alice, TaskId, CancellationToken.None)).Worktree!.Path;
        Git(path, "checkout", "-q", "-b", Branch);
        File.WriteAllText(Path.Combine(path, "readme.txt"), "changed");
        File.WriteAllText(Path.Combine(path, "new.txt"), "new");

        var status = await worktrees.StatusAsync(TaskId, CancellationToken.None);

        Assert.Null(status.Error);
        Assert.Equal(Branch, status.Branch);
        Assert.Null(status.Upstream);
        Assert.Equal(0, status.Ahead);
        Assert.Equal([new("new.txt", "untracked"), new("readme.txt", "modified")], status.Changes.OrderBy(c => c.Path));

        var handed = await worktrees.HandOverAsync(TaskId, null, "Change the readme", CancellationToken.None);

        Assert.Equal(TaskHandoffOutcomes.Pushed, handed.Outcome);
        Assert.Equal(Branch, handed.Branch);
        Assert.Equal(Git(path, "rev-parse", "HEAD"), handed.Head);
        Assert.Equal(handed.Head, Git(Remote, "rev-parse", $"refs/heads/{Branch}"));
        Assert.Equal("Change the readme", Git(path, "log", "-1", "--format=%s"));
        Assert.Equal("Alice <alice@example.com>", Git(path, "log", "-1", "--format=%an <%ae>"));
        Assert.Equal("", Git(path, "status", "--porcelain"));
        Assert.Equal($"origin/{Branch}", Git(path, "rev-parse", "--abbrev-ref", "@{upstream}"));
        Assert.Contains(_log, line => line.Contains($"handed over: pushed {Branch}"));
        Assert.DoesNotContain(_log, line => line.Contains("changed\n") || line.Contains("new.txt"));

        var after = await worktrees.StatusAsync(TaskId, CancellationToken.None);
        Assert.Empty(after.Changes);
        Assert.Equal(0, after.Ahead);
        Assert.Equal($"origin/{Branch}", after.Upstream);
    }

    [Fact]
    public async Task A_folder_git_does_not_follow_yet_is_listed_file_by_file_and_the_hand_over_commits_those_files()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var worktrees = AliceWorktrees();
        var path = (await worktrees.PrepareAsync(Alice, TaskId, CancellationToken.None)).Worktree!.Path;
        Git(path, "checkout", "-q", "-b", Branch);
        File.WriteAllText(Path.Combine(path, "readme.txt"), "changed");
        var change = Path.Combine(path, "openspec", "changes", "pay-1234-plafonner-frais");
        Directory.CreateDirectory(Path.Combine(change, "specs", "fees"));
        File.WriteAllText(Path.Combine(change, "proposal.md"), "# Proposal");
        File.WriteAllText(Path.Combine(change, "tasks.md"), "- [ ] cap the fees");
        File.WriteAllText(Path.Combine(change, "specs", "fees", "spec.md"), "# Fees");

        var status = await worktrees.StatusAsync(TaskId, CancellationToken.None);

        Assert.Null(status.Error);
        Assert.False(status.ChangesTruncated);
        TaskWorktreeChange[] expected =
        [
            new("openspec/changes/pay-1234-plafonner-frais/proposal.md", "untracked"),
            new("openspec/changes/pay-1234-plafonner-frais/specs/fees/spec.md", "untracked"),
            new("openspec/changes/pay-1234-plafonner-frais/tasks.md", "untracked"),
            new("readme.txt", "modified"),
        ];
        Assert.Equal(expected, status.Changes.OrderBy(c => c.Path, StringComparer.Ordinal));

        var handed = await worktrees.HandOverAsync(TaskId, null, "Cap the fees", CancellationToken.None);

        // The commit holds what the window listed, nothing more, nothing less.
        Assert.Equal(TaskHandoffOutcomes.Pushed, handed.Outcome);
        var committed = Git(path, "show", "--name-only", "--format=", "HEAD").Split('\n').Order(StringComparer.Ordinal);
        Assert.Equal(expected.Select(c => c.Path), committed);
        Assert.Contains(_log, line => line.Contains("4 changed file(s) committed"));
        Assert.Empty((await worktrees.StatusAsync(TaskId, CancellationToken.None)).Changes);
    }

    [Fact]
    public async Task Past_the_most_changes_listed_the_list_is_cut_and_says_so_and_the_hand_over_still_commits_them_all()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var worktrees = AliceWorktrees();
        var path = (await worktrees.PrepareAsync(Alice, TaskId, CancellationToken.None)).Worktree!.Path;
        Git(path, "checkout", "-q", "-b", Branch);
        var generated = Path.Combine(path, "generated");
        Directory.CreateDirectory(generated);
        const int files = TaskWorktrees.MaxChanges + 5;
        for (var i = 0; i < files; i++)
            File.WriteAllText(Path.Combine(generated, $"file-{i:D3}.txt"), $"{i}");

        var status = await worktrees.StatusAsync(TaskId, CancellationToken.None);

        Assert.Null(status.Error);
        Assert.True(status.ChangesTruncated);
        Assert.Equal(TaskWorktrees.MaxChanges, status.Changes.Count);
        Assert.All(status.Changes, c => Assert.Equal(TaskWorktreeChangeKinds.Untracked, c.Status));
        Assert.All(status.Changes, c => Assert.StartsWith("generated/file-", c.Path));

        var handed = await worktrees.HandOverAsync(TaskId, null, "Generated files", CancellationToken.None);

        Assert.Equal(TaskHandoffOutcomes.Pushed, handed.Outcome);
        Assert.Equal(files, Git(path, "show", "--name-only", "--format=", "HEAD").Split('\n').Length);
    }

    [Fact]
    public async Task Handing_over_again_with_nothing_new_pushes_nothing()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        await AliceImplementsAndHandsOver();
        var worktrees = AliceWorktrees();

        // Between two runs the worktree is detached on the branch's tip: the branch is still the ticket's.
        var handed = await worktrees.HandOverAsync(TaskId, null, null, CancellationToken.None);

        Assert.Equal(TaskHandoffOutcomes.Nothing, handed.Outcome);
        Assert.Equal(Branch, handed.Branch);
        Assert.Equal(Git(Remote, "rev-parse", $"refs/heads/{Branch}"), handed.Head);
    }

    [Fact]
    public async Task Handing_over_commits_already_made_pushes_them_without_a_new_commit()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var worktrees = AliceWorktrees();
        var path = (await worktrees.PrepareAsync(Alice, TaskId, CancellationToken.None)).Worktree!.Path;
        Git(path, "checkout", "-q", "-b", Branch);
        Commit(path, "made-by-the-cli.txt", "Commit made by the CLI");

        Assert.Equal(1, (await worktrees.StatusAsync(TaskId, CancellationToken.None)).Ahead);
        var handed = await worktrees.HandOverAsync(TaskId, null, "unused", CancellationToken.None);

        Assert.Equal(TaskHandoffOutcomes.Pushed, handed.Outcome);
        Assert.Equal("Commit made by the CLI", Git(Remote, "log", "-1", "--format=%s", $"refs/heads/{Branch}"));
    }

    [Fact]
    public async Task A_push_origin_refuses_because_it_moved_on_is_rejected_never_forced()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var alicePath = await AliceImplementsAndHandsOver();
        var bob = BobWorktrees();
        var bobPath = (await bob.PrepareAsync(Bob, TaskId, CancellationToken.None, Branch)).Worktree!.Path;
        File.WriteAllText(Path.Combine(bobPath, "bob.txt"), "bob's work");

        // Meanwhile Alice pushes again
        var alice = AliceWorktrees();
        await alice.PrepareAsync(Alice, TaskId, CancellationToken.None, Branch);
        File.WriteAllText(Path.Combine(alicePath, "alice2.txt"), "alice goes on");
        await alice.HandOverAsync(TaskId, null, "Alice goes on", CancellationToken.None);
        var originTip = Git(Remote, "rev-parse", $"refs/heads/{Branch}");

        var handed = await bob.HandOverAsync(TaskId, null, "Bob's part", CancellationToken.None);

        Assert.Equal(TaskHandoffOutcomes.Rejected, handed.Outcome);
        Assert.Equal(Branch, handed.Branch);
        Assert.NotNull(handed.Detail);
        Assert.Equal(originTip, Git(Remote, "rev-parse", $"refs/heads/{Branch}"));
        Assert.Equal("Bob's part", Git(bobPath, "log", "-1", "--format=%s"));
    }

    [Fact]
    public async Task A_detached_worktree_without_a_name_is_not_handed_over_and_with_one_its_branch_is_made()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var worktrees = AliceWorktrees();
        var path = (await worktrees.PrepareAsync(Alice, TaskId, CancellationToken.None)).Worktree!.Path;
        File.WriteAllText(Path.Combine(path, "work.txt"), "work made detached");

        var status = await worktrees.StatusAsync(TaskId, CancellationToken.None);
        Assert.Null(status.Branch);
        Assert.Single(status.Changes);

        var refused = await worktrees.HandOverAsync(TaskId, null, "Work", CancellationToken.None);

        Assert.Equal(TaskHandoffOutcomes.NoBranch, refused.Outcome);
        Assert.Null(refused.Branch);
        Assert.Equal("?? work.txt", Git(path, "status", "--porcelain"));

        var handed = await worktrees.HandOverAsync(TaskId, Branch, "Work", CancellationToken.None);

        Assert.Equal(TaskHandoffOutcomes.Pushed, handed.Outcome);
        Assert.Equal(Branch, handed.Branch);
        Assert.Equal(Branch, Git(path, "symbolic-ref", "--short", "HEAD"));
        Assert.Equal(handed.Head, Git(Remote, "rev-parse", $"refs/heads/{Branch}"));

        // The end of the hand-over frees the branch, as at the end of a run: noted as the task's
        var state = await worktrees.ReleaseAsync(path, othersWorking: false, CancellationToken.None);
        Assert.Equal(Branch, state!.Branch);
    }

    [Fact]
    public async Task A_task_without_a_worktree_on_this_agent_says_so()
    {
        if (!GitAvailable)
            return;
        TwoMachines();
        var worktrees = BobWorktrees();

        Assert.Equal(TaskWorktreeStatusErrors.NoWorktree, (await worktrees.StatusAsync(TaskId, CancellationToken.None)).Error);
        Assert.Equal(TaskHandoffOutcomes.NoWorktree, (await worktrees.HandOverAsync(TaskId, Branch, null, CancellationToken.None)).Outcome);
    }

    private static void Commit(string repository, string file, string message)
    {
        File.WriteAllText(Path.Combine(repository, file), message);
        Git(repository, "add", file);
        Git(repository, "commit", "-q", "-m", message);
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(ExecutableResolver.Resolve("git")!)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "Test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error}");
        return output.Trim();
    }
}

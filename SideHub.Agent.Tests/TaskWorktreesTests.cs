using System.Diagnostics;
using SideHub.Agent.Review;

namespace SideHub.Agent.Tests;

/// <summary>
/// The agent steps of a workflow execution that leads a task run in a worktree of that task, kept from one step to the
/// next; the ticket's branch is checked out there only while a run works, so the developer can take it between two steps.
/// </summary>
public sealed class TaskWorktreesTests : IDisposable
{
    private static bool GitAvailable => !OperatingSystem.IsWindows() && ExecutableResolver.Resolve("git") is not null;
    private const string TaskId = "65252733-e16a-4210-b56a-b0bd77749cb5";
    private const string OtherTaskId = "2d0c1858-d914-47aa-8ad0-00a8a3989f0d";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sidehub-task-worktrees-");
    private readonly List<string> _log = [];

    public void Dispose() => _root.Delete(recursive: true);

    private string Remote => Path.Combine(_root.FullName, "remote.git");
    private string Work => Path.Combine(_root.FullName, "work");
    private string Other => Path.Combine(_root.FullName, "other");
    private string Worktrees => Path.Combine(_root.FullName, "worktrees");

    private TaskWorktrees NewWorktrees() => new("4a3a6adc-6054-4cf5-9d05-e9569345bb17", _log.Add, Worktrees);

    /// <summary>A bare remote whose default branch is develop, cloned into <see cref="Work"/>, where the developer has
    /// unrelated changes in progress on a branch of their own.</summary>
    private void CloneWithWorkInProgress()
    {
        Git(_root.FullName, "init", "-q", "--bare", "-b", "develop", Remote);
        Git(_root.FullName, "clone", "-q", Remote, Work);
        Git(Work, "checkout", "-q", "-b", "develop");
        Commit(Work, "readme.txt", "initial");
        Git(Work, "push", "-q", "-u", "origin", "develop");
        Git(Work, "remote", "set-head", "origin", "-a");
        Git(Work, "checkout", "-q", "-b", "my-own-work");
        File.WriteAllText(Path.Combine(Work, "readme.txt"), "the developer's change in progress");
    }

    /// <summary>What the CLI of the implementation does: the ticket's branch, one commit.</summary>
    private static void Implement(string worktree, string branch, string file)
    {
        Git(worktree, "checkout", "-q", "-b", branch);
        Commit(worktree, file, "implement");
    }

    [Fact]
    public async Task The_first_run_works_in_a_worktree_of_the_task_at_the_default_branch_leaving_the_developers_folder_alone()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();

        var prepared = await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None);

        Assert.Null(prepared.Refusal);
        Assert.NotNull(prepared.Worktree);
        var path = prepared.Worktree.Path;
        Assert.Equal(worktrees.PathOf(TaskId), path);
        Assert.Equal(Path.Combine(Worktrees, "4a3a6adc-6054-4cf5-9d05-e9569345bb17-tasks", "65252733e16a"), path);
        Assert.Equal(Git(Work, "rev-parse", "origin/develop"), Git(path, "rev-parse", "HEAD"));
        Assert.Equal("initial", File.ReadAllText(Path.Combine(path, "readme.txt")));
        // Detached: the CLI names the ticket's branch
        Assert.Throws<InvalidOperationException>(() => Git(path, "symbolic-ref", "-q", "HEAD"));
        Assert.Equal("my-own-work", Git(Work, "symbolic-ref", "--short", "HEAD"));
        Assert.Equal("the developer's change in progress", File.ReadAllText(Path.Combine(Work, "readme.txt")));
    }

    [Fact]
    public async Task The_end_of_a_run_frees_the_tickets_branch_for_the_developer_and_the_next_run_takes_it_back_with_their_commits()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();
        var path = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        Implement(path, "feature/lut-1-change-readme", "change.txt");

        var state = await worktrees.ReleaseAsync(path, othersWorking: false, CancellationToken.None);

        Assert.Equal(new TaskWorktreeState(TaskId, path, "feature/lut-1-change-readme", Git(path, "rev-parse", "HEAD")), state);
        Assert.Throws<InvalidOperationException>(() => Git(path, "symbolic-ref", "-q", "HEAD"));
        Assert.True(File.Exists(Path.Combine(path, "change.txt")), "the files stay as the run left them");

        // The developer takes the branch, commits on it, and goes back to their work
        Git(Work, "stash", "-q");
        Git(Work, "checkout", "-q", "feature/lut-1-change-readme");
        Commit(Work, "review.txt", "developer's fix");
        Git(Work, "checkout", "-q", "my-own-work");

        var again = await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None);

        Assert.Null(again.Refusal);
        Assert.Equal("feature/lut-1-change-readme", again.Worktree!.Branch);
        Assert.Equal("feature/lut-1-change-readme", Git(path, "symbolic-ref", "--short", "HEAD"));
        Assert.True(File.Exists(Path.Combine(path, "review.txt")), "the developer's commit is there");
    }

    [Fact]
    public async Task A_branch_the_developer_has_checked_out_refuses_the_run_and_says_where()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();
        var path = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        Implement(path, "feature/lut-1-change-readme", "change.txt");
        await worktrees.ReleaseAsync(path, othersWorking: false, CancellationToken.None);
        Git(Work, "stash", "-q");
        Git(Work, "checkout", "-q", "feature/lut-1-change-readme");

        var refused = await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None);

        Assert.Null(refused.Worktree);
        Assert.NotNull(refused.Refusal);
        Assert.Contains("feature/lut-1-change-readme", refused.Refusal);
        Assert.Contains(Work, refused.Refusal);
        Assert.Equal("feature/lut-1-change-readme", Git(Work, "symbolic-ref", "--short", "HEAD"));
    }

    [Fact]
    public async Task A_run_still_working_keeps_the_branch_checked_out()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();
        var path = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        Implement(path, "feature/lut-1", "change.txt");

        var state = await worktrees.ReleaseAsync(path, othersWorking: true, CancellationToken.None);

        Assert.Equal("feature/lut-1", state!.Branch);
        Assert.Equal("feature/lut-1", Git(path, "symbolic-ref", "--short", "HEAD"));
    }

    [Fact]
    public async Task A_branch_deleted_since_is_forgotten_and_the_run_starts_where_the_worktree_is()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();
        var path = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        Implement(path, "feature/lut-1", "change.txt");
        await worktrees.ReleaseAsync(path, othersWorking: false, CancellationToken.None);
        Git(Work, "branch", "-q", "-D", "feature/lut-1");

        var prepared = await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None);

        Assert.Null(prepared.Refusal);
        Assert.Equal("", prepared.Worktree!.Branch);
    }

    [Fact]
    public async Task The_worktrees_of_tasks_no_longer_led_are_removed_unless_they_hold_uncommitted_work_or_a_run()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();
        var done = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        Implement(done, "feature/lut-1", "change.txt");
        await worktrees.ReleaseAsync(done, othersWorking: false, CancellationToken.None);
        var dirty = (await worktrees.PrepareAsync(Work, OtherTaskId, CancellationToken.None)).Worktree!.Path;
        File.WriteAllText(Path.Combine(dirty, "readme.txt"), "not committed");

        var removed = await worktrees.RemoveInactiveAsync(Work, [], _ => false, CancellationToken.None);

        Assert.Equal([TaskId], removed);
        Assert.False(Directory.Exists(done));
        Assert.False(File.Exists(done + ".json"));
        Assert.Equal(Git(Work, "rev-parse", "feature/lut-1"), Git(Work, "rev-parse", "refs/heads/feature/lut-1"));
        Assert.True(Directory.Exists(dirty), "uncommitted work is never thrown away");
        Assert.Contains(_log, line => line.Contains("kept") && line.Contains("uncommitted changes"));

        File.WriteAllText(Path.Combine(dirty, "readme.txt"), "initial");
        Assert.Empty(await worktrees.RemoveInactiveAsync(Work, [OtherTaskId], _ => false, CancellationToken.None));
        Assert.Empty(await worktrees.RemoveInactiveAsync(Work, [], path => path == dirty, CancellationToken.None));
        Assert.Equal([OtherTaskId], await worktrees.RemoveInactiveAsync(Work, [], _ => false, CancellationToken.None));
    }

    [Fact]
    public async Task A_folder_that_is_not_a_repository_leaves_the_run_in_the_agents_folder()
    {
        if (!GitAvailable)
            return;
        Directory.CreateDirectory(Work);

        var prepared = await NewWorktrees().PrepareAsync(Work, TaskId, CancellationToken.None);

        Assert.Same(TaskWorktreePreparation.InFolder, prepared);
    }

    [Fact]
    public async Task A_worktree_deleted_by_hand_is_made_again()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();
        var path = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        Directory.Delete(path, recursive: true);

        var prepared = await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None);

        Assert.Equal(path, prepared.Worktree!.Path);
        Assert.True(File.Exists(Path.Combine(path, ".git")));
    }

    [Fact]
    public async Task A_worktree_whose_files_were_cut_short_is_filled_at_the_next_run_keeping_what_git_does_not_know()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        var worktrees = NewWorktrees();
        var path = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        // What a git killed while it wrote the files leaves: no index, its lock, files missing
        var gitDirectory = Git(path, "rev-parse", "--absolute-git-dir");
        File.Delete(Path.Combine(gitDirectory, "index"));
        File.WriteAllText(Path.Combine(gitDirectory, "index.lock"), "");
        File.Delete(Path.Combine(path, "readme.txt"));
        File.WriteAllText(Path.Combine(path, "notes.txt"), "not git's");

        Assert.Equal(path, (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree?.Path);

        Assert.Equal("initial", File.ReadAllText(Path.Combine(path, "readme.txt")));
        Assert.Equal("?? notes.txt", Git(path, "status", "--porcelain"));
    }

    [Fact]
    public async Task A_worktree_whose_files_cannot_be_written_refuses_the_run_instead_of_sending_it_to_the_developers_folder()
    {
        if (!GitAvailable)
            return;
        CloneWithWorkInProgress();
        // The object of readme.txt is gone: git cannot write the file
        var blob = Git(Work, "rev-parse", "origin/develop:readme.txt");
        var stored = Path.Combine(Work, ".git", "objects", blob[..2], blob[2..]);
        var moved = Path.Combine(_root.FullName, "blob");
        File.Move(stored, moved);
        var worktrees = NewWorktrees();

        var refused = await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None);

        Assert.Null(refused.Worktree);
        Assert.Contains(worktrees.PathOf(TaskId), refused.Refusal);
        Assert.Contains("Run the step again", refused.Refusal);

        File.Move(moved, stored);
        var path = (await worktrees.PrepareAsync(Work, TaskId, CancellationToken.None)).Worktree!.Path;
        Assert.Equal("initial", File.ReadAllText(Path.Combine(path, "readme.txt")));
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

using System.Diagnostics;
using SideHub.Agent.Review;

namespace SideHub.Agent.Tests;

/// <summary>The tasks of the agent's queue run in a worktree of their own, kept from one task to the next (doc 71).</summary>
public sealed class QueueWorktreeTests : IDisposable
{
    private static bool GitAvailable => !OperatingSystem.IsWindows() && ExecutableResolver.Resolve("git") is not null;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sidehub-queue-worktree-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Remote => Path.Combine(_root.FullName, "remote.git");
    private string Work => Path.Combine(_root.FullName, "work");
    private string Other => Path.Combine(_root.FullName, "other");
    private string Worktrees => Path.Combine(_root.FullName, "worktrees");

    private QueueWorktree NewWorktree(List<string>? log = null) =>
        new("4a3a6adc-6054-4cf5-9d05-e9569345bb17", line => log?.Add(line), Worktrees);

    /// <summary>A bare remote with one commit on main, cloned into <see cref="Work"/> (main follows origin/main).</summary>
    private void CloneWithRemote()
    {
        Git(_root.FullName, "init", "-q", "--bare", "-b", "main", Remote);
        Git(_root.FullName, "clone", "-q", Remote, Work);
        Git(Work, "checkout", "-q", "-b", "main");
        Commit(Work, "readme.txt", "initial");
        Git(Work, "push", "-q", "-u", "origin", "main");
    }

    /// <summary>The clone a sandbox works in, as <c>SandboxHost</c> makes it, with one commit of its session.</summary>
    private string SandboxClone(string worktree, string file, string message)
    {
        var clone = Path.Combine(_root.FullName, $"clone-{file}");
        Git(_root.FullName, "clone", "-q", "--no-local", worktree, clone);
        Commit(clone, file, message);
        return clone;
    }

    [Fact]
    public async Task The_commits_of_a_sandbox_join_the_queues_branch_even_when_it_moved_on()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        var first = SandboxClone(worktree.Path, "a.txt", "from the first");
        var second = SandboxClone(worktree.Path, "b.txt", "from the second");

        Assert.Null(await worktree.BringBackAsync("git-upload-pack", first, "pty-1", CancellationToken.None));
        Assert.Equal(Git(first, "rev-parse", "HEAD"), Git(worktree.Path, "rev-parse", "HEAD"));
        // Asked again (task done, then the end of the terminal): nothing more
        Assert.Null(await worktree.BringBackAsync("git-upload-pack", first, "pty-1", CancellationToken.None));

        Assert.Null(await worktree.BringBackAsync("git-upload-pack", second, "pty-2", CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(worktree.Path, "a.txt")) && File.Exists(Path.Combine(worktree.Path, "b.txt")));
        Assert.Empty(Git(worktree.Path, "for-each-ref", "refs/sidehub"));
        Assert.Empty(Git(worktree.Path, "status", "--porcelain"));
    }

    [Fact]
    public async Task The_commits_of_a_sandbox_that_do_not_merge_are_kept_and_the_worktree_is_left_as_it_was()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        var clone = SandboxClone(worktree.Path, "same.txt", "sandbox");
        File.WriteAllText(Path.Combine(worktree.Path, "same.txt"), "something else");
        Git(worktree.Path, "add", "-A");
        Git(worktree.Path, "commit", "-q", "-m", "elsewhere");
        var head = Git(worktree.Path, "rev-parse", "HEAD");

        Assert.NotNull(await worktree.BringBackAsync("git-upload-pack", clone, "pty-1", CancellationToken.None));

        Assert.Equal(head, Git(worktree.Path, "rev-parse", "HEAD"));
        Assert.Empty(Git(worktree.Path, "status", "--porcelain"));
        Assert.Equal(Git(clone, "rev-parse", "HEAD"), Git(worktree.Path, "rev-parse", "refs/sidehub/sandbox/pty-1"));
    }

    private void PushFromElsewhere(string file, string message)
    {
        if (!Directory.Exists(Other))
            Git(_root.FullName, "clone", "-q", Remote, Other);
        Git(Other, "pull", "-q", "--ff-only");
        Commit(Other, file, message);
        Git(Other, "push", "-q", "origin", "main");
    }

    [Fact]
    public async Task The_first_task_creates_the_worktree_on_its_branch_following_the_folders_upstream()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();

        var prepared = await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.Equal(worktree.Path, prepared.Path);
        Assert.Equal("sidehub/queue-4a3a6adc", prepared.Branch);
        Assert.True(worktree.Exists);
        Assert.Equal("sidehub/queue-4a3a6adc", Git(worktree.Path, "symbolic-ref", "--short", "HEAD"));
        Assert.Equal("origin/main", Git(worktree.Path, "rev-parse", "--abbrev-ref", "@{u}"));
        Assert.Equal(Git(Work, "rev-parse", "HEAD"), Git(worktree.Path, "rev-parse", "HEAD"));
        // The user's folder is left as it was.
        Assert.Equal("main", Git(Work, "symbolic-ref", "--short", "HEAD"));
        Assert.Null(prepared.Setup);
    }

    [Fact]
    public async Task Before_each_task_the_worktree_catches_up_with_the_remote()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        PushFromElsewhere("other.txt", "pushed meanwhile");

        await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.Equal(Git(Other, "rev-parse", "HEAD"), Git(worktree.Path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Unpushed_work_is_never_rewritten_when_the_remote_moved_on()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var log = new List<string>();
        var worktree = NewWorktree(log);
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "task.txt", "reviewed task");
        var reviewed = Git(worktree.Path, "rev-parse", "HEAD");
        PushFromElsewhere("other.txt", "pushed meanwhile");

        var prepared = await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.Equal(reviewed, Git(worktree.Path, "rev-parse", "HEAD"));
        Assert.Contains(log, line => line.Contains("stays where it is"));
        // The task is told how far behind its base it starts.
        Assert.Equal(1, prepared.Behind);
        Assert.Equal("origin/main", prepared.Base);
    }

    [Fact]
    public async Task A_worktree_that_caught_up_is_not_behind()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        PushFromElsewhere("other.txt", "pushed meanwhile");

        var prepared = await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.Equal(0, prepared.Behind);
        Assert.Null(prepared.Base);
    }

    [Fact]
    public void The_note_of_a_branch_behind_names_its_base_and_forbids_rewriting_it()
    {
        var note = QueueWorktree.BehindNote(3, "origin/main");

        Assert.Contains("3 commits behind `origin/main`", note);
        Assert.Contains("do not rebase", note);
        Assert.DoesNotContain("\u2014", note);
        Assert.Contains("1 commit behind its base", QueueWorktree.BehindNote(1, null));
    }

    [Fact]
    public async Task Work_already_pushed_is_kept_and_the_worktree_goes_on_from_it()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "task.txt", "first task");
        Git(worktree.Path, "push", "-q", "origin", "HEAD:refs/heads/main");
        PushFromElsewhere("other.txt", "pushed after it");

        await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.Equal(Git(Other, "rev-parse", "HEAD"), Git(worktree.Path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task A_push_u_typed_in_the_worktree_does_not_keep_the_queue_off_the_folder_s_branch()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var log = new List<string>();
        var worktree = NewWorktree(log);
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "task.txt", "task");
        // What a CLI types when asked to push from the queue's terminal.
        Git(worktree.Path, "push", "-q", "-u", "origin", "sidehub/queue-4a3a6adc");
        Assert.Equal("origin/sidehub/queue-4a3a6adc", Git(worktree.Path, "rev-parse", "--abbrev-ref", "@{u}"));

        await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.Equal("origin/main", Git(worktree.Path, "rev-parse", "--abbrev-ref", "@{u}"));
        Assert.Contains(log, line => line.Contains("followed origin/sidehub/queue-4a3a6adc, it follows origin/main again"));
    }

    [Fact]
    public async Task The_push_after_a_push_u_lands_on_the_folder_s_branch_without_waiting_for_a_task()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "task.txt", "task");
        Git(worktree.Path, "push", "-q", "-u", "origin", "sidehub/queue-4a3a6adc");
        Commit(worktree.Path, "next.txt", "next task");
        using var reporter = new Outgoing.OutgoingCommitsReporter(() => (worktree.Path, true), (_, _) => Task.FromResult(true),
            _ => { }, ct => worktree.FollowFolderUpstreamAsync(Work, ct));

        var push = await reporter.PushAsync("request-1", Git(worktree.Path, "rev-parse", "HEAD"), CancellationToken.None);

        Assert.Null(push.Error);
        Assert.Equal(Git(worktree.Path, "rev-parse", "HEAD"), Git(Remote, "rev-parse", "refs/heads/main"));
    }

    private Outgoing.OutgoingCommitsReporter NewReporter(QueueWorktree worktree) =>
        new(() => (worktree.Path, true), (_, _) => Task.FromResult(true), _ => { },
            ct => worktree.FollowFolderUpstreamAsync(Work, ct), ct => worktree.CatchUpFolderAsync(Work, ct));

    /// <summary>What the folder holds when the queue's task, which changes readme.txt and adds task.txt, is pushed.</summary>
    [Theory]
    [InlineData("nothing", FolderSync.Updated)]
    [InlineData("other-file", FolderSync.Updated)]
    [InlineData("same-file", FolderSync.LocalChanges)]
    [InlineData("untracked-file", FolderSync.LocalChanges)]
    [InlineData("ignored-file", FolderSync.LocalChanges)]
    [InlineData("commit", FolderSync.LocalCommits)]
    public async Task The_folder_follows_the_push_of_the_queue_unless_it_holds_work_in_the_way(string holds, string expected)
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        Commit(Work, "other.txt", "other");
        Git(Work, "push", "-q", "origin", "main");
        // Never stashed, even when the person's config asks for it.
        Git(Work, "config", "merge.autoStash", "true");
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "readme.txt", "changed by the task");
        Commit(worktree.Path, "task.txt", "task");
        var local = holds switch
        {
            "other-file" => "other.txt",
            "same-file" => "readme.txt",
            "untracked-file" or "ignored-file" => "task.txt",
            _ => null,
        };
        if (local is not null)
            File.WriteAllText(Path.Combine(Work, local), "mine");
        if (holds == "ignored-file")
            File.WriteAllText(Path.Combine(Work, ".git", "info", "exclude"), "task.txt\n");
        if (holds == "commit")
            Commit(Work, "mine.txt", "mine");
        var before = Git(Work, "rev-parse", "HEAD");
        var pushed = Git(worktree.Path, "rev-parse", "HEAD");
        using var reporter = NewReporter(worktree);

        var push = await reporter.PushAsync("request-1", pushed, CancellationToken.None);

        Assert.Null(push.Error);
        Assert.Equal(expected, push.Folder);
        Assert.Equal(pushed, Git(Remote, "rev-parse", "refs/heads/main"));
        Assert.Equal(expected == FolderSync.Updated ? pushed : before, Git(Work, "rev-parse", "HEAD"));
        Assert.Equal("main", Git(Work, "symbolic-ref", "--short", "HEAD"));
        if (local is not null)
            Assert.Equal("mine", File.ReadAllText(Path.Combine(Work, local)));
        Assert.Empty(Git(Work, "stash", "list"));
    }

    [Fact]
    public async Task The_folder_follows_a_push_typed_in_the_worktree_too()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "task.txt", "task");
        using var reporter = NewReporter(worktree);
        await reporter.RefreshAsync(CancellationToken.None);
        Assert.False(File.Exists(Path.Combine(Work, "task.txt")));

        // "Intégrer et pousser": the CLI pushes, not the agent.
        Git(worktree.Path, "push", "-q", "origin", "HEAD:main");
        await reporter.RefreshAsync(CancellationToken.None);

        Assert.Equal(Git(worktree.Path, "rev-parse", "HEAD"), Git(Work, "rev-parse", "HEAD"));
        Assert.Empty(Git(Work, "status", "--porcelain"));
    }

    [Fact]
    public async Task A_folder_moved_to_another_branch_meanwhile_is_left_alone()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "task.txt", "task");
        Git(worktree.Path, "push", "-q", "origin", "HEAD:main");
        Git(Work, "checkout", "-q", "-b", "develop");
        var before = Git(Work, "rev-parse", "HEAD");

        Assert.Null(await worktree.CatchUpFolderAsync(Work, CancellationToken.None));

        Assert.Equal(before, Git(Work, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task A_connection_cut_while_the_branch_is_checked_leaves_the_git_config_alone()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var log = new List<string>();
        var worktree = NewWorktree(log);
        await worktree.PrepareAsync(Work, CancellationToken.None);
        log.Clear();
        var config = Path.Combine(Work, ".git", "config");
        var content = File.ReadAllText(config);
        var written = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(config, written);

        // Cut at every moment of the check, from before its first git command to after its last one.
        var check = Stopwatch.StartNew();
        await worktree.FollowFolderUpstreamAsync(Work, CancellationToken.None);
        var longest = check.Elapsed * 1.5;
        const int cuts = 30;
        for (var i = 0; i < cuts; i++)
        {
            using var connection = new CancellationTokenSource();
            var following = worktree.FollowFolderUpstreamAsync(Work, connection.Token);
            await Task.WhenAny(following, Task.Delay(longest * i / cuts));
            connection.Cancel();
            try { await following; }
            catch (OperationCanceledException) { }
        }

        Assert.Empty(log);
        Assert.Equal(content, File.ReadAllText(config));
        Assert.Equal(written, File.GetLastWriteTimeUtc(config));
        Assert.False(File.Exists(config + ".lock"));
    }

    [Fact]
    public async Task An_upstream_git_could_not_read_is_not_taken_for_none()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var log = new List<string>();
        var worktree = NewWorktree(log);
        await worktree.PrepareAsync(Work, CancellationToken.None);
        log.Clear();
        // A config of the worktree's own that git refuses: the upstream cannot be read there, only in the folder.
        Git(Work, "config", "extensions.worktreeConfig", "true");
        File.WriteAllText(Git(worktree.Path, "rev-parse", "--path-format=absolute", "--git-path", "config.worktree"),
            "[branch \"broken\"]\n\tmerge\n");
        var config = Path.Combine(Work, ".git", "config");
        var written = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(config, written);

        await worktree.FollowFolderUpstreamAsync(Work, CancellationToken.None);

        Assert.Empty(log);
        Assert.Equal(written, File.GetLastWriteTimeUtc(config));
    }

    [Fact]
    public async Task Without_a_worktree_the_folder_s_upstream_is_left_alone()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();

        await worktree.FollowFolderUpstreamAsync(Work, CancellationToken.None);

        Assert.False(worktree.Exists);
        Assert.Equal("origin/main", Git(Work, "rev-parse", "--abbrev-ref", "@{u}"));
    }

    [Fact]
    public async Task A_folder_branch_that_follows_nothing_sends_the_queue_s_push_to_its_namesake_not_to_main()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        var main = Git(Remote, "rev-parse", "refs/heads/main");
        // develop made in the folder and pushed without -u: it follows nothing, origin/develop exists.
        Git(Work, "checkout", "-q", "-b", "develop");
        Commit(Work, "develop.txt", "develop only");
        Git(Work, "push", "-q", "origin", "develop");

        await worktree.PrepareAsync(Work, CancellationToken.None);
        Assert.Equal("origin/develop", Git(worktree.Path, "rev-parse", "--abbrev-ref", "@{u}"));
        Assert.Equal(Git(Work, "rev-parse", "HEAD"), Git(worktree.Path, "rev-parse", "HEAD"));
        Commit(worktree.Path, "task.txt", "task");
        using var reporter = new Outgoing.OutgoingCommitsReporter(() => (worktree.Path, true), (_, _) => Task.FromResult(true),
            _ => { }, ct => worktree.FollowFolderUpstreamAsync(Work, ct));

        var push = await reporter.PushAsync("request-1", Git(worktree.Path, "rev-parse", "HEAD"), CancellationToken.None);

        Assert.Null(push.Error);
        Assert.Equal(Git(worktree.Path, "rev-parse", "HEAD"), Git(Remote, "rev-parse", "refs/heads/develop"));
        Assert.Equal(main, Git(Remote, "rev-parse", "refs/heads/main"));
        // The user's folder is left as it was.
        Assert.Equal("", Git(Work, "for-each-ref", "--format=%(upstream)", "refs/heads/develop"));
    }

    [Fact]
    public async Task A_folder_branch_never_pushed_has_the_queue_s_push_create_it_on_the_remote()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        var main = Git(Remote, "rev-parse", "refs/heads/main");
        Git(Work, "checkout", "-q", "-b", "feature");
        Commit(Work, "feature.txt", "local only");

        var prepared = await worktree.PrepareAsync(Work, CancellationToken.None);
        Assert.NotNull(prepared);
        Assert.Equal(0, prepared.Behind);
        Assert.Equal(Git(Work, "rev-parse", "HEAD"), Git(worktree.Path, "rev-parse", "HEAD"));
        Commit(worktree.Path, "task.txt", "task");
        var outgoing = await Outgoing.OutgoingCommitsReader.ReadAsync(worktree.Path, CancellationToken.None);
        Assert.Equal("feature", outgoing.RemoteBranch);

        var push = await Outgoing.OutgoingCommitsReader.PushAsync(worktree.Path, Git(worktree.Path, "rev-parse", "HEAD"), CancellationToken.None);

        Assert.Null(push.Error);
        Assert.Equal(Git(worktree.Path, "rev-parse", "HEAD"), Git(Remote, "rev-parse", "refs/heads/feature"));
        Assert.Equal(main, Git(Remote, "rev-parse", "refs/heads/main"));
    }

    [Fact]
    public async Task A_worktree_removed_by_hand_is_created_again_on_its_branch()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Commit(worktree.Path, "task.txt", "kept on the branch");
        var head = Git(worktree.Path, "rev-parse", "HEAD");
        Directory.Delete(worktree.Path, recursive: true);

        var prepared = await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.NotNull(prepared);
        Assert.Equal(head, Git(worktree.Path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Its_branch_checked_out_elsewhere_leaves_the_task_in_the_folder()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        await worktree.PrepareAsync(Work, CancellationToken.None);
        Git(Work, "worktree", "remove", "--force", worktree.Path);
        Git(Work, "checkout", "-q", "sidehub/queue-4a3a6adc");

        Assert.Null(await worktree.PrepareAsync(Work, CancellationToken.None));
        Assert.False(worktree.Exists);
    }

    [Fact]
    public async Task Outside_git_the_task_stays_in_the_folder()
    {
        if (!GitAvailable)
            return;
        Directory.CreateDirectory(Work);
        var worktree = NewWorktree();

        Assert.Null(await worktree.PrepareAsync(Work, CancellationToken.None));
    }

    [Fact]
    public async Task A_setup_is_run_until_it_succeeded_as_written()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        Directory.CreateDirectory(Path.Combine(Work, ".sidehub"));
        File.WriteAllText(Path.Combine(Work, ".sidehub", QueueWorktree.ConfigFile), """{ "setup": "npm ci" }""");
        var worktree = NewWorktree();

        var first = await worktree.PrepareAsync(Work, CancellationToken.None);
        Assert.Equal("npm ci", first!.Setup);
        var environment = worktree.TerminalEnvironment(Work, first.Setup);
        Assert.Equal("npm ci", environment[QueueWorktree.SetupVariable]);
        Assert.Equal(Work, environment[QueueWorktree.RepositoryVariable]);

        // What the typed line writes once the setup succeeded.
        File.WriteAllText(environment[QueueWorktree.SetupMarkerVariable], "npm ci");
        Assert.Null((await worktree.PrepareAsync(Work, CancellationToken.None))!.Setup);

        File.WriteAllText(Path.Combine(Work, ".sidehub", QueueWorktree.ConfigFile), """{ "setup": "npm ci && npm run build" }""");
        Assert.Equal("npm ci && npm run build", (await worktree.PrepareAsync(Work, CancellationToken.None))!.Setup);
    }

    [Fact]
    public async Task The_queue_s_claude_gets_the_folder_s_own_permissions_when_git_ignores_them()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        File.WriteAllText(Path.Combine(Work, ".gitignore"), ".claude/\n");
        Git(Work, "add", ".gitignore");
        Git(Work, "commit", "-q", "-m", "ignore claude");
        Git(Work, "push", "-q", "origin", "main");
        Directory.CreateDirectory(Path.Combine(Work, ".claude"));
        File.WriteAllText(Path.Combine(Work, ".claude", "settings.local.json"), """{ "permissions": { "allow": ["Bash(npm run build)"] } }""");
        var worktree = NewWorktree();

        await worktree.PrepareAsync(Work, CancellationToken.None);

        var linked = new FileInfo(Path.Combine(worktree.Path, ".claude", "settings.local.json"));
        Assert.Equal(Path.Combine(Work, ".claude", "settings.local.json"), linked.LinkTarget);
        Assert.Equal("", Git(worktree.Path, "status", "--porcelain"));
    }

    [Fact]
    public async Task Settings_git_would_show_are_not_linked()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        // Whatever the machine's own ignore file says (claude adds its settings to ~/.config/git/ignore).
        Git(Work, "config", "core.excludesFile", Path.Combine(_root.FullName, "no-ignore"));
        Directory.CreateDirectory(Path.Combine(Work, ".claude"));
        File.WriteAllText(Path.Combine(Work, ".claude", "settings.local.json"), "{}");
        var worktree = NewWorktree();

        await worktree.PrepareAsync(Work, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(worktree.Path, ".claude", "settings.local.json")));
    }

    [Theory]
    [InlineData("bash", true)]
    [InlineData("zsh", true)]
    [InlineData("cmd", false)]
    [InlineData("pwsh", false)]
    public void The_setup_line_is_typed_for_a_posix_shell_only(string shell, bool typed)
    {
        var line = QueueWorktree.SetupLine(shell);

        Assert.Equal(typed, line is not null);
        if (line is not null)
        {
            Assert.EndsWith("\r", line);
            Assert.Contains("$" + QueueWorktree.SetupVariable, line);
            Assert.Contains("$" + QueueWorktree.SetupMarkerVariable, line);
        }
    }

    [Fact]
    public void A_round_in_the_queue_worktree_does_not_overlap_one_in_the_folder()
    {
        var activity = new WorkReviewActivity(Path.Combine(_root.FullName, "activity.jsonl"));
        var at = DateTimeOffset.UtcNow;
        var inFolder = Guid.NewGuid();
        var inWorktree = Guid.NewGuid();
        var olderAgent = Guid.NewGuid();
        activity.Append(new(inFolder, 1, "agent2", WorkReviewActivity.Start, at, "/srv/repo"));

        Assert.False(activity.Overlaps(inWorktree, 1, at.AddMinutes(-1), at.AddMinutes(5), "/home/u/.sidehub/worktrees/agent1"));
        Assert.True(activity.Overlaps(inWorktree, 1, at.AddMinutes(-1), at.AddMinutes(5), "/srv/repo/"));

        // An older agent's entry says no folder: it counts for every one.
        activity.Append(new(olderAgent, 1, "agent3", WorkReviewActivity.Start, at));
        Assert.True(activity.Overlaps(inWorktree, 1, at.AddMinutes(-1), at.AddMinutes(5), "/home/u/.sidehub/worktrees/agent1"));
    }

    [Fact]
    public async Task A_worktree_whose_files_were_cut_short_is_filled_at_the_next_run_keeping_what_git_does_not_know()
    {
        if (!GitAvailable)
            return;
        CloneWithRemote();
        var worktree = NewWorktree();
        var path = (await worktree.PrepareAsync(Work, CancellationToken.None))!.Path;
        // What a git killed while it wrote the files leaves: no index, its lock, files missing
        var gitDirectory = Git(path, "rev-parse", "--absolute-git-dir");
        File.Delete(Path.Combine(gitDirectory, "index"));
        File.WriteAllText(Path.Combine(gitDirectory, "index.lock"), "");
        File.Delete(Path.Combine(path, "readme.txt"));
        File.WriteAllText(Path.Combine(path, "notes.txt"), "not git's");

        Assert.NotNull(await worktree.PrepareAsync(Work, CancellationToken.None));

        Assert.Equal("initial", File.ReadAllText(Path.Combine(path, "readme.txt")));
        Assert.Equal("?? notes.txt", Git(path, "status", "--porcelain"));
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
        // Commits need an identity; the machine's may be unset.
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

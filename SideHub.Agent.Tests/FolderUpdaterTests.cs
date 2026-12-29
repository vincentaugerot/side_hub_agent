using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using SideHub.Agent.Models;

namespace SideHub.Agent.Tests;

/// <summary>The repository's folder is brought up to date when a person opens a session in it, and never loses work.</summary>
[Collection(nameof(ConsoleOutputCollection))]
public sealed class FolderUpdaterTests : IDisposable
{
    private static bool GitAvailable => !OperatingSystem.IsWindows() && ExecutableResolver.Resolve("git") is not null;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sidehub-folder-updater-");
    private readonly List<string> _log = [];

    public void Dispose() => _root.Delete(recursive: true);

    private string Remote => Path.Combine(_root.FullName, "remote.git");
    private string Work => Path.Combine(_root.FullName, "work");
    private string Other => Path.Combine(_root.FullName, "other");

    /// <summary>Two machines on <c>develop</c>; the other one pushed <paramref name="commits"/> commits since.</summary>
    private void OtherMachinePushed(int commits)
    {
        Git(_root.FullName, "init", "-q", "--bare", "-b", "develop", Remote);
        Git(_root.FullName, "clone", "-q", Remote, Other);
        Git(Other, "checkout", "-q", "-B", "develop");
        Commit(Other, "readme.txt", "initial");
        Commit(Other, "other.txt", "other");
        Git(Other, "push", "-q", "-u", "origin", "develop");
        Git(_root.FullName, "clone", "-q", Remote, Work);
        Push(commits);
    }

    private void Push(int commits)
    {
        for (var i = 1; i <= commits; i++)
        {
            Commit(Other, "readme.txt", $"changed {Guid.NewGuid()}");
            Commit(Other, $"new-{i}.txt", $"new {Guid.NewGuid()}");
        }
        Git(Other, "push", "-q", "origin", "develop");
    }

    private Task<FolderUpdate?> OpenSession(bool busy = false) =>
        FolderUpdater.UpdateAsync(Work, () => busy, _log.Add, CancellationToken.None);

    private string Head(string repository) => Git(repository, "rev-parse", "HEAD");

    [Fact]
    public async Task What_another_machine_pushed_is_there_before_the_session_starts()
    {
        if (!GitAvailable)
            return;
        OtherMachinePushed(2);

        Assert.Equal(new FolderUpdate(FolderSync.Updated, "develop", "origin/develop", 4), await OpenSession());

        Assert.Equal(Head(Other), Head(Work));
        Assert.Empty(Git(Work, "status", "--porcelain"));
        // The next one has nothing to bring, and says nothing.
        Assert.Null(await OpenSession());
    }

    [Theory]
    [InlineData("other-file", FolderSync.Updated)]
    [InlineData("same-file", FolderSync.LocalChanges)]
    [InlineData("untracked-file", FolderSync.LocalChanges)]
    [InlineData("commit", FolderSync.LocalCommits)]
    [InlineData("busy", FolderSync.Busy)]
    public async Task Work_in_the_way_leaves_the_folder_as_it_is_and_the_person_is_told(string holds, string expected)
    {
        if (!GitAvailable)
            return;
        OtherMachinePushed(1);
        var local = holds switch { "other-file" => "other.txt", "same-file" => "readme.txt", "untracked-file" => "new-1.txt", _ => null };
        if (local is not null)
            File.WriteAllText(Path.Combine(Work, local), "mine");
        if (holds == "commit")
            Commit(Work, "mine.txt", "mine");
        var before = Head(Work);

        Assert.Equal(new FolderUpdate(expected, "develop", "origin/develop", 2), await OpenSession(busy: holds == "busy"));

        Assert.Equal(expected == FolderSync.Updated ? Head(Other) : before, Head(Work));
        if (local is not null)
            Assert.Equal("mine", File.ReadAllText(Path.Combine(Work, local)));
        Assert.Empty(Git(Work, "stash", "list"));
    }

    [Fact]
    public async Task Sessions_opened_together_say_it_once()
    {
        if (!GitAvailable)
            return;
        OtherMachinePushed(1);
        Commit(Work, "mine.txt", "mine");

        var said = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => OpenSession()));

        Assert.Equal(FolderSync.LocalCommits, Assert.Single(said, update => update is not null)!.Result);
    }

    [Fact]
    public async Task A_remote_that_cannot_be_reached_moves_nothing_and_is_said_once()
    {
        if (!GitAvailable)
            return;
        OtherMachinePushed(1);
        var before = Head(Work);
        Directory.Move(Remote, Remote + ".away");

        Assert.Equal(new FolderUpdate(FolderSync.NotFetched, "develop", "origin/develop", 0), await OpenSession());
        Assert.Null(await OpenSession());

        Assert.Equal(before, Head(Work));
        Assert.Contains(_log, line => line.Contains("fetch of origin/develop failed"));
    }

    [Fact]
    public async Task A_branch_the_remote_does_not_have_says_nothing()
    {
        if (!GitAvailable)
            return;
        OtherMachinePushed(1);
        Git(Work, "checkout", "-q", "-b", "feature");
        var before = Head(Work);

        Assert.Null(await OpenSession());
        Git(Work, "checkout", "-q", "--detach");
        Assert.Null(await OpenSession());

        Assert.Equal(before, Head(Work));
        Assert.Empty(_log);
    }

    /// <summary>The whole <c>pty.start</c>: only a session a person opens moves the folder, and it moves before the shell.</summary>
    [Theory]
    [InlineData(""" "updateFolder": true, """, true)]
    [InlineData("", false)]
    public async Task Only_a_session_opened_by_a_person_updates_the_folder(string flag, bool updated)
    {
        if (!GitAvailable)
            return;
        OtherMachinePushed(1);
        var before = Head(Work);
        await using var client = new WebSocketClient(
            new AgentConfig { AgentId = $"test-{Guid.NewGuid():N}", Name = "test", SidehubUrl = "ws://127.0.0.1:9/ws/agent", AgentToken = "t", WorkspaceId = "w" },
            new CommandExecutor(Work), Work, "test", Path.Combine(_root.FullName, "run"));
        var message = JsonSerializer.Deserialize<IncomingMessage>(
            $$"""{ "type": "pty.start", {{flag}} "ptySessionId": "pty-{{Guid.NewGuid():N}}", "shell": "sh" }""");
        var handle = typeof(WebSocketClient).GetMethod("HandlePtyStartAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)handle.Invoke(client, [message, CancellationToken.None])!;

        Assert.Equal(updated ? Head(Other) : before, Head(Work));
    }

    [Fact]
    public void The_backend_reads_what_became_of_the_folder_on_the_wire()
    {
        var session = new PtySession(new NodePtyExecutor(Path.GetTempPath()), "bash", DateTime.UtcNow);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        Assert.Contains("""
            "folder":{"result":"updated","branch":"develop","target":"origin/develop","commits":4}
            """.Trim(), JsonSerializer.Serialize(session.StartedMessage("pty-1", false, new FolderUpdate(FolderSync.Updated, "develop", "origin/develop", 4)), options));
        Assert.DoesNotContain("folder", JsonSerializer.Serialize(session.StartedMessage("pty-1", true), options));
    }

    [Fact]
    public async Task Outside_git_nothing_happens()
    {
        if (!GitAvailable)
            return;
        Directory.CreateDirectory(Work);

        Assert.Null(await OpenSession());
    }

    [Theory]
    [InlineData(CliStates.Working, true)]
    [InlineData(CliStates.WaitingInput, true)]
    [InlineData(CliStates.Idle, false)]
    public void A_cli_asking_a_question_is_still_in_its_turn(string state, bool inTurn)
    {
        var states = new CliStateTracker();
        states.Record("pty-1", "claude", state, null, DateTime.UtcNow);

        Assert.Equal(inTurn, states.InTurn("pty-1"));
        Assert.False(states.InTurn("pty-2"));
    }

    private static void Commit(string repository, string file, string content)
    {
        File.WriteAllText(Path.Combine(repository, file), content);
        Git(repository, "add", file);
        Git(repository, "commit", "-q", "-m", content);
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(ExecutableResolver.Resolve("git")!)
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "Test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }
}

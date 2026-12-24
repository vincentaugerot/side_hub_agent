using System.Net;
using SideHub.Agent.Sandbox;

namespace SideHub.Agent.Tests;

/// <summary>A task in a Docker container: what refuses it, what it is given of the machine, and what the agent reads back.</summary>
public sealed class SandboxTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sidehub-sandbox-tests-");
    private readonly List<string> _docker = [];
    private Func<string, DockerResult> _answer = _ => new DockerResult(0, "", "");

    /// <summary>What keeps a container open.</summary>
    private readonly List<string> _held = [];

    public void Dispose() => _root.Delete(recursive: true);

    private static bool Supported => OperatingSystem.IsLinux();

    private SandboxHost NewHost(string agentKey = "agent-1")
    {
        var programs = Directory.CreateDirectory(Path.Combine(_root.FullName, "programs")).FullName;
        Directory.CreateDirectory(Path.Combine(programs, "cli-wrappers"));
        File.WriteAllText(Path.Combine(programs, "sidehub-cli"), "");
        return new SandboxHost(agentKey, new QueueWorktree(agentKey, _ => { }, Path.Combine(_root.FullName, "worktrees")),
            () => "https://api.example.test", _ => { }, (args, _, _, _) =>
            {
                var line = string.Join(' ', args);
                _docker.Add(line);
                return Task.FromResult(_answer(line));
            }, programs, Path.Combine(_root.FullName, "sandboxes"), args =>
            {
                _held.Add(string.Join(' ', args));
                return new Lifeline(() => _held.RemoveAt(0));
            });
    }

    private sealed class Lifeline(Action cut) : IDisposable
    {
        public void Dispose() => cut();
    }

    private void LogIn()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "sandboxes", "logins", "claude", "credentials"));
        File.WriteAllText(Path.Combine(folder.FullName, ".credentials.json"), "{}");
    }

    private static string Created => DateTimeOffset.UtcNow.ToString("O");

    [Theory]
    [InlineData(127, "", SandboxRefusals.DockerMissing)]
    [InlineData(1, "permission denied while trying to connect to the Docker daemon socket", SandboxRefusals.DockerDenied)]
    [InlineData(1, "Cannot connect to the Docker daemon", SandboxRefusals.DockerStopped)]
    public async Task Without_docker_the_sandbox_is_not_available_and_nothing_is_started(int exitCode, string error, string reason)
    {
        if (!Supported)
            return;
        _answer = _ => new DockerResult(exitCode, "", error);
        var host = NewHost();

        Assert.True(await host.RefreshStateAsync(askAgain: false, CancellationToken.None));
        Assert.Equal((false, reason), (host.State!.Available, host.State.Reason));
        Assert.False(await host.RefreshStateAsync(askAgain: false, CancellationToken.None));

        var refused = await Assert.ThrowsAsync<SandboxRefusedException>(() => host.StartLoginAsync("pty-1", "claude", CancellationToken.None));
        Assert.Equal(reason, refused.Reason);
        Assert.All(_docker, line => Assert.StartsWith("version", line));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Not_logged_in_or_no_longer_a_task_is_refused_before_any_container_of_a_session(bool loginGone)
    {
        if (!Supported)
            return;
        if (loginGone)
            LogIn();
        _answer = line => line.EndsWith("claude auth status") ? new DockerResult(1, "", "") : new DockerResult(0, Created, "");
        var host = NewHost();

        await host.RefreshStateAsync(askAgain: true, CancellationToken.None);
        Assert.True(host.State!.Available);
        Assert.Empty(host.State.Connected);
        var refused = await Assert.ThrowsAsync<SandboxRefusedException>(() => host.StartAsync("pty-1", "claude",
            new PreparedWorktree(_root.FullName, "main", null, 0, null), new Dictionary<string, string>(), "/none", _ => Task.CompletedTask, CancellationToken.None));

        Assert.Equal(SandboxRefusals.NotConnected, refused.Reason);
        Assert.DoesNotContain(_docker, line => line.Contains("--detach "));
        Assert.False(host.Knows("pty-1"));
    }

    [Fact]
    public async Task The_login_terminal_has_no_right_on_the_machine_and_sees_only_the_home_and_the_login_of_its_CLI()
    {
        if (!Supported)
            return;
        _answer = line => new DockerResult(0, line.StartsWith("run --detach") ? "container-1" : Created, "");
        var host = NewHost();

        var terminal = await host.StartLoginAsync("pty-1", "claude", CancellationToken.None);

        var run = Assert.Single(_docker, line => line.StartsWith("run --detach"));
        Assert.Contains("--cap-drop ALL --security-opt no-new-privileges", run);
        Assert.Contains("--network sidehub-sandbox", run);
        Assert.Equal(3, run.Split("--mount ").Length);
        // The parent of the folder Claude Code writes in: it puts a lock there, that every sandbox must see
        Assert.Contains($"source={Path.Combine(_root.FullName, "sandboxes", "logins", "claude")},target=/sidehub-sandbox-login ", run);
        Assert.Contains("--env CLAUDE_SECURESTORAGE_CONFIG_DIR=/sidehub-sandbox-login/credentials ", run);
        Assert.Contains($"source={Path.Combine(_root.FullName, "sandboxes", "agent-1", "claude")},target={SandboxImage.Home}", run);
        Assert.DoesNotContain(_docker, line => line.Contains("privileged ") || line.Contains("docker.sock") || line.Contains("--network host"));
        Assert.DoesNotContain("--user 0", run);
        // Closed to the machine before anything runs in it
        Assert.Contains(_docker, line => line.Contains("--network container:container-1") && line.Contains("--entrypoint nft"));
        Assert.Contains("container-1", terminal.Arguments);
        // The container lives as long as the agent holds it, and its CLI never waits for an answer nobody gives
        Assert.StartsWith("exec --interactive container-1", Assert.Single(_held));
        Assert.Contains("\"defaultMode\":\"acceptEdits\"",
            File.ReadAllText(Path.Combine(_root.FullName, "sandboxes", "agent-1", "claude", ".claude", "settings.json")));

        await host.StopAllAsync();

        Assert.Empty(_held);
        Assert.Contains("rm --force container-1", _docker);
    }

    [Fact]
    public async Task One_login_is_seen_by_every_agent_of_the_machine_which_keep_their_own_settings()
    {
        if (!Supported)
            return;
        _answer = line => new DockerResult(0, line.StartsWith("run --detach") ? "container-1" : Created, "");
        var (first, second) = (NewHost("agent-1"), NewHost("agent-2"));
        await second.RefreshStateAsync(askAgain: false, CancellationToken.None);
        Assert.Empty(second.State!.Connected);
        Assert.False(second.LoginMoved);

        await first.StartLoginAsync("pty-1", "claude", CancellationToken.None);
        LogIn();

        Assert.True(second.LoginMoved);
        Assert.True(await second.RefreshStateAsync(askAgain: true, CancellationToken.None));
        Assert.Equal(["claude"], second.State.Connected);
        Assert.False(second.LoginMoved);
        await second.StartLoginAsync("pty-2", "claude", CancellationToken.None);
        Assert.All(["agent-1", "agent-2"], agent =>
            Assert.True(File.Exists(Path.Combine(_root.FullName, "sandboxes", agent, "claude", ".claude", "settings.json"))));
    }

    [Fact]
    public async Task A_sandbox_whose_network_cannot_be_closed_is_removed_and_refused()
    {
        if (!Supported)
            return;
        _answer = line => line.StartsWith("run --detach") ? new DockerResult(0, "container-1", "")
            : line.Contains("--entrypoint nft") ? new DockerResult(1, "", "nft: not permitted")
            : new DockerResult(0, Created, "");
        var host = NewHost();

        var refused = await Assert.ThrowsAsync<SandboxRefusedException>(() => host.StartLoginAsync("pty-1", "claude", CancellationToken.None));

        Assert.Equal(SandboxRefusals.NetworkFailed, refused.Reason);
        Assert.Equal("rm --force container-1", _docker[^1]);
        Assert.Null(host.Current("pty-1"));
        Assert.Empty(_held);
    }

    [Fact]
    public void The_network_rules_close_the_machine_but_not_SideHub_nor_the_name_servers()
    {
        var rules = SandboxNetwork.Rules([IPAddress.Parse("203.0.113.7"), IPAddress.IPv6Loopback], [IPAddress.Parse("192.168.1.1")],
            [new IPEndPoint(IPAddress.Parse("10.0.0.5"), 5000)]);

        Assert.Contains("203.0.113.7", rules);
        Assert.Contains("169.254.0.0/16", rules);
        Assert.Contains("meta nfproto ipv6 reject", rules);
        Assert.True(rules.IndexOf("ip daddr 192.168.1.1 meta l4proto { tcp, udp } th dport 53 accept", StringComparison.Ordinal)
            < rules.IndexOf("ip daddr @blocked4 reject", StringComparison.Ordinal));
        Assert.Contains("ip daddr 10.0.0.5 tcp dport 5000 accept", rules);
        Assert.Equal([IPAddress.Parse("1.1.1.1")],
            SandboxNetwork.ParseNameServers("# nameserver 9.9.9.9\nnameserver 127.0.0.53\nnameserver 1.1.1.1\noptions edns0"));
    }

    [Fact]
    public void Its_terminal_gets_the_variables_of_SideHub_without_those_of_the_machine()
    {
        var environment = SandboxEnvironment.For(new Dictionary<string, string>
        {
            ["PATH"] = "/root/bin", ["SIDEHUB_TASK_ID"] = "t-1", ["SIDEHUB_PTY_NOTIFY_FIFO"] = "/tmp/fifo", ["DOCKER_HOST"] = "tcp://elsewhere",
            [QueueWorktree.RepositoryVariable] = "/root/repo", ["STRIPE_KEY"] = "secret",
        }, "/work");

        Assert.Equal("t-1", environment["SIDEHUB_TASK_ID"]);
        Assert.Equal("secret", environment["STRIPE_KEY"]);
        Assert.Equal(SandboxEnvironment.FifoPath, environment["SIDEHUB_PTY_NOTIFY_FIFO"]);
        Assert.False(environment.ContainsKey("PATH") || environment.ContainsKey("DOCKER_HOST") || environment.ContainsKey(QueueWorktree.RepositoryVariable));
    }

    [Fact]
    public void A_file_of_a_sandbox_that_is_a_link_is_never_read()
    {
        if (!Supported)
            return;
        var secret = Path.Combine(_root.FullName, "secret");
        File.WriteAllText(secret, "of the machine");
        var home = Directory.CreateDirectory(Path.Combine(_root.FullName, "home")).FullName;
        File.WriteAllText(Path.Combine(home, "plain.jsonl"), "ok");
        File.CreateSymbolicLink(Path.Combine(home, "link.jsonl"), secret);

        using (var file = SandboxFiles.OpenRead(Path.Combine(home, "plain.jsonl"), home))
            Assert.Equal(2, file.Length);
        Assert.ThrowsAny<Exception>(() => SandboxFiles.OpenRead(Path.Combine(home, "link.jsonl"), home));
        // Elsewhere, a transcript is read as before
        using var elsewhere = SandboxFiles.OpenRead(Path.Combine(home, "link.jsonl"), Path.Combine(_root.FullName, "other"));
        Assert.Equal("of the machine".Length, elsewhere.Length);
    }
}

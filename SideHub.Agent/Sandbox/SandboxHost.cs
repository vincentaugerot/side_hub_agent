using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SideHub.Agent.Sandbox;

/// <summary>What <c>pty.start</c> asks for: the CLI the sandbox is for, or the terminal its login is done in.</summary>
public sealed record SandboxRequest(string Cli, bool Login);

/// <summary>Whether this machine can start a sandbox, and the CLIs logged in there (<c>agent.connected.sandbox</c>).</summary>
/// <param name="Reason">One of <see cref="SandboxRefusals"/> when it cannot.</param>
public sealed record SandboxState(bool Available, string? Reason, IReadOnlyList<string> Connected)
{
    public bool SameAs(SandboxState? other) =>
        other is not null && Available == other.Available && Reason == other.Reason && Connected.SequenceEqual(other.Connected);
}

/// <summary>Why a sandbox is not started. It never becomes a normal launch.</summary>
public static class SandboxRefusals
{
    public const string UnsupportedOs = "unsupported-os";
    public const string DockerMissing = "docker-missing";
    public const string DockerStopped = "docker-stopped";
    /// <summary>The agent's user may not use docker.</summary>
    public const string DockerDenied = "docker-denied";
    public const string UnsupportedCli = "cli-unsupported";
    /// <summary>Nobody logged the CLI in in the sandbox yet, or its login is gone.</summary>
    public const string NotConnected = "not-connected";
    public const string ImageFailed = "image-failed";
    /// <summary>The container could not be closed to the machine and its network.</summary>
    public const string NetworkFailed = "network-failed";
    /// <summary>The queue's worktree, which the clone is made from, cannot be used.</summary>
    public const string RepositoryFailed = "repository-failed";
    public const string StartFailed = "start-failed";
    /// <summary>A terminal of this id runs on the machine itself.</summary>
    public const string NotASandbox = "not-a-sandbox";
}

public sealed class SandboxRefusedException(string reason, string? detail = null) : Exception(detail ?? reason)
{
    public string Reason => reason;
    public string? Detail => detail;
}

/// <summary>A sandbox that runs: its container, named after its terminal.</summary>
public sealed record SandboxRun(string PtySessionId, string ContainerId, bool Login);

/// <summary>What the PTY runs instead of a shell of the machine: the docker client, attached to one in the container.</summary>
public sealed record SandboxTerminal(
    SandboxRun Run, string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// The sandboxes of an agent (Linux, Claude Code): one container per terminal, that sees a clone of the queue's work and
/// the CLI's own home, and nothing else of the machine but the login all its sandboxes share. The clone stands alone, never a worktree: writing in a worktree's
/// main repository lets a session have the machine run a hook. Its commits come back through a throwaway container
/// (<see cref="BringBackAsync"/>), so git of the machine never runs in what the session wrote.
/// </summary>
public sealed class SandboxHost
{
    public const string Claude = "claude";
    private const string AgentLabel = "sidehub.sandbox.agent";
    /// <summary>
    /// The container ends with the agent, even a killed one (<c>sidehub-agent stop</c>): its main process reads a pipe the
    /// agent keeps open through a <c>docker exec</c>, whose input closes with the agent. Both outlive the hang-up the
    /// session's processes get at the end.
    /// </summary>
    private const string MainProcess = "trap '' HUP TERM; mkfifo /tmp/.sidehub-agent && read -r _ < /tmp/.sidehub-agent";
    private const string Lifeline = "trap '' HUP TERM; until [ -p /tmp/.sidehub-agent ]; do sleep 0.05; done; exec cat > /tmp/.sidehub-agent";
    /// <summary>Where the clone is in the containers that read it. Not a path of this machine.</summary>
    private const string ReadPath = "/sidehub-sandbox-clone";
    /// <summary>Where the login of the CLI is in the containers.</summary>
    private const string LoginPath = "/sidehub-sandbox-login";
    /// <summary>
    /// The folder of the login, in the one that is mounted: Claude Code puts the lock of its writes beside it
    /// (<c>credentials.lock</c>), and the sandboxes of two agents must see each other's.
    /// </summary>
    private const string LoginFolder = "credentials";
    /// <summary>
    /// Has Claude Code keep its login, and nothing else, out of its home. A link to a shared file does not: its first
    /// renewal replaces the link by a file.
    /// </summary>
    private const string LoginVariable = "CLAUDE_SECURESTORAGE_CONFIG_DIR";
    /// <summary>Where the images pasted in the terminal are, for its CLI to read them.</summary>
    public const string ImagesDirectory = "/tmp/sidehub-images";
    /// <summary>The container's user when the agent is root: no account of the machine has it.</summary>
    private const uint SandboxUser = 10001;

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan KeepUnfinished = TimeSpan.FromDays(7);

    private readonly string _agentKey;
    private readonly Action<string> _log;
    private readonly DockerRunner _docker;
    private readonly Func<IReadOnlyList<string>, IDisposable?> _hold;
    private readonly QueueWorktree _worktree;
    private readonly Func<string> _apiUrl;
    private readonly string _logins;
    private readonly uint _user = SandboxUser;
    private readonly uint _group = SandboxUser;
    private readonly bool _root = true;
    private readonly SandboxImage _image;
    private readonly ConcurrentDictionary<string, SandboxRun> _running = new();
    /// <summary>By container: what keeps it open, gone with this process however it ends.</summary>
    private readonly ConcurrentDictionary<string, IDisposable> _lifelines = new();
    /// <summary>One start or end at a time for a terminal's clone.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessions = new();
    private readonly SemaphoreSlim _startup = new(1, 1);
    private bool _cleaned;
    private bool _loginSeen;

    public SandboxHost(string agentKey, QueueWorktree worktree, Func<string> apiUrl, Action<string> log, DockerRunner? docker = null,
        string? programs = null, string? baseDirectory = null, Func<IReadOnlyList<string>, IDisposable?>? hold = null)
    {
        _agentKey = agentKey;
        _worktree = worktree;
        _apiUrl = apiUrl;
        _log = log;
        _docker = docker ?? Docker.RunAsync;
        _hold = hold ?? Docker.Hold;
        if (OperatingSystem.IsLinux() && geteuid() is var user and not 0)
            (_user, _group, _root) = (user, getegid(), false);
        _image = new SandboxImage(_docker, log, _user, programs);
        var all = baseDirectory ?? SandboxFiles.BaseDirectory;
        Root = Path.Combine(all, agentKey);
        _logins = Path.Combine(all, "logins");
    }

    private string Root { get; }
    /// <summary>The login of a CLI, the same for every agent of this machine: its user logs in once.</summary>
    private string Login(string cli) => Path.Combine(_logins, cli);
    private string Home(string cli) => Path.Combine(Root, cli);
    private string Session(string ptySessionId) => Path.Combine(Root, "sessions", ptySessionId);
    private string Clone(string ptySessionId) => Path.Combine(Session(ptySessionId), "repo");
    /// <summary>There from the start of a session until it is over and its commits are back.</summary>
    private string Pending(string ptySessionId) => Path.Combine(Session(ptySessionId), "pending");

    /// <summary>Where the sandboxed Claude Code writes its conversations.</summary>
    public string ClaudeProjects => Path.Combine(Home(Claude), ".claude", "projects");

    public SandboxState? State { get; private set; }

    public SandboxRun? Current(string ptySessionId) => _running.GetValueOrDefault(ptySessionId);

    /// <summary>
    /// The terminal ran in a sandbox before (an agent restart cut it, a tab is opened on it again): it only ever starts in
    /// one, even asked without. Its folder stays once its clone is gone, for this.
    /// </summary>
    public bool Knows(string ptySessionId) =>
        NotifyFifo.IsValidPtySessionId(ptySessionId) && Directory.Exists(Session(ptySessionId));

    /// <summary>Whether a sandbox can start here now; returns whether that changed since the last time.</summary>
    /// <param name="askAgain">Asks a CLI known to be logged in whether it still is: not on every tick of a timer, it takes
    /// a container.</param>
    public async Task<bool> RefreshStateAsync(bool askAgain, CancellationToken ct)
    {
        _loginSeen = HasLogin;
        var problem = await DockerProblemAsync(ct);
        var connected = problem is null && HasLogin
            && (!askAgain && State?.Connected.Contains(Claude) == true || !await _image.ExistsAsync(ct) || await IsConnectedAsync(ct));
        var state = new SandboxState(problem is null, problem?.Reason, connected ? [Claude] : []);
        if (state.SameAs(State))
            return false;
        State = state;
        _log($"Sandbox: {(state.Available ? "available" : $"not available ({state.Reason})")}{(connected ? ", claude logged in" : "")}");
        return true;
    }

    private async Task<SandboxRefusedException?> DockerProblemAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return new SandboxRefusedException(SandboxRefusals.UnsupportedOs);
        var version = await _docker(["version", "--format", "{{.Server.Version}}"], Quick, null, ct);
        if (version.Succeeded)
            return null;
        return version.ExitCode == 127 ? new SandboxRefusedException(SandboxRefusals.DockerMissing)
            : version.Error.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
                ? new SandboxRefusedException(SandboxRefusals.DockerDenied)
                : new SandboxRefusedException(SandboxRefusals.DockerStopped, version.Problem);
    }

    /// <summary>Whether its login file is there, never what it holds: without one, no image is needed to answer.</summary>
    private bool HasLogin => File.Exists(Path.Combine(Login(Claude), LoginFolder, ".credentials.json"));

    /// <summary>The login came or went since the last <see cref="RefreshStateAsync"/>, from any agent of this machine.</summary>
    public bool LoginMoved => HasLogin != _loginSeen;

    /// <summary>Asked to Claude Code itself, in a container without network.</summary>
    private async Task<bool> IsConnectedAsync(CancellationToken ct)
    {
        var status = await _docker(
            ["run", "--rm", "--network", "none", .. Confinement(), .. ClaudeHome(), _image.Tag, "claude", "auth", "status"],
            TimeSpan.FromSeconds(20), null, ct);
        return status.Succeeded;
    }

    /// <summary>The home of Claude Code and its login, for a container that runs it.</summary>
    private string[] ClaudeHome() =>
        ["--mount", Mount(Home(Claude), SandboxImage.Home), "--mount", Mount(Login(Claude), LoginPath),
         "--env", $"HOME={SandboxImage.Home}", "--env", $"{LoginVariable}={LoginPath}/{LoginFolder}"];

    /// <summary>The terminal the user logs Claude Code in: its real login, that the next sandboxes of this machine will have.</summary>
    /// <exception cref="SandboxRefusedException">It could not be made ready; nothing is left behind.</exception>
    public async Task<SandboxTerminal> StartLoginAsync(string ptySessionId, string cli, CancellationToken ct)
    {
        var docker = await PrepareAsync(cli, ct);
        var run = await StartContainerAsync(ptySessionId, login: true, SandboxImage.Home, mounts: [], ct);
        return Terminal(docker, run, SandboxImage.Home, new Dictionary<string, string>(),
            ["bash", "-c", "claude auth login && printf '\\n\\033[32mSandbox: Claude Code is logged in.\\033[0m\\n'"]);
    }

    /// <summary>The terminal of a task, in a clone of the queue's work.</summary>
    /// <param name="environment">What a normal terminal would get.</param>
    /// <param name="fifoPath">The terminal's FIFO on this machine, already there.</param>
    /// <param name="writeSkill">Writes the SideHub skill in the new clone, before any session has it.</param>
    /// <inheritdoc cref="StartLoginAsync"/>
    public async Task<SandboxTerminal> StartAsync(string ptySessionId, string cli, PreparedWorktree worktree,
        IReadOnlyDictionary<string, string> environment, string fifoPath, Func<string, Task> writeSkill, CancellationToken ct)
    {
        var docker = await PrepareAsync(cli, ct);
        if (!HasLogin || !await IsConnectedAsync(ct))
            throw new SandboxRefusedException(SandboxRefusals.NotConnected);
        if (!File.Exists(fifoPath))
            throw new SandboxRefusedException(SandboxRefusals.StartFailed, "the terminal's notification channel could not be created");
        // Its former container may be ending, and its clone about to go
        var session = _sessions.GetOrAdd(ptySessionId, _ => new SemaphoreSlim(1, 1));
        await session.WaitAsync(ct);
        try
        {
            await PrepareCloneAsync(ptySessionId, worktree, writeSkill, ct);
            await OwnAsync(fifoPath, ct);
            // Where the queue's worktree is on the machine: the conversation, the review and the CLI name the same folder.
            var run = await StartContainerAsync(ptySessionId, login: false, worktree.Path,
                [(Clone(ptySessionId), worktree.Path), (fifoPath, SandboxEnvironment.FifoPath)], ct);
            return Terminal(docker, run, worktree.Path, SandboxEnvironment.For(environment, worktree.Path), ["bash", "-i"]);
        }
        finally
        {
            session.Release();
        }
    }

    /// <summary>What both terminals need: docker, a CLI that is supported, the image, the home of the CLI, the network.</summary>
    private async Task<string> PrepareAsync(string cli, CancellationToken ct)
    {
        if (await DockerProblemAsync(ct) is { } problem)
            throw problem;
        if (cli != Claude)
            throw new SandboxRefusedException(SandboxRefusals.UnsupportedCli);
        await CleanLeftoversAsync(ct);
        if (await _image.EnsureAsync(ct) is { } unbuilt)
            throw new SandboxRefusedException(SandboxRefusals.ImageFailed, unbuilt);
        await PrepareHomeAsync(ct);
        await PrepareLoginAsync(ct);
        var network = await _docker(["network", "inspect", SandboxNetwork.Name], Quick, null, ct);
        if (!network.Succeeded)
        {
            var created = await _docker(["network", "create", "--driver", "bridge", "--label", $"{SandboxImage.Label}=network",
                "--opt", "com.docker.network.bridge.enable_icc=false", SandboxNetwork.Name], TimeSpan.FromSeconds(20), null, ct);
            // Another agent of this machine may have just created it.
            if (!created.Succeeded && !created.Error.Contains("already exists", StringComparison.Ordinal))
                throw new SandboxRefusedException(SandboxRefusals.NetworkFailed, created.Problem);
        }
        return Docker.Executable ?? "docker";
    }

    /// <summary>
    /// The home of the sandboxed Claude Code, made once and then left to it: past its welcome screens, and allowed to use
    /// its tools without asking, since nobody watches a queued task and the container is what bounds it. The mode is set
    /// too: an account may start in auto mode, which sets rules as wide as these aside.
    /// </summary>
    private async Task PrepareHomeAsync(CancellationToken ct)
    {
        var home = Home(Claude);
        if (Directory.Exists(home))
            return;
        PrivateFiles.CreateDirectory(Root);
        var draft = $"{home}.{Guid.NewGuid():N}";
        Directory.CreateDirectory(Path.Combine(draft, ".claude"));
        await File.WriteAllTextAsync(Path.Combine(draft, ".claude.json"), """{"hasCompletedOnboarding":true}""", ct);
        await File.WriteAllTextAsync(Path.Combine(draft, ".claude", "settings.json"),
            """{"permissions":{"defaultMode":"acceptEdits","allow":["Bash","Edit","Write","NotebookEdit","WebFetch","WebSearch"]}}""", ct);
        await OwnAsync(draft, ct);
        Directory.Move(draft, home);
    }

    /// <summary>The folder of the login, still without one.</summary>
    private async Task PrepareLoginAsync(CancellationToken ct)
    {
        var login = Login(Claude);
        if (Directory.Exists(login))
            return;
        PrivateFiles.CreateDirectory(_logins);
        var draft = $"{login}.{Guid.NewGuid():N}";
        Directory.CreateDirectory(Path.Combine(draft, LoginFolder));
        await OwnAsync(draft, ct);
        try
        {
            Directory.Move(draft, login);
        }
        catch (IOException) when (Directory.Exists(login))
        {
            // Another agent of this machine just made it.
            DeleteDirectory(draft);
        }
    }

    /// <summary>A clone of the queue's branch as it is now, or the one the terminal had before the agent restarted.</summary>
    private async Task PrepareCloneAsync(string ptySessionId, PreparedWorktree worktree, Func<string, Task> writeSkill, CancellationToken ct)
    {
        var clone = Clone(ptySessionId);
        PrivateFiles.CreateDirectory(Session(ptySessionId));
        if (!Directory.Exists(clone))
        {
            var draft = $"{clone}.{Guid.NewGuid():N}";
            // Never --local, whose hard links would let the session write in the machine's repository.
            var cloned = await GitCommand.RunAsync(worktree.Path, CloneTimeout,
                ["clone", "--quiet", "--no-local", "--no-tags", "--single-branch", "--template=", "--branch", worktree.Branch, worktree.Path, draft],
                ct: ct, environment: new Dictionary<string, string> { ["GIT_LFS_SKIP_SMUDGE"] = "1" });
            if (cloned is not { Succeeded: true })
            {
                DeleteDirectory(draft);
                throw new SandboxRefusedException(SandboxRefusals.RepositoryFailed,
                    QueueWorktree.FirstLine(cloned?.Error) ?? "git clone took too long");
            }
            await GitCommand.RunAsync(draft, Quick, ["remote", "remove", "origin"], ct: ct);
            foreach (var key in new[] { "user.name", "user.email" })
                if (await GitCommand.RunAsync(worktree.Path, Quick, ["config", key], ct: ct) is { Succeeded: true } value)
                    await GitCommand.RunAsync(draft, Quick, ["config", key, value.Output.Trim()], ct: ct);
            await writeSkill(draft);
            await OwnAsync(draft, ct);
            Directory.Move(draft, clone);
        }
        await File.WriteAllTextAsync(Pending(ptySessionId), "", ct);
    }

    private async Task<SandboxRun> StartContainerAsync(string ptySessionId, bool login, string folder,
        IReadOnlyList<(string Source, string Target)> mounts, CancellationToken ct)
    {
        var name = $"sidehub-sandbox-{ptySessionId}";
        await _docker(["rm", "--force", name], Quick, null, ct);
        var started = await _docker(
            ["run", "--detach", "--rm", "--init", "--name", name, "--hostname", "sandbox",
             "--label", $"{SandboxImage.Label}=session", "--label", $"{AgentLabel}={_agentKey}",
             .. Confinement(), "--pids-limit", "1024", "--memory", Memory(), "--memory-swap", Memory(),
             "--network", SandboxNetwork.Name, "--sysctl", "net.ipv6.conf.all.disable_ipv6=1",
             .. ClaudeHome(), .. mounts.SelectMany(m => new[] { "--mount", Mount(m.Source, m.Target) }),
             "--workdir", folder,
             "--entrypoint", "sh", _image.Tag, "-c", MainProcess],
            TimeSpan.FromSeconds(30), null, ct);
        if (!started.Succeeded)
            throw new SandboxRefusedException(SandboxRefusals.StartFailed, started.Problem);
        var run = new SandboxRun(ptySessionId, started.Output.Trim(), login);
        if (_hold(["exec", "--interactive", run.ContainerId, "sh", "-c", Lifeline]) is { } lifeline)
            _lifelines[run.ContainerId] = lifeline;
        try
        {
            var rules = SandboxNetwork.Rules(SandboxNetwork.OwnAddresses(), SandboxNetwork.NameServers(),
                await SandboxNetwork.SideHubAsync(_apiUrl(), ct));
            var closed = await _docker(
                ["run", "--rm", "--interactive", "--user", "0:0", "--cap-drop", "ALL", "--cap-add", "NET_ADMIN",
                 "--security-opt", "no-new-privileges", "--network", $"container:{run.ContainerId}",
                 "--entrypoint", "nft", _image.Tag, "-f", "-"],
                TimeSpan.FromSeconds(20), System.Text.Encoding.UTF8.GetBytes(rules), ct);
            if (!closed.Succeeded)
                throw new SandboxRefusedException(SandboxRefusals.NetworkFailed, closed.Problem);
            var ready = await _docker(["exec", run.ContainerId, "sh", "-c", "test -w \"$HOME\" && test -w ."], Quick, null, ct);
            if (!ready.Succeeded)
                throw new SandboxRefusedException(SandboxRefusals.StartFailed, "the container cannot write in the folders it was given");
        }
        catch
        {
            await _docker(["rm", "--force", run.ContainerId], Quick, null, CancellationToken.None);
            LetGo(run);
            throw;
        }
        _running[ptySessionId] = run;
        _log($"Sandbox {name} started");
        return run;
    }

    /// <summary>No right of any kind, whatever the container is for.</summary>
    private string[] Confinement() =>
        ["--user", $"{_user}:{_group}", "--cap-drop", "ALL", "--security-opt", "no-new-privileges"];

    private static string Mount(string source, string target) => $"type=bind,source={source},target={target}";

    /// <summary>Half of the machine's memory, 2 GB at least: a build of the project must fit, not take the machine down.</summary>
    private static string Memory() =>
        $"{Math.Max(2048, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2 / 1024 / 1024)}m";

    private static SandboxTerminal Terminal(string docker, SandboxRun run, string folder,
        Dictionary<string, string> environment, IReadOnlyList<string> command)
    {
        // By name only: a value (the terminal's token) on the command line could be read by any user of the machine.
        var names = environment.Keys.Concat(["TERM", "COLORTERM"]).SelectMany(name => new[] { "--env", name });
        var client = new Dictionary<string, string>(environment, StringComparer.Ordinal);
        foreach (var name in Docker.ClientVariables)
            if (System.Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                client[name] = value;
        // Without the detach keys, docker keeps Ctrl+P for itself.
        return new SandboxTerminal(run, docker,
            ["exec", "--interactive", "--tty", "--detach-keys", "ctrl-@,ctrl-_,ctrl-@", "--workdir", folder, .. names, run.ContainerId, .. command],
            client);
    }

    /// <summary>An image pasted in the terminal, put where its CLI can read it; its path there, null when it could not.</summary>
    public async Task<string?> PutImageAsync(string ptySessionId, string name, byte[] bytes, CancellationToken ct)
    {
        if (Current(ptySessionId) is not { } run)
            return null;
        var path = $"{ImagesDirectory}/{name}";
        var put = await _docker(["exec", "--interactive", run.ContainerId, "sh", "-c", "mkdir -p \"$(dirname \"$1\")\" && cat > \"$1\"", "sh", path],
            Quick, bytes, ct);
        return put.Succeeded ? path : null;
    }

    /// <summary>
    /// The commits of a sandbox, added to the queue's branch. Null when they are there (or when there was none), else why
    /// not: they are then kept, and tried again before the next task.
    /// </summary>
    public async Task<string?> BringBackAsync(string ptySessionId, CancellationToken ct)
    {
        if (!Knows(ptySessionId) || !Directory.Exists(Clone(ptySessionId)))
            return null;
        // git of the clone runs in a container that only reads it, without network: its configuration is the session's.
        var uploadPack = string.Join(' ', ReadClone(ptySessionId, interactive: true).Append("upload-pack").Prepend(Docker.Executable ?? "docker").Select(ShellQuote));
        return await _worktree.BringBackAsync(uploadPack, ReadPath, ptySessionId, ct);
    }

    /// <summary>The commits of every sandbox not over yet, before the next task starts from the queue's branch.</summary>
    public async Task BringBackAllAsync(CancellationToken ct)
    {
        foreach (var session in Sessions().Where(s => File.Exists(Pending(s))))
            if (await BringBackAsync(session, ct) is { } problem)
                _log($"Sandbox {session}: its commits are not in the queue's branch yet ({problem})");
    }

    private IEnumerable<string> Sessions()
    {
        var sessions = Path.Combine(Root, "sessions");
        return Directory.Exists(sessions) ? Directory.GetDirectories(sessions).Select(d => Path.GetFileName(d)!) : [];
    }

    private string[] ReadClone(string ptySessionId, bool interactive) =>
        ["run", "--rm", .. interactive ? new[] { "--interactive" } : [], "--network", "none", .. Confinement(),
         "--mount", Mount(Clone(ptySessionId), ReadPath) + ",readonly", "--workdir", ReadPath,
         "--entrypoint", "git", _image.Tag];

    /// <summary>
    /// The terminal is over: what still runs is told to end (a CLI writes its last usage), the container goes, and the
    /// clone with it once its commits are back and nothing uncommitted is left in it.
    /// </summary>
    /// <returns>Why the commits are not back; null when they are.</returns>
    public async Task<string?> EndAsync(SandboxRun run, CancellationToken ct)
    {
        await StopAsync(run, ct);
        if (run.Login)
            return null;
        var session = _sessions.GetOrAdd(run.PtySessionId, _ => new SemaphoreSlim(1, 1));
        await session.WaitAsync(ct);
        try
        {
            return await CloseCloneAsync(run, ct);
        }
        finally
        {
            session.Release();
        }
    }

    private async Task<string?> CloseCloneAsync(SandboxRun run, CancellationToken ct)
    {
        var problem = await BringBackAsync(run.PtySessionId, ct);
        if (problem is null && Current(run.PtySessionId) is null)
        {
            var status = await _docker([.. ReadClone(run.PtySessionId, interactive: false), "status", "--porcelain"], TimeSpan.FromSeconds(30), null, ct);
            File.Delete(Pending(run.PtySessionId));
            if (status.Succeeded && status.Output.Length == 0)
                DeleteDirectory(Clone(run.PtySessionId));
            else
                _log($"Sandbox {run.PtySessionId}: uncommitted work kept for {KeepUnfinished.TotalDays:0} days in {Clone(run.PtySessionId)}");
        }
        return problem;
    }

    private async Task StopAsync(SandboxRun run, CancellationToken ct)
    {
        await _docker(["exec", run.ContainerId, "sh", "-c",
            "kill -HUP -1; i=0; while pgrep -x claude > /dev/null && [ $i -lt 20 ]; do sleep 0.1; i=$((i+1)); done"], Quick, null, ct);
        var removed = await _docker(["rm", "--force", run.ContainerId], Quick, null, ct);
        LetGo(run);
        // Only this run: the terminal may already have another container.
        _running.TryRemove(new KeyValuePair<string, SandboxRun>(run.PtySessionId, run));
        _log($"Sandbox {run.PtySessionId} {(removed.Succeeded ? "removed" : $"not removed: {removed.Problem}")}");
    }

    private void LetGo(SandboxRun run)
    {
        if (_lifelines.TryRemove(run.ContainerId, out var lifeline))
            lifeline.Dispose();
    }

    /// <summary>The agent stops: no container outlives it. The clones stay, for their terminals to start again in.</summary>
    public Task StopAllAsync() => Task.WhenAll(_running.Values.Select(run => StopAsync(run, CancellationToken.None)));

    /// <summary>What an agent that was killed left: its containers (told by their label, never another one's), and the
    /// clones nobody came back to for a week.</summary>
    public async Task CleanLeftoversAsync(CancellationToken ct)
    {
        await _startup.WaitAsync(ct);
        try
        {
            if (_cleaned || !Directory.Exists(Root))
                return;
            var left = await _docker(["ps", "--all", "--quiet", "--no-trunc", "--filter", $"label={AgentLabel}={_agentKey}"], Quick, null, ct);
            foreach (var id in left.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (_running.Values.All(run => run.ContainerId != id))
                    await _docker(["rm", "--force", id], Quick, null, ct);
            foreach (var session in Sessions().ToList())
                if (Directory.Exists(Clone(session)) && DateTime.UtcNow - LastUsed(session) > KeepUnfinished
                    && await BringBackAsync(session, ct) is null)
                {
                    File.Delete(Pending(session));
                    DeleteDirectory(Clone(session));
                }
            _cleaned = left.Succeeded;
        }
        finally
        {
            _startup.Release();
        }
    }

    /// <summary>When the session started or ended, or git last wrote in its clone.</summary>
    private DateTime LastUsed(string ptySessionId)
    {
        var session = Directory.GetLastWriteTimeUtc(Session(ptySessionId));
        var git = Directory.GetLastWriteTimeUtc(Path.Combine(Clone(ptySessionId), ".git"));
        return git > session ? git : session;
    }

    private void DeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log($"{path} not deleted: {ex.Message}"); }
    }

    /// <summary>Gives a file or a folder of the agent to the container's user. Only before any session has it: later, a
    /// link in it could name a file of the machine.</summary>
    private async Task OwnAsync(string path, CancellationToken ct)
    {
        if (!_root)
            return;
        using var chown = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            ExecutableResolver.Resolve("chown") ?? throw new SandboxRefusedException(SandboxRefusals.StartFailed, "chown is missing"),
            ["-hR", $"{_user}:{_group}", path]) { WorkingDirectory = "/" });
        await chown!.WaitForExitAsync(ct);
        if (chown.ExitCode != 0)
            throw new SandboxRefusedException(SandboxRefusals.StartFailed, $"{path} could not be given to the sandbox");
    }

    internal static string ShellQuote(string value) => $"'{value.Replace("'", "'\\''")}'";

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern uint getegid();
}

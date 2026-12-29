using SideHub.Agent.Conversation;
using SideHub.Agent.Files;
using SideHub.Agent.Lsp;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SideHub.Agent.Models;
using SideHub.Agent.Outgoing;
using SideHub.Agent.Review;
using SideHub.Agent.Sandbox;
using SideHub.Agent.Testing;
using SideHub.Agent.Update;
using SideHub.Agent.Usage;

namespace SideHub.Agent;

public partial class WebSocketClient : IAsyncDisposable, IUpdateClient
{
    private readonly AgentConfig _config;
    private readonly CommandExecutor _executor;
    private readonly string _workingDirectory;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly string _displayName;
    private ClientWebSocket? _ws;
    private Timer? _heartbeatTimer;
    private Timer? _ptyReaperTimer;
    private string? _currentPtyShell;
    private DateTime _currentPtyStartedAt;
    private NodePtyExecutor? _ptyExecutor;
    // Multi-PTY: keyed by ptySessionId
    private readonly ConcurrentDictionary<string, PtySession> _ptySessions = new();
    private readonly ConcurrentDictionary<string, DateTime> _ptyLastActivity = new();
    // Last output of each PTY: a terminal still printing (a codex turn, a build) is busy for the updates
    private readonly ConcurrentDictionary<string, DateTime> _ptyLastOutput = new();
    private readonly ConcurrentDictionary<string, int> _ptyImageCounters = new();
    // The end of a run whose PTY exited while the backend was away (cli.limit, its CLI's answer, pty.exited), sent at
    // the next connection: the run then ends as it did, not as agent-lost. In memory: a restart of the agent loses it.
    private readonly List<object> _heldRunEnds = new();
    private const int MaxHeldRunEnds = 300;
    // Background tasks reading the CLI-session notification FIFO for each PTY.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _ptyFifoReaders = new();
    // Secret each PTY's notification lines must carry (NotifyFifo.SecretVariable), minted at spawn
    private readonly ConcurrentDictionary<string, string> _ptyNotifySecrets = new();
    // PTYs opened for a task (SIDEHUB_TASK_ID) that has not called `sidehub-cli task done` yet, with its id: they hold an update
    private readonly ConcurrentDictionary<string, string> _ptyOpenTasks = new();
    private readonly McpSecretsFiles _mcpSecretsFiles;
    private readonly RunAnswerFiles _runAnswers;
    // Real-path cwd of each PTY session, needed to locate Claude's project JSONL
    // for the ai-title watcher.
    private readonly ConcurrentDictionary<string, string> _ptyCwd = new();
    // Background file watchers waiting for Claude's "ai-title" line. Keyed by
    // "<ptySessionId>:<cliSessionId>" so multiple Claude runs in the same PTY
    // don't collide.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _claudeTitleWatchers = new();
    private const int MaxClaudeTitleWatchersPerPty = 16;
    // An ai-title line is a few hundred bytes; longer transcript lines (tool results, images) are skipped unbuffered.
    private const int MaxClaudeTitleLineBytes = 64 * 1024;
    // Last CLI session (and its title) seen in each PTY, re-reported after a backend reconnect
    // so every device can show the terminal as that conversation.
    private readonly ConcurrentDictionary<string, PtyCliSession> _ptyCliSessions = new();
    // What the CLI of each PTY is doing (working / waiting-input / idle), reported as pty.cli-state.
    private readonly CliStateTracker _cliStates = new();
    // The last answer of each PTY's CLI, for the phone's Reading mode (pty.cli-message).
    private readonly CliMessageTracker _cliMessages = new();
    /// <summary>PTYs someone looks at in Conversation mode (doc 69), with the token that stops following their transcript.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _conversationWatches = new();
    /// <summary>The conversation each watch of a PTY follows now: its tool images are served to the viewers (doc 70).</summary>
    private readonly ConcurrentDictionary<string, (CancellationToken Watch, ConversationFeed Feed)> _conversationFeeds = new();
    // Reads a CLI session's last answer, per provider (claude, codex).
    private readonly Dictionary<string, ICliSessionUsageHarvester> _lastMessageReaders = new();
    // The secrets of each PTY (its env and which keys are secrets): masked in what is sent from its transcript too.
    private readonly ConcurrentDictionary<string, (Dictionary<string, string>? Env, List<string>? Keys)> _ptySecrets = new();
    // Codex launches still looking for their rollout (→ cwd), and the rollouts already tied to a launch.
    private readonly ConcurrentDictionary<object, string> _pendingCodexLaunches = new();
    private readonly ConcurrentDictionary<string, byte> _announcedCodexRollouts = new();
    // The CLI launched in each PTY whose session is not known yet (codex until its first message), re-reported after a
    // backend reconnect (pty.cli-launched).
    private readonly ConcurrentDictionary<string, string> _ptyCliLaunches = new();
    // The codex sessions whose rollout tells their state (CodexTurnState), per PTY: their notify is not used meanwhile.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _codexTurnWatches = new();
    private readonly CodexRolloutHarvester? _codexRollouts;
    private readonly AntigravityTranscriptHarvester? _antigravity;
    // The last usage limit reported for each PTY's CLI (cli.limit), so a repeated one is not sent again.
    private readonly ConcurrentDictionary<string, CliLimitReport> _cliLimits = new();
    private sealed record PtyCliSession(string Provider, string CliSessionId, string? Title = null);

    /// <summary>Folder of the working directory where terminal image attachments are saved.</summary>
    private const string AttachmentsDirectory = ".sidehub-images";
    /// <summary>Set by SideHub on a terminal opened for a task (task queue, or a tab opened from the task).</summary>
    private const string TaskIdVariable = "SIDEHUB_TASK_ID";

    // PTY sessions driven by the backend (workflow steps, scheduled prompts, runs) run
    // unattended and often produce no input for long stretches. The backend owns their
    // timeout, so the idle reaper must leave them alone.
    private static readonly string[] BackendManagedPtyPrefixes = ["workflow-", "scheduler-", "run-"];
    // Tail of the in-flight work per PTY session (key "" = legacy single PTY). Only the
    // receive loop reads/writes the tail, so messages for one session stay ordered even
    // when pty.start runs off the loop.
    private readonly ConcurrentDictionary<string, Task> _ptyPendingWork = new();
    // ClientWebSocket forbids concurrent SendAsync calls; handlers, PTY output callbacks
    // and the heartbeat timer all send, so serialize them.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly PendingFileWrites _pendingFileWrites = new();
    // Token usage of backend-launched runs (run-* PTYs), reported as run.usage (and the answer of question runs).
    private readonly RunUsageCollector _usageCollector;
    // Where question runs read the repository, away from the developer's working copy.
    private readonly QuestionCheckout _questionCheckout;
    // What the works the backend asked to review changed (review.changes), and their diffs on demand.
    private readonly WorkReviewTracker _reviews;
    // The images the CLI of a run of tests saw (run.captures), kept when the run ends and read on demand (doc 73).
    private readonly TestRunCaptures _testCaptures;
    // The runs of tests going on, by PTY: what is needed to read their images once the PTY is gone.
    private readonly ConcurrentDictionary<string, TestRun> _testRuns = new();
    // The application a local test execution plays, started on this machine and kept from one of its runs to the next.
    private readonly TestAppHost _testApp;
    /// <summary>The language servers of the code explorer (lot 4), started on demand, stopped after 15 min idle.</summary>
    private readonly LspManager _lsp;
    // Where peer review runs read the end of the reviewed round, one disposable worktree per run.
    private readonly PeerReviewCheckout _peerReviews;
    // Where the tasks of the queue run (doc 71), out of the folder the user works in.
    private readonly QueueWorktree _queueWorktree;
    // The tasks launched in a container of this machine instead of a shell of its own.
    private readonly SandboxHost _sandboxes;
    private readonly TaskWorktrees _taskWorktrees;
    /// <summary>The runs working in a task's worktree, by PTY: released when they end (their branch is freed).</summary>
    private readonly ConcurrentDictionary<string, (string Path, string? RunId)> _ptyTaskWorktrees = new();
    // The commits of the agent's branch not pushed yet (git.outgoing), and the push confirmed from SideHub.
    private readonly OutgoingCommitsReporter _outgoing;
    // Where the default branch is on origin (git.default-branch): the repository card is refreshed from it.
    private readonly DefaultBranchTipReporter _defaultBranchTip;
    private readonly PtyGitPlaces _gitPlaces;
    // Token usage of the CLI sessions started in terminals, reported as cli-session.usage.
    private readonly CliSessionUsageCollector _cliSessionUsage;
    private Timer? _cliSessionUsageTimer;
    // agent.connected.supervised as last sent: `service install --all` restarts no agent, so it is checked again
    private Timer? _rebootCheckTimer;
    private Timer? _sandboxCheckTimer;
    private Timer? _sandboxLoginTimer;
    private bool? _reportedSupervised;
    private static readonly TimeSpan RebootCheckInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SandboxLoginInterval = TimeSpan.FromSeconds(5);
    // Agent-owned 0700 folder holding the notification FIFOs (see NotifyFifo).
    private readonly string _fifoDirectory;
    private readonly string _fifoAgentKey;

    private const int MinReconnectDelayMs = 1000;
    private const int MaxReconnectDelayMs = 30000;
    private const double BackoffMultiplier = 1.5;
    private const int HeartbeatIntervalMs = 15000;
    private const int MaxMissedHeartbeatAcks = 3;
    private const int StableConnectionThresholdMs = 60000; // 60s before resetting backoff
    private const int MaxWebSocketMessageSize = 50 * 1024 * 1024; // 50 MB

    private int _missedHeartbeatAcks;
    // Ticks of the heartbeat compared on both clocks: a gap on the wall clock only is a sleep of the machine
    private SleepWatch? _sleepWatch;
    /// <summary>When the machine last woke up from a sleep the agent noticed, sent in agent.connected; null when never.</summary>
    private DateTime? _resumedFromSleepAt;
    private DateTime _connectedAt;
    /// <summary>
    /// How long one connection attempt may take. Without it, a TCP connection that opens while the TLS or HTTP handshake
    /// is never answered (a proxy cut half way) keeps <c>ConnectAsync</c> waiting for ever: the process lives, the agent
    /// stays offline until someone restarts it.
    /// </summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Since when this agent has been trying to reach SideHub; null while connected.</summary>
    private DateTime? _connectingSince;
    /// <summary>Connected at least once since the process started: later failures are outages, not a broken install.</summary>
    private bool _everConnected;
    private readonly DiagnosticReporter? _diagnostics;
    // Shared by the agents of this process; null when the agent runs without one (tests)
    private readonly UpdateCoordinator? _updates;

    /// <summary>The agents running in this process.</summary>
    private static readonly ConcurrentDictionary<WebSocketClient, byte> Clients = new();

    /// <summary>A terminal with input or output more recent than this keeps an update waiting.</summary>
    public static readonly TimeSpan TerminalActivityWindow = TimeSpan.FromMinutes(10);

    /// <param name="runDirectory">The agent's .sidehub/run directory; defaults to the working directory's.</param>
    public WebSocketClient(AgentConfig config, CommandExecutor executor, string workingDirectory, string? displayName = null, string? runDirectory = null,
        UpdateCoordinator? updates = null)
    {
        _config = config;
        _executor = executor;
        _workingDirectory = workingDirectory;
        _displayName = displayName ?? config.GetDisplayName();
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };
        Clients[this] = 0;
        EnsureCliWrappersExecutable();
        _fifoAgentKey = config.AgentId ?? "default";
        _queueWorktree = new QueueWorktree(_fifoAgentKey, Log);
        _sandboxes = new SandboxHost(_fifoAgentKey, _queueWorktree, () => DeriveApiUrl(_config.SidehubUrl!), Log);

        var harvesters = new Dictionary<string, IUsageHarvester>();
        var sessionHarvesters = new Dictionary<string, ICliSessionUsageHarvester>();
        if (ClaudeProjectPaths.ProjectsRoot() is { } claudeProjects)
        {
            var claude = new ClaudeTranscriptHarvester(claudeProjects, _sandboxes.ClaudeProjects);
            harvesters["claude"] = claude;
            sessionHarvesters["claude"] = claude;
        }
        if (CodexRolloutHarvester.SessionsRoot() is { } codexSessions)
        {
            harvesters["codex"] = _codexRollouts = new CodexRolloutHarvester(codexSessions);
            sessionHarvesters["codex"] = _codexRollouts;
        }
        if (AntigravityTranscriptHarvester.Root() is { } antigravityRoot)
        {
            harvesters["agy"] = _antigravity = new AntigravityTranscriptHarvester(antigravityRoot);
            sessionHarvesters["agy"] = _antigravity;
        }
        if (CopilotSessionHarvester.Root() is { } copilotRoot)
        {
            var copilot = new CopilotSessionHarvester(copilotRoot);
            harvesters["copilot"] = copilot;
            sessionHarvesters["copilot"] = copilot;
        }
        // Several agents can share a run directory: keep each agent's pending reports apart,
        // the backend only accepts a run's usage from the agent it was launched on.
        var runDir = runDirectory ?? Path.Combine(workingDirectory, ".sidehub", "run");
        var pendingDirectory = Path.Combine(runDir, "pending-usage", config.AgentId ?? "default");
        _fifoDirectory = Path.Combine(runDir, "fifo", _fifoAgentKey);
        _runAnswers = new RunAnswerFiles(Path.Combine(runDir, "answers", _fifoAgentKey));
        // No PTY outlives the agent: the secrets files a crash left behind are deleted now.
        _mcpSecretsFiles = McpSecretsFiles.ForAgent(_fifoAgentKey);
        if (!_mcpSecretsFiles.DeleteAll())
            Log($"Could not delete the leftover MCP secrets files in {_mcpSecretsFiles.Directory}");
        _usageCollector = new RunUsageCollector(harvesters, new PendingUsageStore(pendingDirectory), TrySendAsync,
            new PendingRunAnswerStore(Path.Combine(pendingDirectory, "answers")), TrySendAsync, Log);
        _questionCheckout = new QuestionCheckout(_fifoAgentKey, Log);
        _reviews = new WorkReviewTracker(Path.Combine(runDir, "reviews"), _fifoAgentKey,
            new PendingReviewChangesStore(Path.Combine(pendingDirectory, "reviews")), TrySendAsync,
            _usageCollector.ReadFinalMessage, Log, ReadSeenImages, workingDirectory);
        _testCaptures = new TestRunCaptures(Path.Combine(runDir, "tests"),
            new PendingRunCapturesStore(Path.Combine(pendingDirectory, "captures")), TrySendAsync, ReadSeenImages, Log);
        _peerReviews = new PeerReviewCheckout(_fifoAgentKey, _reviews, Log);
        _taskWorktrees = new TaskWorktrees(_fifoAgentKey, Log);
        // The queue's work is pushed from its worktree once there is one; before, from the agent's folder.
        _outgoing = new OutgoingCommitsReporter(
            () => _queueWorktree.Exists ? (_queueWorktree.Path, true) : (workingDirectory, false), TrySendAsync, Log,
            ct => _queueWorktree.FollowFolderUpstreamAsync(workingDirectory, ct),
            ct => _queueWorktree.CatchUpFolderAsync(workingDirectory, ct));
        // And played from there by a local test execution, as it is: no fetch, no setup.
        _testApp = new TestAppHost(workingDirectory,
            () => _queueWorktree.Exists ? (_queueWorktree.Path, true) : (workingDirectory, false),
            Path.Combine(runDir, "tests"), HasLiveTestTerminal, Log);
        _lsp = new LspManager(
            async (pty, ct) => (await FilesPlaceAsync(pty, ct))?.Directory,
            LspManager.ProcessStarter(FilesMask, Log),
            (session, json) => TrySendAsync(new LspMessage { LspSessionId = session, Data = json }, CancellationToken.None),
            (session, reason) => TrySendAsync(new LspClosedMessage { LspSessionId = session, Reason = reason }, CancellationToken.None),
            Log);
        _defaultBranchTip = new DefaultBranchTipReporter(workingDirectory, ReadDefaultBranchAsync, TrySendAsync, Log);
        // Where each terminal works (branch, worktree), read in the folder it was started in
        _gitPlaces = new PtyGitPlaces(() => _ptyCwd.Where(entry => _ptySessions.ContainsKey(entry.Key)), TrySendAsync, Log);
        foreach (var (provider, harvester) in sessionHarvesters)
            _lastMessageReaders[provider] = harvester;
        _cliSessionUsage = new CliSessionUsageCollector(
            sessionHarvesters, new PendingCliSessionUsageStore(Path.Combine(pendingDirectory, "cli-sessions")), TrySendAsync, Log);
        _diagnostics = DiagnosticReporter.ForConfig(config, Log);
        _updates = updates;
        _updates?.Attach(this);
    }

    private void Log(string message) => Console.WriteLine($"[{_displayName}] {message}");

    /// <summary>Mask sensitive query-string values (token, key, secret) and drop any user:password in URLs for safe logging.</summary>
    public static string MaskUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var left = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
            if (string.IsNullOrEmpty(uri.Query) || uri.Query == "?") return left;
            var qs = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var sensitiveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "token", "key", "secret", "apikey", "api_key" };
            foreach (var key in qs.AllKeys)
            {
                if (key != null && sensitiveKeys.Contains(key))
                {
                    var val = qs[key] ?? "";
                    qs[key] = val.Length > 4 ? val[..4] + "***" : "***";
                }
            }
            return $"{left}?{qs}";
        }
        catch
        {
            return "***masked-url***";
        }
    }

    /// <summary>Derive HTTP API URL from WebSocket URL (wss://host/ws/agent → https://host).</summary>
    internal static string DeriveApiUrl(string wsUrl)
    {
        var uri = new Uri(wsUrl);
        var scheme = uri.Scheme == "wss" ? "https" : "http";
        return $"{scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}";
    }

    /// <summary>Build the environment dict injected into a PTY shell:
    /// SideHub CLI env vars + sidehub-agent dir prepended to PATH so `sidehub-cli`
    /// (and the SideHub skill files) are available inside the terminal.
    /// Also prepends the cli-wrappers dir so `claude` resolves to our wrapper that
    /// pre-mints a session UUID, and exposes SIDEHUB_PTY_NOTIFY_FIFO so the
    /// wrapper can post back the session id.</summary>
    private Dictionary<string, string> BuildTerminalEnvironment(
        string ptySessionId, IReadOnlyDictionary<string, string>? additionalEnv = null, IReadOnlyCollection<string>? secretKeys = null,
        IReadOnlyList<PtyMcpServer>? mcpServers = null)
    {
        // Windows: with the registry PATH, so a tool installed since the daemon started is found (WindowsPath).
        var currentPath = WindowsPath.WithRegistry(Environment.GetEnvironmentVariable("PATH") ?? "");
        // The folder the agent actually runs from (sidehub-cli ships next to it), not a hard-coded install path.
        var agentLibDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var wrappersDir = Path.Combine(agentLibDir, "cli-wrappers");

        var trusted = new[] { wrappersDir, agentLibDir }.Where(IsTrustedForPath).ToList();
        var existing = currentPath.Split(Path.PathSeparator).Select(Path.TrimEndingDirectorySeparator).ToHashSet();
        var prepended = trusted.Where(dir => !existing.Contains(dir)).ToList();
        var fullPath = prepended.Count > 0
            ? string.Join(Path.PathSeparator, prepended) + Path.PathSeparator + currentPath
            : currentPath;

        var env = new Dictionary<string, string>
        {
            ["SIDEHUB_PTY_SESSION_ID"] = ptySessionId,
            ["SIDEHUB_PTY_NOTIFY_FIFO"] = GetFifoPath(ptySessionId),
            [NotifyFifo.SecretVariable] = _ptyNotifySecrets.GetOrAdd(ptySessionId, _ => NotifyFifo.NewSecret()),
            ["PATH"] = fullPath,
            ["SIDEHUB_API_URL"] = DeriveApiUrl(_config.SidehubUrl!),
            ["SIDEHUB_WORKSPACE_ID"] = _config.WorkspaceId!,
        };
        if (trusted.Contains(wrappersDir))
        {
            env["SIDEHUB_CLI_WRAPPERS"] = wrappersDir;
            // Point the pty-helper at our custom rcfile so it can pass `--rcfile`
            // to bash, ensuring our PATH wins after the user's .bashrc runs.
            var sidehubBashrc = Path.Combine(wrappersDir, "sidehub.bashrc");
            if (File.Exists(sidehubBashrc))
                env["SIDEHUB_BASHRC"] = sidehubBashrc;
        }
        if (!string.IsNullOrEmpty(_config.AgentId))
            env["SIDEHUB_AGENT_ID"] = _config.AgentId!;

        // Merge caller-supplied env (e.g. workflow execution context), restricted to SIDEHUB_*, an
        // allow-list and the workspace secrets marked in secretKeys (never a protected variable). The agent's own token never enters a PTY: the shell only gets the token the
        // backend scoped to it (run token or terminal session token) in SIDEHUB_AGENT_TOKEN. Without
        // one (older backend), sidehub-cli is unavailable in this terminal.
        var allowedEnv = PtyEnvironmentPolicy.FilterAdditionalEnv(additionalEnv, secretKeys, out var rejectedKeys);
        if (rejectedKeys.Count > 0)
            Log($"SECURITY: PTY {ptySessionId} ignored additionalEnv keys: {string.Join(", ", rejectedKeys)}");
        if (!allowedEnv.ContainsKey(PtyEnvironmentPolicy.AgentTokenKey))
            Log($"PTY {ptySessionId} has no session token: sidehub-cli is unavailable in it");
        foreach (var (key, value) in allowedEnv)
            env[key] = value;

        // The run's MCP servers, for sidehub-cli launch to give the CLI: they may only reference the secrets admitted above.
        if (mcpServers is { Count: > 0 })
        {
            var admittedSecrets = secretKeys?.Where(allowedEnv.ContainsKey).ToHashSet(StringComparer.Ordinal) ?? [];
            string WriteSecretsFile(PtyMcpServer server) => _mcpSecretsFiles.Write(ptySessionId, server.Name!, server.SecretsFile!,
                server.Secrets!.Select(name => KeyValuePair.Create(name, allowedEnv[name])).ToList());
            if (McpServerPolicy.ToEnvironmentValue(mcpServers, admittedSecrets, WriteSecretsFile, out var rejectedServers) is { } servers)
                env[McpServerPolicy.EnvironmentKey] = servers;
            if (rejectedServers.Count > 0)
                Log($"SECURITY: PTY {ptySessionId} ignored MCP servers: {string.Join(", ", rejectedServers)}");
        }

        // Windows: cmd.exe would run a claude.exe / codex.cmd committed in the repository before
        // the one on the PATH.
        if (OperatingSystem.IsWindows())
            env[ExecutableResolver.NoCurrentDirectoryLookupVariable] = "1";

        return env;
    }

    /// <summary>The leading program name of a command line, for logs that must not carry its arguments
    /// (prompts, paths, secrets). Returns "?" when the line doesn't start with a plain program name.</summary>
    public static string ProgramNameForLog(string commandLine)
    {
        var first = commandLine.TrimStart().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return first.Length is > 0 and <= 40 && first.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? first
            : "?";
    }

    /// <summary>Whether <paramref name="dir"/> may go in front of the terminal PATH (see <see cref="TrustedDirectory"/>):
    /// a folder missing or writable by another user would let that user shadow every command typed there.</summary>
    private bool IsTrustedForPath(string dir)
    {
        if (TrustedDirectory.UntrustedReason(dir) is not { } reason) return true;
        Log($"Not adding {dir} to the terminal PATH: {reason}");
        return false;
    }

    /// <summary>Where the terminal's processes reach the agent (<c>$SIDEHUB_PTY_NOTIFY_FIFO</c>): a FIFO, or on
    /// Windows, which has none, a named pipe.</summary>
    private string GetFifoPath(string ptySessionId) => OperatingSystem.IsWindows()
        ? NotifyFifo.PipePrefix + NotifyFifo.PipeNameFor(_fifoAgentKey, ptySessionId)
        : NotifyFifo.PathFor(_fifoDirectory, ptySessionId);

    private static bool _cliWrappersChecked;
    private static readonly object _cliWrappersLock = new();

    /// <summary>MSBuild copies cli-wrappers/* to the output directory but drops
    /// the executable bit on Linux. Mark them executable once at startup so
    /// `exec` from inside the PTY shell works.</summary>
    private static void EnsureCliWrappersExecutable()
    {
        lock (_cliWrappersLock)
        {
            if (_cliWrappersChecked) return;
            _cliWrappersChecked = true;

            var dir = Path.Combine(AppContext.BaseDirectory.TrimEnd('/'), "cli-wrappers");
            if (!Directory.Exists(dir)) return;

            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(file, File.GetUnixFileMode(file)
                            | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
                catch { /* best effort */ }
            }
        }
    }

    /// <summary>Keeps an agent-owned directory inside the repository (pasted images…) out of git:
    /// a <c>.gitignore</c> holding <c>*</c> ignores the directory and itself, without touching any
    /// of the user's files.</summary>
    /// <summary>Writes <c>.gitignore</c> ("*") into a folder of the working directory the agent owns,
    /// unless one is already there. Never through a link (see <see cref="FileWritePolicy.OpenWrite"/>).</summary>
    private void EnsureIgnoredByGit(string relativeDirectory)
    {
        var gitignore = Path.Combine(relativeDirectory, ".gitignore");
        try
        {
            using var file = FileWritePolicy.OpenWrite(_workingDirectory, gitignore, FileMode.OpenOrCreate, out _);
            if (file.Length == 0)
                file.Write("# Generated by the Side Hub agent\n*\n"u8);
        }
        catch (Exception ex)
        {
            Log($"Could not write {gitignore}: {ex.Message}");
        }
    }

    /// <summary>Create the notification FIFO before the PTY starts, with a new secret. Best-effort:
    /// if mkfifo isn't available, we log and skip: the CLI wrapper will simply
    /// no-op its notification and the existing session behavior is preserved.</summary>
    private void EnsureNotifyFifo(string ptySessionId)
    {
        _ptyNotifySecrets[ptySessionId] = NotifyFifo.NewSecret();
        if (OperatingSystem.IsWindows())
            return; // The named pipe is created by its reader (StartFifoReader).
        if (!NotifyFifo.TryCreate(_fifoDirectory, ptySessionId, out var fifoPath, out var error))
            Log($"mkfifo failed for {fifoPath} ({error}); CLI session notifications disabled for this PTY");
    }

    /// <summary>Tear down the FIFO and stop its reader task, plus any Claude
    /// title watchers that were bound to this PTY, let a question run's checkout move again, remove a peer review
    /// run's worktree, and delete its MCP secrets files.</summary>
    private void CleanupNotifyFifo(string ptySessionId)
    {
        _questionCheckout.Release(ptySessionId);
        RunInBackground("peer review checkout removal", () => _peerReviews.ReleaseAsync(ptySessionId));
        if (_ptyFifoReaders.TryRemove(ptySessionId, out var cts))
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
        _ptyCwd.TryRemove(ptySessionId, out _);
        _gitPlaces.Forget(ptySessionId);
        _ptyNotifySecrets.TryRemove(ptySessionId, out _);
        _ptyOpenTasks.TryRemove(ptySessionId, out _);
        _ptyCliSessions.TryRemove(ptySessionId, out _);
        _ptyCliLaunches.TryRemove(ptySessionId, out _);
        StopCodexTurnWatch(ptySessionId);
        _cliStates.Clear(ptySessionId);
        _cliMessages.Clear(ptySessionId);
        StopConversationWatch(ptySessionId);
        RunInBackground("browser close", () => CloseBrowserAsync(ptySessionId));
        _ptySecrets.TryRemove(ptySessionId, out _);
        StopClaudeTitleWatchers(ptySessionId);
        if (!OperatingSystem.IsWindows())
            NotifyFifo.Delete(_fifoDirectory, ptySessionId);
        if (!_mcpSecretsFiles.Delete(ptySessionId))
            Log($"Could not delete the MCP secrets files of PTY {ptySessionId}");
        if (NotifyFifo.IsValidPtySessionId(ptySessionId) && !_runAnswers.Delete(ptySessionId))
            Log($"Could not delete the answer file of PTY {ptySessionId}");
    }

    /// <summary>Cancel any pending Claude ai-title watchers bound to this PTY.
    /// Keys in _claudeTitleWatchers are "<ptySessionId>:<cliSessionId>".</summary>
    private void StopClaudeTitleWatchers(string ptySessionId)
    {
        var prefix = ptySessionId + ":";
        foreach (var key in _claudeTitleWatchers.Keys.ToList())
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (_claudeTitleWatchers.TryRemove(key, out var w))
            {
                try { w.Cancel(); } catch { /* ignore */ }
                w.Dispose();
            }
        }
    }

    /// <summary>Spawn a background reader that pulls JSON lines from the
    /// notification FIFO (named pipe on Windows) and forwards CLI-session events to the backend.</summary>
    private void StartFifoReader(string ptySessionId, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() && !File.Exists(GetFifoPath(ptySessionId)))
            return; // mkfifo failed; nothing to read

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ptyFifoReaders[ptySessionId] = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    await ReadNotifyPipeAsync(ptySessionId, token);
                else
                    await ReadNotifyFifoAsync(ptySessionId, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Log($"FIFO reader for {ptySessionId} crashed: {ex.Message}");
            }
        }, token);
    }

    /// <summary>We open the FIFO in read+write mode (O_RDWR) so the reader doesn't block when no
    /// writer is connected and doesn't see EOF when a writer disconnects between CLI invocations.</summary>
    private async Task ReadNotifyFifoAsync(string ptySessionId, CancellationToken token)
    {
        using var stream = new FileStream(GetFifoPath(ptySessionId), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var streamReader = new StreamReader(stream, Encoding.UTF8);
        while (!token.IsCancellationRequested)
        {
            await ReadNotificationsAsync(ptySessionId, streamReader, token);
            // FIFO closed; small backoff before retry to avoid spinning.
            await Task.Delay(200, token);
        }
    }

    /// <summary>One writer at a time (each line is a short-lived connection, writers wait up to a second).
    /// CurrentUserOnly: the pipe refuses clients of another user, and the agent never reads a pipe another
    /// user created first under the same name.</summary>
    private async Task ReadNotifyPipeAsync(string ptySessionId, CancellationToken token)
    {
        var name = NotifyFifo.PipeNameFor(_fifoAgentKey, ptySessionId);
        while (!token.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(token);
            using var streamReader = new StreamReader(pipe, Encoding.UTF8);
            await ReadNotificationsAsync(ptySessionId, streamReader, token);
        }
    }

    /// <summary>Handles each line until the writer side closes.</summary>
    private async Task ReadNotificationsAsync(string ptySessionId, StreamReader streamReader, CancellationToken token)
    {
        // Anything in the terminal can write here: never buffer an unbounded line.
        var reader = new BoundedLineReader(streamReader, FifoNotification.MaxLineLength);
        while (await reader.ReadLineAsync(token) is { } read)
        {
            if (read.TooLong)
            {
                Log($"SECURITY: FIFO line over {FifoNotification.MaxLineLength} chars ignored on PTY {ptySessionId}");
                continue;
            }

            if (string.IsNullOrWhiteSpace(read.Text)) continue;

            await HandleFifoLineAsync(ptySessionId, read.Text, token);
        }
    }

    private async Task HandleFifoLineAsync(string ptySessionId, string line, CancellationToken ct)
    {
        // No secret known (the PTY is being torn down): nothing is accepted
        var secret = _ptyNotifySecrets.GetValueOrDefault(ptySessionId, "");
        var notification = FifoNotification.Parse(line, secret, out var rejection);
        if (notification is null)
        {
            // Never log the line itself: it is whatever a process of the terminal wrote.
            Log($"SECURITY: FIFO line rejected on PTY {ptySessionId} ({rejection}, {line.Length} chars)");
            return;
        }

        try
        {
            switch (notification)
            {
                // Written by `sidehub-cli workflow step-complete|step-fail`: the step is over but the
                // CLI may stay open, so report the run's usage now (exit will report it again).
                case FifoNotification.RunStepEnded:
                    if (_usageCollector.IsTracked(ptySessionId))
                        RunInBackground("run.usage", () => _usageCollector.HarvestAsync(ptySessionId, "step-ended", final: false, CancellationToken.None));
                    return;

                // Written by `sidehub-cli task done`: the task's review round ends (a run's round ends with its terminal),
                // and its commit is now waiting to be pushed.
                case FifoNotification.TaskDone:
                    _ptyOpenTasks.TryRemove(ptySessionId, out _);
                    _cliStates.TaskDone(ptySessionId);
                    RunInBackground("review.changes", async () =>
                    {
                        await BringBackSandboxAsync(ptySessionId);
                        if (_reviews.HasOpenRound(ptySessionId))
                            await _reviews.EndRoundAsync(ptySessionId, "task-done", ReviewKinds.Task, CancellationToken.None);
                        await _outgoing.RefreshAsync(CancellationToken.None);
                    });
                    return;

                // Written by `sidehub-cli launch codex`: codex has no session id to announce, so the harvester
                // needs the rollout its process holds open, or matches it by cwd and launch time. The same
                // match gives the session id announced to the backend (RecordCliLaunch).
                case FifoNotification.CliLaunched launched:
                    RecordCliLaunch(ptySessionId, launched);
                    NoteSessionBase(ptySessionId);
                    return;

                case FifoNotification.CliSessionStarted started:
                    // Told again by the CLI's hook (a launch with --resume): nothing changed
                    if (started.Switched && IsCurrentCliSession(ptySessionId, started.Provider, started.CliSessionId))
                        return;
                    await RecordCliSessionAsync(ptySessionId, started, ct);
                    return;

                // Written by `sidehub-cli launch` once the CLI has exited: its session's usage is final.
                case FifoNotification.CliExited exited:
                    // The launcher tells the session it announced; the CLI may have moved to another since (/resume, /clear)
                    if (_ptyCliSessions.TryGetValue(ptySessionId, out var running) && running.Provider == exited.Provider
                        && running.CliSessionId != exited.CliSessionId)
                        exited = exited with { CliSessionId = running.CliSessionId };
                    Log($"CLI exited in PTY {ptySessionId}: provider={exited.Provider} cliSessionId={exited.CliSessionId ?? "(unknown)"}");
                    _ptyCliLaunches.TryRemove(ptySessionId, out _);
                    StopCodexTurnWatch(ptySessionId);
                    _cliStates.Clear(ptySessionId);
                    // The terminal is a plain shell again: the backend forgets its CLI (backends that don't know the
                    // message ignore it and clear the state on the final usage report, as before).
                    await TrySendAsync(new PtyCliExitedMessage
                    {
                        PtySessionId = ptySessionId,
                        Provider = exited.Provider,
                        CliSessionId = exited.CliSessionId,
                    }, ct);
                    if (exited.Provider == "codex" && exited.CliSessionId is { } exitedSession)
                        RunInBackground("codex limit", () => CheckCodexLimitAsync(ptySessionId, exitedSession, ct));
                    RunInBackground("cli-session.usage", () => _cliSessionUsage.CliExitedAsync(
                        ptySessionId, exited.Provider, exited.CliSessionId, CancellationToken.None));
                    return;

                // Written by the CLI's hooks through `sidehub-cli cli-state` (see CliStateHooks).
                case FifoNotification.CliStateChanged changed:
                    // A codex session whose rollout is followed: its notify says less (only ends of turns, sub-threads' too)
                    if (changed.Provider == "codex" && _codexTurnWatches.ContainsKey(ptySessionId))
                        return;
                    await ReportCliStateAsync(ptySessionId, changed, ct);
                    return;

                // Written by Claude's StopFailure hook through `sidehub-cli cli-state claude limit`: its plan ran out.
                case FifoNotification.CliLimitReached limit:
                    if (_ptySessions.ContainsKey(ptySessionId))
                        await ReportCliLimitAsync(ptySessionId,
                            ClaudeLimitText.Report(limit.Message, limit.CliSessionId, DateTimeOffset.UtcNow, TimeZoneInfo.Local), ct);
                    return;
            }
        }
        catch (Exception ex)
        {
            Log($"FIFO line handling failed on PTY {ptySessionId}: {ex.Message}");
        }
    }

    /// <summary>Prefix of the entries <see cref="MaskInPty"/> adds to a PTY's secrets: never a variable of its shell.</summary>
    private const string AddedSecretPrefix = "SIDEHUB_MASKED_VALUE_";

    /// <summary>Longest secret accepted from <c>pty.mask-secret</c> (what SideHub keeps of a value of a test execution).</summary>
    private const int MaxMaskedSecretLength = 2000;

    /// <summary>
    /// A secret that appeared while the PTY runs joins the ones it started with: the output reader masks it from now on,
    /// and so does everything else read from the PTY later (last lines, CLI messages, conversation), which builds its
    /// masker from <see cref="_ptySecrets"/>. The value is never logged.
    /// </summary>
    private void MaskInPty(string ptySessionId, string value)
    {
        if (!_ptySessions.TryGetValue(ptySessionId, out var session) || !session.Executor.AddSecret(value))
            return;
        _ptySecrets.AddOrUpdate(
            ptySessionId,
            _ => (new Dictionary<string, string> { [AddedSecretPrefix + "1"] = value }, [AddedSecretPrefix + "1"]),
            (_, current) =>
            {
                var env = current.Env is null ? new Dictionary<string, string>() : new Dictionary<string, string>(current.Env);
                var keys = current.Keys is null ? new List<string>() : [.. current.Keys];
                var key = AddedSecretPrefix + (keys.Count(k => k.StartsWith(AddedSecretPrefix, StringComparison.Ordinal)) + 1);
                env[key] = value;
                keys.Add(key);
                return (env, keys);
            });
        Log($"Secret value masked in PTY {ptySessionId} from now on ({value.Length} chars)");
    }

    private async Task ReportCliStateAsync(string ptySessionId, FifoNotification.CliStateChanged changed, CancellationToken ct)
    {
        // The PTY may have closed while the line was in flight: a state is never reported for an unknown PTY.
        if (!_ptySessions.ContainsKey(ptySessionId)) return;
        // The hooks tell the session the CLI is in: agy takes no session id at launch, and claude leaves the one given
        // at launch on /resume or /clear (also told by its SessionStart hook, with a sidehub-cli that adds it).
        if (changed.Provider is "agy" or "claude" && changed.CliSessionId is { } hookSession
            && !IsCurrentCliSession(ptySessionId, changed.Provider, hookSession))
            await RecordCliSessionAsync(ptySessionId, new FifoNotification.CliSessionStarted(changed.Provider, hookSession), ct);
        if (changed.Provider == "agy" && changed.State == CliStates.Idle && changed.CliSessionId is { } titled)
            RunInBackground("agy title", () => ReportAntigravityTitleAsync(ptySessionId, titled, ct));
        // A turn ended: its answer for the Reading mode. Before the repeat check, codex reports nothing but idle.
        if (changed.State == CliStates.Idle)
        {
            var cliSessionId = changed.CliSessionId
                ?? (_ptyCliSessions.TryGetValue(ptySessionId, out var known) && known.Provider == changed.Provider ? known.CliSessionId : null);
            RunInBackground("cli-message", () => ReportLastMessageAsync(ptySessionId, changed.Provider, cliSessionId, ct));
            // The turn may have switched branch: the cockpit shows the new one without waiting for the next poll
            if (_ptyCwd.TryGetValue(ptySessionId, out var placeDirectory))
                RunInBackground("git place", () => _gitPlaces.RefreshAsync(ptySessionId, placeDirectory, ct));
            if (changed.Provider == "codex" && cliSessionId is not null)
                RunInBackground("codex limit", () => CheckCodexLimitAsync(ptySessionId, cliSessionId, ct));
        }
        // A new turn: a limit reported before is behind it, the next one is sent even if it reads the same
        if (changed.State == CliStates.Working)
            _cliLimits.TryRemove(ptySessionId, out _);
        var wasWorking = _cliStates.Current(ptySessionId)?.State == CliStates.Working;
        if (_cliStates.Record(ptySessionId, changed.Provider, changed.State, changed.CliSessionId, DateTime.UtcNow, changed.Prompt) is not { } message)
            return;
        // A "now" update may be holding for this turn: it goes before the task's next turn starts
        if (wasWorking && changed.State != CliStates.Working && _updates is not null && _ptyOpenTasks.ContainsKey(ptySessionId))
            RunInBackground("update check", _updates.OnTaskTurnEndedAsync);
        // The prompt's content stays out of the log (it can hold a command line): only its kind
        Log($"CLI state in PTY {ptySessionId}: {changed.State}{(changed.Prompt is { } p ? $" ({p.Kind})" : "")} (provider={changed.Provider} cliSessionId={changed.CliSessionId ?? "(unknown)"})");
        if (changed.State == CliStates.Working && _ptyCwd.TryGetValue(ptySessionId, out var workingIn))
            _reviews.NoteCliWorking(ptySessionId, workingIn);
        // Even when the send fails (backend away), the state stays cached and is replayed at the next connection.
        await TrySendAsync(message, ct);
    }

    /// <summary>
    /// Sends <c>cli.limit</c> for the PTY (doc 60), unless it repeats the last one sent for it. The message is masked with
    /// the PTY's secrets while it is open (a run's last lines already are).
    /// </summary>
    private async Task ReportCliLimitAsync(string ptySessionId, CliLimitReport limit, CancellationToken ct, bool runEnd = false)
    {
        if (limit.SameAs(_cliLimits.GetValueOrDefault(ptySessionId)))
            return;
        _cliLimits[ptySessionId] = limit;
        Func<string, string>? mask = null;
        Dictionary<string, string>? env = null;
        if (_ptySecrets.TryGetValue(ptySessionId, out var secrets))
        {
            env = secrets.Env;
            mask = text => SecretMasker.For(secrets.Env, secrets.Keys) is { } masker ? masker.Process(text) + masker.Flush() : text;
        }
        var runId = RunUsageCollector.ResolveRunId(ptySessionId, env);
        // The message stays out of the log: it is whatever the CLI printed
        Log($"CLI limit in PTY {ptySessionId}: provider={limit.Provider} window={limit.Window} "
            + $"resetsAt={limit.ResetsAt?.UtcDateTime.ToString("u") ?? "(unknown)"} source={limit.Source}{(runId is { } id ? $" run={id}" : "")}");
        var message = limit.ToMessage(ptySessionId, runId, mask, DateTime.UtcNow);
        if (runEnd)
            await SendRunEndAsync(message, ct);
        else
            await TrySendAsync(message, ct);
    }

    /// <summary>Whether the codex session of a PTY reached a limit, as of its rollout (doc 60).</summary>
    private async Task CheckCodexLimitAsync(string ptySessionId, string cliSessionId, CancellationToken ct)
    {
        if (_codexRollouts is null)
            return;
        // The rollout's last lines may land just after codex's notify
        await Task.Delay(500, ct);
        if (!_ptySessions.ContainsKey(ptySessionId) || _codexRollouts.ReadSessionLimit(cliSessionId) is not { } limit)
            return;
        // A snapshot from before the last reset says nothing about now
        if (limit.ResetsAt is { } resetsAt && resetsAt <= DateTimeOffset.UtcNow)
            return;
        await ReportCliLimitAsync(ptySessionId, limit, ct);
    }

    /// <summary>
    /// A run's PTY exited: whether its CLI stopped on a limit not reported yet, from codex's rollout, or for a CLI without
    /// a structured signal from its last lines (<see cref="CliLimitPatterns"/>). Sent before the run's <c>pty.exited</c>.
    /// </summary>
    private async Task ReportRunLimitAsync(string ptySessionId, int exitCode, string? lastOutput, CancellationToken ct)
    {
        try
        {
            if (exitCode == 0 || _cliLimits.ContainsKey(ptySessionId))
                return;
            var limit = _usageCollector.ReadRunLimit(ptySessionId)
                ?? _usageCollector.RunProviders(ptySessionId)
                    .Select(provider => CliLimitPatterns.FromOutput(provider, exitCode, lastOutput, null))
                    .FirstOrDefault(found => found is not null);
            if (limit is null || limit.ResetsAt is { } resetsAt && resetsAt <= DateTimeOffset.UtcNow)
                return;
            if (limit.Message is null && CliLimitPatterns.FindLine(limit.Provider, lastOutput) is { } line)
                limit = limit with { Message = line };
            await ReportCliLimitAsync(ptySessionId, limit, ct, runEnd: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"CLI limit check failed for PTY {ptySessionId}: {ex.Message}");
        }
    }

    /// <summary>
    /// A run's PTY exited: the CLI that said it could not authenticate with its login, if any (<see cref="CliLoginFailures"/>).
    /// It is reported as not logged in before the run's <c>pty.exited</c>, so that the next launch avoids it: without
    /// this, every following run would fail the same way until the agent restarts.
    /// </summary>
    private async Task<string?> ReportRunLoggedOutAsync(string ptySessionId, int exitCode, string? lastOutput, CancellationToken ct)
    {
        if (CliLoginFailures.Find(_usageCollector.RunProviders(ptySessionId), exitCode, lastOutput) is not { } cli)
            return null;
        // The line stays out of the log: it is whatever the CLI printed
        Log($"CLI login lost in PTY {ptySessionId}: {cli} could not authenticate, reported as not logged in");
        try
        {
            if (VersionInfo.NoteLoggedOut(cli))
                await SendConnectedMessageAsync(ct);
        }
        // A socket aborted during the send throws a cancellation too: the run's exit still has to be sent
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log($"Login state not reported after PTY {ptySessionId}: {ex.Message}");
        }
        return cli;
    }

    /// <summary>
    /// The CLI's last answer, read from its transcript once its turn ended (the last lines may land just after the hook:
    /// read again once when none is found), secrets masked, sent as <c>pty.cli-message</c> unless already sent.
    /// </summary>
    private async Task ReportLastMessageAsync(string ptySessionId, string provider, string? cliSessionId, CancellationToken ct)
    {
        if (cliSessionId is null || !_lastMessageReaders.TryGetValue(provider, out var reader)) return;
        string? text = null;
        foreach (var delay in new[] { 400, 1500 })
        {
            await Task.Delay(delay, ct);
            if (!_ptySessions.ContainsKey(ptySessionId) || !_ptyCwd.TryGetValue(ptySessionId, out var cwd)) return;
            text = reader.LastMessage(cwd, cliSessionId);
            if (!string.IsNullOrWhiteSpace(text)) break;
        }
        if (string.IsNullOrWhiteSpace(text)) return;
        // Masked before being cut: a cut could leave the start of a secret
        if (_ptySecrets.TryGetValue(ptySessionId, out var secrets) && SecretMasker.For(secrets.Env, secrets.Keys) is { } masker)
            text = masker.Process(text) + masker.Flush();
        if (_cliMessages.Record(ptySessionId, provider, cliSessionId, text, DateTime.UtcNow) is not { } message) return;
        Log($"CLI answer in PTY {ptySessionId}: {message.Text.Length} chars (provider={provider} cliSessionId={cliSessionId})");
        await TrySendAsync(message, ct);
    }

    /// <summary>Where a run's CLI wrote its last answer (its answer file, see <see cref="RunAnswerFiles"/>, or the
    /// transcript of its session), and the answer already sent for it, captured as its PTY exits.</summary>
    private sealed record RunAnswerSource(string? FileAnswer, string? Cwd, PtyCliSession? Session, PtyCliMessage? Sent);

    private RunAnswerSource? RunAnswerSourceOf(string ptySessionId)
    {
        string? fileAnswer = null;
        try
        {
            fileAnswer = _runAnswers.Read(ptySessionId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log($"Answer file of run PTY {ptySessionId} not read: {ex.Message}");
        }
        var cwd = _ptyCwd.GetValueOrDefault(ptySessionId);
        var session = _ptyCliSessions.GetValueOrDefault(ptySessionId);
        return fileAnswer is not null || cwd is not null && session is not null
            ? new RunAnswerSource(fileAnswer, cwd, session, _cliMessages.Current(ptySessionId))
            : null;
    }

    /// <summary>
    /// The last answer of a run's CLI, read once its PTY exited: a headless CLI exits right after its turn, often before
    /// the answer of its <c>idle</c> was read, and <c>codex exec</c> reports no state at all. Its answer file first
    /// (<c>codex exec</c> may exit before its session is found), else the transcript of its session. Sent before the
    /// run's <c>pty.exited</c>, so that it is the output of a step that completes on exit (doc 61), unless already sent.
    /// </summary>
    private async Task ReportRunLastMessageAsync(string ptySessionId, RunAnswerSource source, SecretMasker? masker, CancellationToken ct)
    {
        var fromFile = source.FileAnswer is not null;
        var provider = fromFile ? RunAnswerFiles.Provider : source.Session!.Provider;
        // The session is only known to belong to the answer when it is the same CLI's
        var cliSessionId = source.Session is { } session && session.Provider == provider ? session.CliSessionId : null;
        try
        {
            var text = source.FileAnswer;
            if (text is null && source is { Cwd: { } cwd, Session: { } transcriptOf } && _lastMessageReaders.TryGetValue(provider, out var reader))
                text = reader.LastMessage(cwd, transcriptOf.CliSessionId);
            if (string.IsNullOrWhiteSpace(text))
            {
                Log($"No CLI answer for run PTY {ptySessionId} (provider={provider} cliSessionId={cliSessionId})");
                return;
            }
            // Masked before being cut: a cut could leave the start of a secret
            if (masker is not null)
                text = masker.Process(text) + masker.Flush();
            text = CliMessageTracker.Cap(text);
            if (source.Sent is { } sent && sent.Text == text && sent.CliSessionId == cliSessionId)
                return;
            Log($"CLI answer in PTY {ptySessionId} at exit: {text.Length} chars from its {(fromFile ? "answer file" : "transcript")} (provider={provider} cliSessionId={cliSessionId})");
            await SendRunEndAsync(new PtyCliMessage
            {
                PtySessionId = ptySessionId, Provider = provider, CliSessionId = cliSessionId, Text = text, At = DateTime.UtcNow,
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"CLI answer read failed for run PTY {ptySessionId}: {ex.Message}");
        }
    }

    /// <summary>How often a watched transcript is read again for new lines.</summary>
    private static readonly TimeSpan ConversationPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long a watch waits for a PTY that does not exist (yet) before giving up.</summary>
    private static readonly TimeSpan ConversationPtyWait = TimeSpan.FromMinutes(2);

    /// <summary>
    /// <c>pty.conversation.watch</c> (doc 69): the first viewer opened the PTY in Conversation mode (<c>on</c>), or the
    /// last one left it. Watching again restarts from a snapshot.
    /// </summary>
    private void HandleConversationWatch(IncomingMessage message, CancellationToken ct)
    {
        if (message.PtySessionId is not { Length: > 0 } ptySessionId) return;
        StopConversationWatch(ptySessionId);
        if (message.On != true)
        {
            Log($"Conversation of PTY {ptySessionId} unwatched");
            return;
        }
        // The PTY may not exist yet (the agent restarted, the tab starts it again): the watch waits for it
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _conversationWatches[ptySessionId] = cts;
        // Read now: a watch message that comes before the task starts disposes cts, whose Token then throws
        var token = cts.Token;
        RunInBackground("conversation", () => WatchConversationAsync(ptySessionId, token));
    }

    private void StopConversationWatch(string ptySessionId)
    {
        if (!_conversationWatches.TryRemove(ptySessionId, out var cts)) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void StopAllConversationWatches()
    {
        foreach (var ptySessionId in _conversationWatches.Keys.ToList())
            StopConversationWatch(ptySessionId);
    }

    /// <summary>
    /// Follows the transcript of the PTY's CLI while it is watched: a snapshot first (and again when another CLI session
    /// starts in the PTY), then the events added or changed, read every second. A CLI without Conversation mode, or a
    /// transcript not found yet, is reported once as unavailable and looked for again.
    /// </summary>
    private async Task WatchConversationAsync(string ptySessionId, CancellationToken ct)
    {
        try
        {
            await FollowConversationAsync(ptySessionId, ct);
        }
        finally
        {
            // A newer watch of the PTY keeps its own feed
            if (_conversationFeeds.TryGetValue(ptySessionId, out var mine) && mine.Watch == ct)
                _conversationFeeds.TryRemove(new KeyValuePair<string, (CancellationToken, ConversationFeed)>(ptySessionId, mine));
        }
    }

    private async Task FollowConversationAsync(string ptySessionId, CancellationToken ct)
    {
        ConversationFeed? feed = null;
        string? unavailableFor = null;
        var waitingSince = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            // A PTY that ended stops its watch (CleanupNotifyFifo); one that never came is given up after a while
            if (!_ptySessions.ContainsKey(ptySessionId))
            {
                if (DateTime.UtcNow - waitingSince > ConversationPtyWait)
                {
                    Log($"Conversation of PTY {ptySessionId} unwatched: no such PTY");
                    if (_conversationWatches.TryGetValue(ptySessionId, out var mine) && mine.Token == ct)
                        StopConversationWatch(ptySessionId);
                    return;
                }
                await Task.Delay(ConversationPollInterval, ct);
                continue;
            }
            try
            {
                var session = _ptyCliSessions.TryGetValue(ptySessionId, out var known) ? known : null;
                if (feed is null || session is null || feed.CliSessionId != session.CliSessionId || feed.Provider != session.Provider)
                {
                    feed = session is null ? null : OpenConversationFeed(ptySessionId, session);
                    if (feed is not null)
                        _conversationFeeds[ptySessionId] = (ct, feed);
                    // Its session is only written with the first message (claude, and codex whose session is not even
                    // known before): nothing to read yet, not unreadable
                    var pending = feed is not null ? null
                        : session is not null ? (ConversationFeed.Supports(session.Provider) ? session.Provider : null)
                        : _ptyCliLaunches.TryGetValue(ptySessionId, out var launched) && ConversationFeed.Supports(launched) ? launched
                        : null;
                    if (pending is not null)
                    {
                        var key = $"pending:{pending}:{session?.CliSessionId}";
                        if (unavailableFor != key)
                        {
                            unavailableFor = key;
                            await TrySendAsync(new PtyConversationMessage
                            {
                                PtySessionId = ptySessionId, Provider = pending, CliSessionId = session?.CliSessionId, Reset = true, Events = [],
                            }, ct);
                        }
                    }
                    else if (feed is null)
                    {
                        var key = $"{session?.Provider}:{session?.CliSessionId}";
                        if (unavailableFor != key)
                        {
                            unavailableFor = key;
                            await TrySendAsync(new PtyConversationMessage
                            {
                                PtySessionId = ptySessionId, Provider = session?.Provider, CliSessionId = session?.CliSessionId,
                                Reset = true, Unavailable = true, Events = [],
                            }, ct);
                        }
                    }
                    else
                    {
                        unavailableFor = null;
                        feed.Poll();
                        var snapshot = feed.Snapshot();
                        Log($"Conversation of PTY {ptySessionId} watched: {snapshot.Count} events (provider={feed.Provider} cliSessionId={feed.CliSessionId})");
                        await TrySendAsync(new PtyConversationMessage
                        {
                            PtySessionId = ptySessionId, Provider = feed.Provider, CliSessionId = feed.CliSessionId,
                            Reset = true, Events = snapshot,
                        }, ct);
                    }
                }
                else if (feed.Poll() is { Count: > 0 } changed)
                {
                    await TrySendAsync(new PtyConversationMessage
                    {
                        PtySessionId = ptySessionId, Provider = feed.Provider, CliSessionId = feed.CliSessionId, Events = changed,
                    }, ct);
                }
                if (feed is not null)
                    foreach (var type in feed.TakeUnrecognized())
                        Log($"Conversation line not recognized in PTY {ptySessionId} (provider={feed.Provider} cli={VersionInfo.CachedCliVersions?.GetValueOrDefault(feed.Provider) ?? "?"} type={type})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Transcript moved or unreadable: looked for again
                feed = null;
            }
            await Task.Delay(ConversationPollInterval, ct);
        }
    }

    /// <summary>The conversation of the PTY's CLI session, or null when its CLI has no Conversation mode or no transcript yet.</summary>
    private ConversationFeed? OpenConversationFeed(string ptySessionId, PtyCliSession session)
    {
        if (!_ptyCwd.TryGetValue(ptySessionId, out var cwd)
            || !_lastMessageReaders.TryGetValue(session.Provider, out var reader)
            || ConversationFeed.ParserFor(session.Provider, cwd, ConversationImageDirectories()) is not { } parser
            || reader.SessionFiles(cwd, session.CliSessionId).FirstOrDefault() is not { } path
            || !File.Exists(path))
            return null;
        parser.Images.WithoutFiles = SandboxFiles.Contains(path);
        return new ConversationFeed(session.Provider, session.CliSessionId, path, parser, text =>
            text is not null && _ptySecrets.TryGetValue(ptySessionId, out var secrets) && SecretMasker.For(secrets.Env, secrets.Keys) is { } masker
                ? masker.Process(text) + masker.Flush()
                : text, ConversationFeed.SubagentsFor(session.Provider, path, cwd));
    }

    /// <summary>Largest image of a conversation sent to its viewers (an attachment is at most 5 MB once decoded).</summary>
    private const long MaxConversationImageBytes = 6 * 1024 * 1024;

    /// <summary>The attachments folder as the agent writes it in the PTY (<c>[Image #n: path]</c>), and as configured.</summary>
    private IReadOnlyCollection<string> ConversationImageDirectories()
    {
        var folders = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.Combine(Path.GetFullPath(_workingDirectory), AttachmentsDirectory), SandboxHost.ImagesDirectory,
        };
        try { folders.Add(Path.Combine(PathConfinement.RealPath(_workingDirectory), AttachmentsDirectory)); }
        catch (IOException) { /* the configured path stays */ }
        return folders;
    }

    /// <summary>
    /// An image of a message, asked by a viewer of the PTY in Conversation mode (doc 69): an image a tool call of the
    /// conversation followed showed the CLI (doc 70: its data in the transcript, or the file the transcript names), else a
    /// file of the attachments folder (<c>.sidehub-images</c>, plain name, read without following links), sent back as
    /// base64, or why not. Nothing else of the disk can be read this way.
    /// </summary>
    private async Task HandleConversationImageAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.PtySessionId is not { Length: > 0 } ptySessionId || message.Image is not { Length: > 0 } name) return;
        string? data = null, mimeType = null, error = null;
        if (!_ptySessions.ContainsKey(ptySessionId))
            error = "no-pty";
        else if (!ConversationText.IsImageName(name))
            error = "invalid";
        else if (_conversationFeeds.TryGetValue(ptySessionId, out var followed) && followed.Feed.Images.Find(name) is { } image)
        {
            var loaded = await Task.Run(() => ToolImages.Load(image), ct);
            if (loaded.Bytes is { } bytes)
            {
                data = Convert.ToBase64String(bytes);
                mimeType = ToolImages.MediaTypeOf(name);
            }
            else
                error = loaded.Error;
        }
        else
        {
            try
            {
                await using var file = ConfinedFile.Open(_workingDirectory, Path.Combine(AttachmentsDirectory, name), FileMode.Open, FileAccess.Read);
                if (file.Length > MaxConversationImageBytes)
                    error = "too-large";
                else
                {
                    var bytes = new byte[file.Length];
                    await file.ReadExactlyAsync(bytes, ct);
                    data = Convert.ToBase64String(bytes);
                    mimeType = Path.GetExtension(name).ToLowerInvariant() switch
                    {
                        ".png" => "image/png",
                        ".webp" => "image/webp",
                        _ => "image/jpeg",
                    };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = "not-found";
            }
        }
        Log(error is null
            ? $"Conversation image {name} of PTY {ptySessionId} sent ({data!.Length} base64 chars)"
            : $"Conversation image {name} of PTY {ptySessionId} not sent: {error}");
        await TrySendAsync(new PtyConversationImageMessage
        {
            PtySessionId = ptySessionId, Image = name, MimeType = mimeType, Data = data, Error = error,
        }, ct);
    }

    /// <summary>agy titles a conversation once its first turn ended: sent once, like claude's ai-title.</summary>
    private async Task ReportAntigravityTitleAsync(string ptySessionId, string cliSessionId, CancellationToken ct)
    {
        if (_antigravity is null
            || !_ptyCliSessions.TryGetValue(ptySessionId, out var session)
            || session.Provider != "agy" || session.CliSessionId != cliSessionId || session.Title is not null
            || _antigravity.Title(cliSessionId) is not { } title
            || !_ptyCliSessions.TryUpdate(ptySessionId, session with { Title = title }, session))
            return;
        Log($"agy title for {cliSessionId} ({title.Length} chars)");
        await TrySendAsync(new PtyCliSessionTitledMessage
        {
            PtySessionId = ptySessionId,
            CliSessionId = cliSessionId,
            Title = title,
        }, ct);
    }

    private void RecordCliLaunch(string ptySessionId, FifoNotification.CliLaunched launched)
    {
        Log($"CLI launched in PTY {ptySessionId}: provider={launched.Provider} cwd={launched.Cwd} pid={launched.Pid}");
        // A new CLI in the terminal: the session it ran before (if any) is over, and its own is not known yet
        _ptyCliSessions.TryRemove(ptySessionId, out _);
        StopCodexTurnWatch(ptySessionId);
        _ptyCliLaunches[ptySessionId] = launched.Provider;
        RunInBackground("cli launched", () => TrySendAsync(
            new PtyCliLaunchedMessage { PtySessionId = ptySessionId, Provider = launched.Provider }, CancellationToken.None));

        LaunchObservation? observation = null;
        if (launched.Pid is { } launchedPid
            && launched.Provider == "codex"
            && ProcessOpenFiles.IsSupported())
        {
            observation = new LaunchObservation();
            var watched = observation;
            RunInBackground("codex rollout watch", () => WatchCodexLaunchAsync(ptySessionId, launchedPid, watched));
        }
        var at = DateTimeOffset.UtcNow;
        _usageCollector.RecordCliLaunch(ptySessionId, launched.Provider, launched.Cwd, at, observation);

        if (launched.Provider == "codex" && _codexRollouts is not null
            && _ptyFifoReaders.TryGetValue(ptySessionId, out var reader))
        {
            // Read now: the reader is disposed when the PTY ends, maybe before the task starts
            var readerToken = reader.Token;
            RunInBackground("codex session id", () => AnnounceCodexSessionAsync(ptySessionId, launched.Cwd, at, observation, readerToken));
        }
    }

    /// <summary>How many times a launched CLI's environment is read while it is empty or unreadable.</summary>
    private const int EnvironmentReads = 5;

    /// <summary>
    /// Watches the rollouts a codex launch holds open, until its process exits, whatever happens to the PTY. Only a
    /// process of this very PTY is watched: a forged pid could otherwise attribute another PTY's rollout to this run.
    /// Without proof the observation stays empty and never complete, which the harvester and the session announcement
    /// treat as a launch that cannot be watched: they fall back to cwd + launch time.
    /// </summary>
    private async Task WatchCodexLaunchAsync(string ptySessionId, int pid, LaunchObservation observation)
    {
        // The launcher announces the pid right after starting it, maybe while the CLI is still in its execve.
        var (match, bytesRead) = await ProcessEnvironment.CheckAsync(
            pid, "SIDEHUB_PTY_SESSION_ID", ptySessionId, EnvironmentReads, TimeSpan.FromMilliseconds(100));

        if (match == ProcessEnvironment.Match.Expected)
        {
            await observation.WatchAsync(
                () => ProcessOpenFiles.Find(pid, CodexRolloutHarvester.IsRolloutPath),
                CancellationToken.None);
        }
        else if (match == ProcessEnvironment.Match.Other)
        {
            Log($"SECURITY: pid {pid} announced on PTY {ptySessionId} is not a process of that PTY; not watched");
        }
        else if (!Directory.Exists($"/proc/{pid}"))
        {
            Log($"CLI pid {pid} of PTY {ptySessionId} exited before its environment could be read; not watched");
        }
        else
        {
            var environ = bytesRead < 0 ? "unreadable" : $"{bytesRead} bytes";
            Log($"SECURITY: pid {pid} announced on PTY {ptySessionId} has no readable environment after {EnvironmentReads} reads (environ: {environ}); not watched");
        }
    }

    /// <summary>How long a codex launch is matched to its rollout: codex only writes one once the conversation starts.</summary>
    private static readonly TimeSpan CodexSessionSearch = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Codex takes no pre-set session id: tie the launch to its rollout so the PTY can resume it later
    /// (<c>codex resume &lt;id&gt;</c>). The rollout its process holds open for writing is proof, if it started with the
    /// launch or was written since (<see cref="CodexRolloutHarvester.SessionOfLaunch"/>); failing that (Windows, or a pid
    /// that cannot be watched), the one new rollout of that directory, when no other codex launch there is still
    /// waiting for its own.
    /// </summary>
    private async Task AnnounceCodexSessionAsync(
        string ptySessionId, string cwd, DateTimeOffset at, LaunchObservation? observation, CancellationToken ct)
    {
        var launch = new object();
        _pendingCodexLaunches[launch] = cwd;
        try
        {
            while (DateTimeOffset.UtcNow < at + CodexSessionSearch)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                var rollout = observation is null ? null : CodexRolloutHarvester.SessionOfLaunch(observation.Files, at);
                if (rollout is null && observation?.IsComplete == true)
                    return; // codex exited without starting or resuming a session
                if (rollout is null && _pendingCodexLaunches.Values.Count(c => c == cwd) == 1)
                {
                    var fresh = _codexRollouts!.SessionsStartedIn(cwd, at)
                        .Where(p => !_announcedCodexRollouts.ContainsKey(Path.GetFileName(p)))
                        .ToList();
                    if (fresh.Count == 1)
                        rollout = fresh[0];
                }
                if (rollout is null || CodexRolloutHarvester.SessionIdOf(rollout) is not { } cliSessionId)
                    continue;

                _announcedCodexRollouts[Path.GetFileName(rollout)] = 0;
                await RecordCliSessionAsync(ptySessionId, new FifoNotification.CliSessionStarted("codex", cliSessionId), ct);
                return;
            }
        }
        finally
        {
            _pendingCodexLaunches.TryRemove(launch, out _);
        }
    }

    /// <summary>How often the rollout of a codex session is read for the start and end of its turns.</summary>
    private static readonly TimeSpan CodexTurnPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Follows the state of the PTY's codex session in its rollout (<see cref="CodexTurnState"/>) until its CLI exits, the
    /// PTY ends or another session starts in it.
    /// </summary>
    private void StartCodexTurnWatch(string ptySessionId, string cliSessionId)
    {
        StopCodexTurnWatch(ptySessionId);
        if (_codexRollouts is null || !_ptyFifoReaders.TryGetValue(ptySessionId, out var reader))
            return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(reader.Token);
        _codexTurnWatches[ptySessionId] = cts;
        // Read now: StopCodexTurnWatch may dispose cts before the task starts
        var token = cts.Token;
        RunInBackground("codex turns", () => WatchCodexTurnsAsync(ptySessionId, cliSessionId, token));
    }

    private void StopCodexTurnWatch(string ptySessionId)
    {
        if (!_codexTurnWatches.TryRemove(ptySessionId, out var cts)) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private async Task WatchCodexTurnsAsync(string ptySessionId, string cliSessionId, CancellationToken ct)
    {
        JsonlTail? rollout = null;
        string? reported = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (rollout is null && _codexRollouts!.SessionFiles(_workingDirectory, cliSessionId).FirstOrDefault() is { } path)
                    rollout = new JsonlTail(path, CodexTurnState.MaxLineBytes);
                if (rollout is not null && CodexTurnState.Of(rollout.ReadNewLines()) is { } state && state != reported)
                {
                    reported = state;
                    await ReportCliStateAsync(ptySessionId, new FifoNotification.CliStateChanged("codex", state, cliSessionId), ct);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Rollout moved or unreadable: looked for again, read from its start
                rollout = null;
            }
            await Task.Delay(CodexTurnPollInterval, ct);
        }
    }

    private bool IsCurrentCliSession(string ptySessionId, string provider, string cliSessionId) =>
        _ptyCliSessions.TryGetValue(ptySessionId, out var current) && current.Provider == provider && current.CliSessionId == cliSessionId;

    private async Task RecordCliSessionAsync(string ptySessionId, FifoNotification.CliSessionStarted started, CancellationToken ct)
    {
        var (provider, cliSessionId) = (started.Provider, started.CliSessionId);
        Log($"CLI session started in PTY {ptySessionId}: provider={provider} cliSessionId={cliSessionId}");
        _usageCollector.RecordCliSession(ptySessionId, provider, cliSessionId);
        _reviews.RecordCliSession(ptySessionId, provider, cliSessionId);
        _cliSessionUsage.SessionStarted(ptySessionId, provider, cliSessionId,
            _ptyCwd.TryGetValue(ptySessionId, out var cwd) ? cwd : _workingDirectory);
        _ptyCliSessions[ptySessionId] = new PtyCliSession(provider, cliSessionId);
        _ptyCliLaunches.TryRemove(ptySessionId, out _);
        NoteSessionBase(ptySessionId);
        if (provider == "codex")
            StartCodexTurnWatch(ptySessionId, cliSessionId);
        else
            StopCodexTurnWatch(ptySessionId);
        await SendAsync(new PtyCliSessionStartedMessage
        {
            PtySessionId = ptySessionId,
            Provider = provider,
            CliSessionId = cliSessionId,
        }, ct);

        // For Claude, watch the project JSONL for an ai-title line and
        // forward it as a tab-label suggestion.
        if (provider == "claude")
            StartClaudeTitleWatcher(ptySessionId, cliSessionId, ct);
    }

    /// <summary>
    /// Watch the Claude project JSONL for an "ai-title" line. Claude writes
    /// something like {"type":"ai-title","aiTitle":"...","sessionId":"..."}
    /// shortly after the first user message. The file lives at
    /// <c>$HOME/.claude/projects/&lt;cwd-with-slashes-as-dashes&gt;/&lt;cliSessionId&gt;.jsonl</c>.
    /// First match wins: we emit a single PtyCliSessionTitledMessage then
    /// dispose the watcher.
    /// </summary>
    private void StartClaudeTitleWatcher(string ptySessionId, string cliSessionId, CancellationToken ct)
    {
        // The id names the watched file: only a UUID (see FifoNotification) may reach Path.Combine.
        if (!FifoNotification.IsValidCliSessionId(cliSessionId))
            return;
        // Each watcher is a task and a FileSystemWatcher: a terminal flooding the FIFO with ids must not pile them up.
        var prefix = ptySessionId + ":";
        if (_claudeTitleWatchers.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal)) >= MaxClaudeTitleWatchersPerPty)
        {
            Log($"SECURITY: PTY {ptySessionId} already has {MaxClaudeTitleWatchersPerPty} ai-title watchers; none added for {cliSessionId}");
            return;
        }

        if (!_ptyCwd.TryGetValue(ptySessionId, out var cwd) || string.IsNullOrEmpty(cwd))
        {
            Log($"No cwd recorded for PTY {ptySessionId}; skipping ai-title watcher for {cliSessionId}");
            return;
        }

        var projectsRoot = _sandboxes.Current(ptySessionId) is null ? ClaudeProjectPaths.ProjectsRoot() : _sandboxes.ClaudeProjects;
        if (projectsRoot is null)
        {
            Log($"No HOME available; skipping ai-title watcher for {cliSessionId}");
            return;
        }

        var projectDir = ClaudeProjectPaths.ProjectDirectory(projectsRoot, cwd);
        var jsonlPath = Path.Combine(projectDir, cliSessionId + ".jsonl");
        var watcherKey = ptySessionId + ":" + cliSessionId;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_claudeTitleWatchers.TryAdd(watcherKey, cts))
        {
            cts.Dispose();
            return; // Already watching.
        }
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // Best effort: ensure the directory exists. If it doesn't show up
                // within the lifetime of the PTY, we just give up at PTY exit.
                while (!token.IsCancellationRequested && !Directory.Exists(projectDir))
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), token); }
                    catch (OperationCanceledException) { return; }
                }
                if (token.IsCancellationRequested) return;

                using var watcher = new FileSystemWatcher(projectDir, cliSessionId + ".jsonl")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true,
                };

                var emitted = false;
                // Read from where the previous scan stopped: the poll below must not re-read the whole transcript.
                var transcript = new JsonlTail(jsonlPath, MaxClaudeTitleLineBytes);
                async Task TryEmitAsync()
                {
                    if (emitted || token.IsCancellationRequested) return;
                    string? title;
                    lock (transcript) title = TryReadClaudeTitle(transcript);
                    if (string.IsNullOrEmpty(title)) return;
                    emitted = true;
                    // Not the title itself: Claude derives it from the prompt.
                    Log($"Claude ai-title for {cliSessionId} ({title.Length} chars)");
                    if (_ptyCliSessions.TryGetValue(ptySessionId, out var cliSession) && cliSession.CliSessionId == cliSessionId)
                        _ptyCliSessions.TryUpdate(ptySessionId, cliSession with { Title = title }, cliSession);
                    try
                    {
                        await SendAsync(new PtyCliSessionTitledMessage
                        {
                            PtySessionId = ptySessionId,
                            CliSessionId = cliSessionId,
                            Title = title!,
                        }, token);
                    }
                    catch (Exception ex)
                    {
                        Log($"Failed to send pty.cli-session-titled for {cliSessionId}: {ex.Message}");
                    }
                    // Dispose ourselves: title is single-shot.
                    if (_claudeTitleWatchers.TryRemove(watcherKey, out var ownCts))
                    {
                        try { ownCts.Cancel(); } catch { }
                        ownCts.Dispose();
                    }
                }

                FileSystemEventHandler handler = (_, _) => _ = TryEmitAsync();
                watcher.Changed += handler;
                watcher.Created += handler;

                // Initial scan in case the line was already written before the
                // watcher attached.
                await TryEmitAsync();

                // Poll fallback: FileSystemWatcher on Linux can miss events on
                // certain filesystems (tmpfs, network mounts). A slow poll every
                // 3s catches anything the kernel notifications miss without
                // burning CPU.
                while (!token.IsCancellationRequested && !emitted)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(3), token); }
                    catch (OperationCanceledException) { break; }
                    await TryEmitAsync();
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Log($"Claude title watcher for {cliSessionId} crashed: {ex.Message}");
            }
        }, token);
    }

    /// <summary>Scan the lines appended to a Claude project JSONL file since the last call for the first
    /// ai-title line and return the title string, or null if absent / unreadable.</summary>
    private static string? TryReadClaudeTitle(JsonlTail transcript)
    {
        try
        {
            foreach (var line in transcript.ReadNewLines())
            {
                if (line.Length < 20) continue;
                if (line.IndexOf("\"ai-title\"", StringComparison.Ordinal) < 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (!root.TryGetProperty("type", out var typeP)) continue;
                    if (typeP.GetString() != "ai-title") continue;
                    if (!root.TryGetProperty("aiTitle", out var titleP)) continue;
                    var title = titleP.GetString();
                    if (!string.IsNullOrWhiteSpace(title))
                        return title.Trim();
                }
                catch (JsonException) { /* skip malformed line */ }
            }
        }
        catch (IOException) { /* file may be mid-write, retry on next event */ }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var reconnectAttempts = 0;
        // Connected or not: a snapshot taken while disconnected is queued and replayed at the next connection.
        _cliSessionUsageTimer ??= new Timer(
            _ =>
            {
                RunInBackground("periodic cli-session.usage", () => _cliSessionUsage.ReportChangedAsync(ct));
                // codex says nothing when a turn stops on its limit: its rollout does
                foreach (var (sid, session) in _ptyCliSessions)
                    if (session.Provider == "codex")
                        RunInBackground("codex limit", () => CheckCodexLimitAsync(sid, session.CliSessionId, ct));
            },
            null, CliSessionUsageCollector.ReportInterval, CliSessionUsageCollector.ReportInterval);
        _rebootCheckTimer ??= new Timer(
            _ => RunInBackground("reboot check", async () =>
            {
                if (_connectedAt != default && _reportedSupervised is { } reported && AgentService.StartsAfterReboot(_workingDirectory) != reported)
                    await SendConnectedMessageAsync(ct);
            }),
            null, RebootCheckInterval, RebootCheckInterval);
        // Docker started, installed or stopped meanwhile
        _sandboxCheckTimer ??= new Timer(
            _ => RunInBackground("sandbox check", () => RefreshSandboxAsync(askAgain: false, ct)), null, TimeSpan.Zero, RebootCheckInterval);
        // Logged in from another agent of this machine: said soon, or its user would be asked to log in again here
        _sandboxLoginTimer ??= new Timer(_ =>
        {
            if (_sandboxes.LoginMoved)
                RunInBackground("sandbox login", () => RefreshSandboxAsync(askAgain: true, ct));
        }, null, SandboxLoginInterval, SandboxLoginInterval);
        RunInBackground("sandbox leftovers", () => _sandboxes.CleanLeftoversAsync(ct));
        RunInBackground("startup checks", () => ReportStartupProblemsAsync(ct));

        while (!ct.IsCancellationRequested)
        {
            // Cleared each attempt so a failed handshake (e.g. 401) never counts as a stable connection
            _connectedAt = default;
            ReportConnection(connected: false);

            try
            {
                _ws = new ClientWebSocket();
                _ws.Options.SetRequestHeader("Authorization", $"Bearer {_config.AgentToken}");
                _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                // Keeps the handshake's HTTP status: a 401 is a rejected token, not an unreachable backend
                _ws.Options.CollectHttpResponseDetails = true;

                Log($"Connecting to {MaskUrl(_config.SidehubUrl!)}...");
                await ConnectAsync(_ws, ct);
                Log("Connected");

                _connectedAt = DateTime.UtcNow;
                _everConnected = true;
                ReportConnection(connected: true);

                await SendConnectedMessageAsync(ct);
                // The backend asks again for the PTYs still looked at in Conversation mode, and for the browsers watched
                StopAllConversationWatches();
                StopAllBrowserWatches();
                await ReportAlivePtySessionsAsync(ct);
                await ReplayHeldRunEndsAsync(ct);
                RunInBackground("pending run.usage replay", () => _usageCollector.ReplayPendingAsync(ct));
                RunInBackground("pending review.changes replay", () => _reviews.ReplayPendingAsync(ct));
                RunInBackground("review purge", () => _reviews.PurgeIfDueAsync(ct));
                RunInBackground("pending run.captures replay", () => _testCaptures.ReplayPendingAsync(ct));
                RunInBackground("test captures purge", () => Task.Run(_testCaptures.PurgeIfDue, ct));
                RunInBackground("peer review checkouts purge", () => _peerReviews.PurgeLeftoversAsync(ct));
                RunInBackground("pending cli-session.usage replay", () => _cliSessionUsage.ReplayPendingAsync(ct));
                _outgoing.Start(ct);
                _defaultBranchTip.Start(ct);
                _gitPlaces.Start(ct);
                if (_updates is not null)
                    RunInBackground("update outcome", _updates.OnConnectedAsync);
                StartHeartbeat(ct);
                StartPtyReaper();

                Log("Waiting for commands...");
                await ReceiveLoopAsync(ct);
            }
            // Only a real shutdown request stops the loop: _ws.Abort() (heartbeat watchdog) makes the pending
            // ReceiveAsync throw OperationCanceledException("Aborted") too, and that must reconnect, not exit.
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Log("Shutting down...");
                break;
            }
            catch (Exception ex)
            {
                Log($"Error: {ex.Message}");
                StopHeartbeat();
                StopPtyReaper();
                ReportConnection(connected: false);

                // The handshake failed and the agent never got through since it started: likely a broken install
                if (_connectedAt == default && !_everConnected && _diagnostics is not null)
                {
                    var (reason, detail) = DiagnosticReporter.ClassifyConnectFailure(ex, _ws?.HttpStatusCode ?? 0);
                    _diagnostics.Report(reason, detail);
                }

                // Only reset backoff if connection was stable for at least 60 seconds
                var connectionDuration = _connectedAt == default ? 0 : (DateTime.UtcNow - _connectedAt).TotalMilliseconds;
                if (connectionDuration >= StableConnectionThresholdMs)
                {
                    reconnectAttempts = 0;
                }

                var delay = CalculateReconnectDelay(reconnectAttempts);
                reconnectAttempts++;

                Log($"Reconnecting in {delay}ms (attempt {reconnectAttempts}, was connected {connectionDuration / 1000:F0}s)...");
                try
                {
                    await Task.Delay(delay, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                StopHeartbeat();
                StopPtyReaper();
                // The pages' sessions went with the connection: they open theirs again, the servers stay
                _lsp.CloseAll();
                _outgoing.Stop();
                _defaultBranchTip.Stop();
                _gitPlaces.Stop();
                if (_ws != null)
                {
                    if (_ws.State == WebSocketState.Open)
                    {
                        try
                        {
                            // Bounded like the connection attempt: a peer that is gone never answers the close
                            using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", closing.Token);
                        }
                        catch
                        {
                            // Ignore close errors
                        }
                    }
                    _ws.Dispose();
                    _ws = null;
                }
            }
        }
    }

    /// <summary>
    /// One connection attempt, given up after <see cref="ConnectTimeout"/>: the caller then reconnects with its backoff.
    /// Only the daemon's own stop request ends as a cancellation.
    /// </summary>
    private async Task ConnectAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(ConnectTimeout);
        try
        {
            // WaitAsync: the attempt ends at the timeout even where the handshake does not observe its cancellation
            await ws.ConnectAsync(new Uri(_config.SidehubUrl!), attempt.Token).WaitAsync(attempt.Token);
        }
        catch (Exception) when (attempt.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Connection attempt timed out after {ConnectTimeout.TotalSeconds:0.#} s");
        }
    }

    /// <summary>
    /// Says in the health file since when this agent runs without its connection, for <c>status</c> and <c>doctor</c>:
    /// from the outside, its process looks the same connected or not.
    /// </summary>
    private void ReportConnection(bool connected)
    {
        if (connected == (_connectingSince is null)) return;
        _connectingSince = connected ? null : DateTime.UtcNow;
        _updates?.ReportConnection(this, _displayName, _connectingSince);
    }

    /// <summary>Logs and reports what <see cref="StartupChecks"/> found wrong on this machine (once per process).</summary>
    private async Task ReportStartupProblemsAsync(CancellationToken ct)
    {
        foreach (var problem in await StartupChecks.RunOnceAsync(ct))
        {
            Log($"Startup check failed ({problem.Reason}): {problem.Detail}");
            if (_diagnostics is not null)
                await _diagnostics.ReportAsync(problem.Reason, problem.Detail);
        }
    }

    private async Task SendConnectedMessageAsync(CancellationToken ct)
    {
        var defaultShell = SystemInfoProvider.GetDefaultShell();
        var availableShells = SystemInfoProvider.GetAvailableShells();
        Log($"OS: {SystemInfoProvider.GetOsPlatform()}, Default shell: {defaultShell}, Available: [{string.Join(", ", availableShells)}]");
        var cliVersions = VersionInfo.CachedCliVersions;
        Log($"Agent version: {VersionInfo.AgentVersion}, CLIs: " + (cliVersions is null
            ? "probing"
            : $"[{string.Join(", ", cliVersions.Select(v => $"{v.Key} {v.Value}{LoginLabel(v.Key)}"))}]"));

        var supervised = AgentService.StartsAfterReboot(_workingDirectory);
        _reportedSupervised = supervised;
        var message = new AgentConnectedMessage
        {
            AgentId = _config.AgentId!,
            WorkspaceId = _config.WorkspaceId!,
            Capabilities = _config.Capabilities!,
            DefaultShell = defaultShell,
            AvailableShells = availableShells,
            RootPath = _workingDirectory,
            AgentVersion = VersionInfo.AgentVersion,
            CliVersions = cliVersions,
            CliAuth = VersionInfo.CachedCliAuth,
            CliAccounts = VersionInfo.CachedCliAccounts,
            CliBilling = VersionInfo.CachedCliBilling,
            CliAccountKeys = VersionInfo.CachedCliAccountKeys,
            DefaultBranch = await ReadDefaultBranchAsync(),
            InstallId = SelfUpdate.InstallId(SelfUpdate.Support.InstallDirectory ?? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)),
            MachineName = Environment.MachineName,
            Os = SelfUpdate.Os,
            Arch = SelfUpdate.Arch,
            SelfUpdate = (_updates?.Support ?? SelfUpdate.Support).Message(),
            Supervised = supervised,
            ResumedFromSleepAt = _resumedFromSleepAt,
            Sandbox = _sandboxes.State,
        };
        await SendAsync(message, ct);

        // agent.connected is an idempotent state report: re-send it once the CLI versions are known.
        if (cliVersions is null)
            RunInBackground("CLI version probe", async () =>
            {
                await VersionInfo.GetCliVersionsAsync(ct);
                await SendConnectedMessageAsync(ct);
            });
    }

    private static string LoginLabel(string cli)
    {
        if (VersionInfo.CachedCliAuth?.TryGetValue(cli, out var loggedIn) != true)
            return "";
        if (!loggedIn)
            return " (not logged in)";
        if (VersionInfo.CachedCliAccounts?.GetValueOrDefault(cli) is { Login: { } login } account)
            return $" (logged in as {login}{(account.Plan is { } plan ? $", {plan}" : "")})";
        return VersionInfo.CachedCliBilling?.GetValueOrDefault(cli) is { } billing
            ? $" (logged in, {billing.Mode}{(billing.Plan is { } subscription ? $" {subscription}" : "")})"
            : " (logged in)";
    }

    /// <summary>The default branch of the repository the agent serves (its <c>origin/HEAD</c>), null when unknown.</summary>
    private async Task<string?> ReadDefaultBranchAsync()
    {
        try
        {
            return await GitRepository.OpenAsync(_workingDirectory) is { } repository
                ? await repository.RemoteDefaultBranchAsync()
                : null;
        }
        catch (Exception ex)
        {
            Log($"Default branch not read: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// A terminal closed: a CLI that was not logged in may be now (the user ran <c>/login</c> or <c>codex login</c> in
    /// it), and a run that failed may have lost its CLI's login on the way. Probed again in those two cases, and
    /// reported when it changed. Only a terminal of the user makes a CLI that a run found logged out believed again.
    /// </summary>
    private void RefreshCliAuthAfterTerminal(bool afterFailedRun, bool userTerminal, CancellationToken ct) =>
        RunInBackground("CLI login probe", async () =>
        {
            if (await VersionInfo.RefreshCliAuthAsync(always: afterFailedRun, statusTrusted: userTerminal, ct))
                await SendConnectedMessageAsync(ct);
        });

    /// <summary>Whether a sandbox can start here, reported again when it changed.</summary>
    private async Task RefreshSandboxAsync(bool askAgain, CancellationToken ct)
    {
        if (await _sandboxes.RefreshStateAsync(askAgain, ct) && _connectedAt != default)
            await SendConnectedMessageAsync(ct);
    }

    /// <summary>The commits of the terminal's sandbox join the queue's branch, before the review's photo of it. When they
    /// cannot, the round says so instead of showing no change.</summary>
    private async Task BringBackSandboxAsync(string ptySessionId)
    {
        if (_sandboxes.Current(ptySessionId) is { Login: false })
            NoteSandboxReturn(ptySessionId, await _sandboxes.BringBackAsync(ptySessionId, CancellationToken.None));
    }

    private void NoteSandboxReturn(string ptySessionId, string? problem)
    {
        if (problem is not null)
            Log($"Sandbox {ptySessionId}: its commits are not in the queue's branch ({problem})");
        if (_reviews.HasOpenRound(ptySessionId))
            _reviews.SetFailure(ptySessionId, problem is null ? null : ReviewErrors.SandboxNotReturned);
    }

    private void StartHeartbeat(CancellationToken ct)
    {
        _missedHeartbeatAcks = 0;
        _sleepWatch = SleepWatch.StartNow();

        _heartbeatTimer = new Timer(
            async _ =>
            {
                // Back from a sleep: the socket went silent without closing, the backend has already let it go
                if (_sleepWatch?.Tick() is { } slept)
                {
                    _resumedFromSleepAt = DateTime.UtcNow;
                    Log($"machine was asleep for {slept.TotalSeconds:F0}s, reconnecting now");
                    _ws?.Abort();
                    return;
                }
                if (_ws?.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    try
                    {
                        _missedHeartbeatAcks++;
                        if (_missedHeartbeatAcks > MaxMissedHeartbeatAcks)
                        {
                            Log($"No heartbeat ACK received for {MaxMissedHeartbeatAcks} consecutive heartbeats, forcing reconnection");
                            _ws?.Abort();
                            return;
                        }

                        await SendAsync(new AgentHeartbeatMessage(), ct);
                    }
                    catch (Exception ex)
                    {
                        Log($"Heartbeat failed: {ex.Message}");
                    }
                }
            },
            null,
            HeartbeatIntervalMs,
            HeartbeatIntervalMs
        );
    }

    private void StopHeartbeat()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
    }

    private void StartPtyReaper()
    {
        _ptyReaperTimer = new Timer(
            async _ =>
            {
                await ExpirePendingFileWritesAsync(CancellationToken.None);
                var now = DateTime.UtcNow;
                foreach (var (sid, lastActivity) in _ptyLastActivity)
                {
                    if (IsBackendManagedPtySession(sid))
                        continue;
                    DateTime? lastOutput = _ptyLastOutput.TryGetValue(sid, out var output) ? output : null;
                    var cliState = _cliStates.Current(sid)?.State;
                    if (IdlePtyPolicy.ShouldReap(now, lastActivity, lastOutput, cliState, _reviews.HasOpenRound(sid)))
                    {
                        if (_ptySessions.TryRemove(sid, out var session))
                        {
                            _ptyLastActivity.TryRemove(sid, out DateTime _);
                            _ptyLastOutput.TryRemove(sid, out DateTime _);
                            Log($"Reaping idle PTY session {sid} (last input {MinutesAgo(now, lastActivity)}, "
                                + $"last output {(lastOutput is { } o ? MinutesAgo(now, o) : "never")}, CLI state {cliState ?? "none"})");
                            try { await session.Executor.DisposeAsync(); } catch { }
                            CleanupNotifyFifo(sid);
                            // DisposeAsync doesn't fire the executor's exit callback, so tell the
                            // backend explicitly, otherwise it keeps reporting the session as
                            // running and frontends reattach to a dead PTY (blank terminal).
                            try { await SendAsync(new PtyExitedMessage { ExitCode = 0, PtySessionId = sid }, CancellationToken.None); } catch { }
                            HarvestFinalUsage(sid, "reaped", TimeSpan.FromSeconds(2));
                        }
                    }
                }
            },
            null,
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(5)
        );
    }

    private static string MinutesAgo(DateTime now, DateTime at) => $"{(int)(now - at).TotalMinutes}min ago";

    private void StopPtyReaper()
    {
        _ptyReaperTimer?.Dispose();
        _ptyReaperTimer = null;
    }

    private static bool IsBackendManagedPtySession(string ptySessionId) =>
        BackendManagedPtyPrefixes.Any(prefix => ptySessionId.StartsWith(prefix, StringComparison.Ordinal));

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[4096];
        var messageBuffer = new List<byte>();

        while (_ws?.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await _ws.ReceiveAsync(buffer, ct);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                Log("Server closed connection");
                break;
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                messageBuffer.AddRange(buffer.Take(result.Count));

                if (messageBuffer.Count > MaxWebSocketMessageSize)
                {
                    Log($"Message exceeded {MaxWebSocketMessageSize / (1024 * 1024)}MB limit, closing connection");
                    messageBuffer.Clear();
                    if (_ws?.State == WebSocketState.Open)
                        await _ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", ct);
                    break;
                }

                if (result.EndOfMessage)
                {
                    var json = Encoding.UTF8.GetString(messageBuffer.ToArray());
                    messageBuffer.Clear();
                    await HandleMessageAsync(json, ct);
                }
            }
        }
    }

    private async Task HandleMessageAsync(string json, CancellationToken ct)
    {
        try
        {
            var message = JsonSerializer.Deserialize<IncomingMessage>(json, _jsonOptions);
            if (message == null) return;

            // The PTY session id names files (notification FIFO) and keys every PTY structure:
            // anything but a plain id is refused before reaching a handler. Absent = legacy single PTY.
            if (!string.IsNullOrEmpty(message.PtySessionId) && !NotifyFifo.IsValidPtySessionId(message.PtySessionId))
            {
                Log($"SECURITY: refused {message.Type} with an invalid ptySessionId ({message.PtySessionId.Length} chars)");
                return;
            }

            // Slow handlers (command.execute, pty.start, file.write.end) run off the receive
            // loop: awaiting them here would stop heartbeat ACKs from being read and trigger
            // a false reconnection. Light PTY messages stay inline to keep keystroke order.
            switch (message.Type)
            {
                case "command.execute":
                    RunInBackground("command.execute", () => HandleCommandExecuteAsync(message, ct));
                    break;
                case "pty.start":
                    await DispatchPtyAsync(message, () => HandlePtyStartAsync(message, ct), runInBackground: true);
                    break;
                case "pty.input":
                    await DispatchPtyAsync(message, () => HandlePtyInputAsync(message, ct));
                    break;
                case "pty.resize":
                    await DispatchPtyAsync(message, () => { HandlePtyResize(message); return Task.CompletedTask; });
                    break;
                case "pty.stop":
                    await DispatchPtyAsync(message, () => HandlePtyStopAsync(message));
                    break;
                case "pty.history.request":
                    await HandlePtyHistoryRequestAsync(message, ct);
                    break;
                case "pty.conversation.watch":
                    HandleConversationWatch(message, ct);
                    break;
                case "pty.browser.watch":
                    HandleBrowserWatch(message, ct);
                    break;
                case "pty.browser.still.request":
                    RunInBackground("pty.browser.still.request", () => HandleBrowserStillRequestAsync(message, ct));
                    break;
                // The backend recorded a secret a run of a test execution just set (`sidehub-cli test value set --secret`).
                // It comes from the backend and not from the terminal: a CLI may hide the notification FIFO from the
                // commands it runs (claude 2.1 does), and the backend is the one that knows the value is a secret.
                case "pty.mask-secret":
                    if (message.PtySessionId is { Length: > 0 } maskedPty && message.Value is { Length: > 0 and <= MaxMaskedSecretLength } secret)
                        MaskInPty(maskedPty, secret);
                    break;
                case "pty.conversation.image":
                    RunInBackground("conversation-image", () => HandleConversationImageAsync(message, ct));
                    break;
                case "review.round-start":
                    RunInBackground("review.round-start", () => HandleReviewRoundStartAsync(message, ct));
                    break;
                case "review.round-end":
                    RunInBackground("review.round-end", () => HandleReviewRoundEndAsync(message, ct));
                    break;
                case "review.diff.request":
                    RunInBackground("review.diff.request", () => HandleReviewDiffRequestAsync(message, ct));
                    break;
                case "review.capture.request":
                    RunInBackground("review.capture.request", () => HandleReviewCaptureRequestAsync(message, ct));
                    break;
                case "run.capture.request":
                    RunInBackground("run.capture.request", () => HandleRunCaptureRequestAsync(message, ct));
                    break;
                case "test.script.request":
                    RunInBackground("test.script.request", () => HandleTestScriptRequestAsync(message, ct));
                    break;
                case "files.list.request":
                    RunInBackground("files.list.request", () => HandleFilesListRequestAsync(message, ct));
                    break;
                case "files.read.request":
                    RunInBackground("files.read.request", () => HandleFilesReadRequestAsync(message, ct));
                    break;
                case "files.changes.request":
                    RunInBackground("files.changes.request", () => HandleFilesChangesRequestAsync(message, ct));
                    break;
                case "files.search.request":
                    RunInBackground("files.search.request", () => HandleFilesSearchRequestAsync(message, ct));
                    break;
                // A page of the explorer talks to a language server (lot 4). Inline, to keep each session's order: the
                // manager queues the messages and starts the server off the loop.
                case "lsp.open":
                    if (message.LspSessionId is { Length: > 0 and <= 64 } openedLsp)
                        _lsp.Open(openedLsp, message.Server, message.PtySessionId);
                    break;
                case "lsp.message":
                    if (message.LspSessionId is { Length: > 0 } lspSession && message.Data is { } lspData)
                        _lsp.Message(lspSession, lspData);
                    break;
                case "lsp.close":
                    if (message.LspSessionId is { Length: > 0 } closedLsp)
                        _lsp.Close(closedLsp);
                    break;
                case "prerequisites.check":
                    RunInBackground("prerequisites.check", () => HandlePrerequisitesCheckAsync(message, ct));
                    break;
                case "cli-session.conversation.request":
                    RunInBackground("cli-session.conversation.request", () => HandleCliSessionConversationRequestAsync(message, ct));
                    break;
                case "git.push.request":
                    RunInBackground("git.push.request", () => HandleGitPushRequestAsync(message, ct));
                    break;
                // A local test execution is over (finished, canceled or in error): its application is stopped, and a
                // start of it still waiting gives up. Off the loop: killing its processes takes a moment.
                case "task.worktree.status.request":
                    RunInBackground("task.worktree.status.request", () => HandleTaskWorktreeStatusRequestAsync(message, ct));
                    break;
                case "task.handoff.request":
                    RunInBackground("task.handoff.request", () => HandleTaskHandoffRequestAsync(message, ct));
                    break;
                case "task.worktrees.active":
                    RunInBackground("task.worktrees.active", () => HandleTaskWorktreesActiveAsync(message, ct));
                    break;
                case "test.app.stop":
                    if (Guid.TryParse(message.ExecutionId, out var endedExecution))
                        RunInBackground("test.app.stop", () => _testApp.StopAsync(endedExecution, "its execution is over"));
                    else
                        Log("test.app.stop ignored: executionId is required");
                    break;
                case "file.write.start":
                    await HandleFileWriteStartAsync(message, ct);
                    break;
                case "file.write.chunk":
                    await HandleFileWriteChunkAsync(message, ct);
                    break;
                case "file.write.end":
                    // start/chunk only touch _pendingFileWrites and stay inline so every
                    // chunk lands before its end; the decode + disk write + paste is offloaded.
                    RunInBackground("file.write.end", () => HandleFileWriteEndAsync(message, ct));
                    break;
                case "terminal.attachment.enqueue":
                    await HandleTerminalAttachmentAsync(message, ct);
                    break;
                case "agent.update":
                    RunInBackground("agent.update", () => HandleAgentUpdateAsync(message, ct));
                    break;
                case "agent.update.now":
                    if (_updates is not null)
                        RunInBackground("agent.update.now", () => _updates.NowAsync(message.RequestId));
                    break;
                case "agent.update.cancel":
                    if (_updates is not null)
                        RunInBackground("agent.update.cancel", () => _updates.CancelAsync(this, message.RequestId, ct));
                    break;
                case "agent.heartbeat.ack":
                    _missedHeartbeatAcks = 0;
                    break;
                case "agent.connected":
                    // Connection confirmed by server, no action needed
                    break;
                case "server.ping":
                    // Server keepalive ping - no response needed, just keeps the connection alive
                    break;
                default:
                    Log($"Unknown message type: {message.Type}");
                    break;
            }
        }
        catch (JsonException ex)
        {
            Log($"Invalid JSON received: {ex.Message}");
        }
    }

    private Task HandleAgentUpdateAsync(IncomingMessage message, CancellationToken ct)
    {
        if (_updates is not null)
            return _updates.RequestAsync(this, message.RequestId, message.Version, message.Tag, message.Mode, ct);
        if (string.IsNullOrEmpty(message.RequestId) || string.IsNullOrEmpty(message.Version))
            return Task.CompletedTask;
        return SendAsync(new AgentUpdateStatusMessage
        {
            RequestId = message.RequestId, Version = message.Version, State = UpdateStates.Failed, Error = UpdateErrors.NotInstalled,
        }, ct);
    }

    bool IUpdateClient.IsConnected => _ws?.State == WebSocketState.Open;

    Task<bool> IUpdateClient.SendUpdateStatusAsync(AgentUpdateStatusMessage message, CancellationToken ct) => TrySendAsync(message, ct);

    /// <summary>
    /// What an update would cut here: a run (backend-driven PTY), a task whose terminal has not called
    /// <c>sidehub-cli task done</c> yet (a queued task waits between two turns of its CLI), a CLI turn in progress, a
    /// command, a file being written, or a terminal used in the last <see cref="TerminalActivityWindow"/>. A terminal
    /// left alone longer, or a CLI waiting for an answer that long, does not hold the update.
    /// </summary>
    public IReadOnlyList<string> BusyReasons()
    {
        var reasons = new List<string>();
        var live = _ptySessions.Where(s => s.Value.Executor.IsRunning).Select(s => s.Key).ToList();
        if (live.Any(IsBackendManagedPtySession))
            reasons.Add("run");
        if (live.Any(_ptyOpenTasks.ContainsKey))
            reasons.Add("queued-task");
        if (live.Any(sid => _cliStates.Current(sid)?.State == CliStates.Working))
            reasons.Add("cli-working");
        if (_executor.IsBusy)
            reasons.Add("command");
        if (_pendingFileWrites.Count > 0)
            reasons.Add("file-write");
        var recent = DateTime.UtcNow - TerminalActivityWindow;
        if (live.Any(sid => _ptyLastActivity.GetValueOrDefault(sid) > recent || _ptyLastOutput.GetValueOrDefault(sid) > recent))
            reasons.Add("terminal-activity");
        return reasons;
    }

    /// <summary>The tasks open in the live terminals, and whether their CLI is in the middle of a turn.</summary>
    public IReadOnlyList<OpenTask> OpenTasks() =>
        _ptyOpenTasks
            .Where(t => _ptySessions.TryGetValue(t.Key, out var session) && session.Executor.IsRunning)
            .Select(t => new OpenTask(t.Value, _cliStates.Current(t.Key)?.State == CliStates.Working))
            .ToList();

    private void RunInBackground(string label, Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try { await work(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log($"{label} handler failed: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Runs a PTY message handler while preserving per-session ordering. If earlier work for
    /// the same session is still in flight (typically a slow pty.start), the handler is chained
    /// after it instead of racing it; otherwise light handlers run inline on the receive loop.
    /// </summary>
    private async Task DispatchPtyAsync(IncomingMessage message, Func<Task> work, bool runInBackground = false)
    {
        var key = message.PtySessionId ?? "";
        _ptyPendingWork.TryGetValue(key, out var pending);

        if (!runInBackground && (pending == null || pending.IsCompleted))
        {
            await work();
            return;
        }

        var previous = pending ?? Task.CompletedTask;
        var next = Task.Run(async () =>
        {
            try { await previous; } catch { /* already logged by the previous link */ }
            try { await work(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log($"{message.Type} handler failed for PTY {key}: {ex.Message}"); }
        });
        _ptyPendingWork[key] = next;
        _ = next.ContinueWith(
            t => _ptyPendingWork.TryRemove(new KeyValuePair<string, Task>(key, t)),
            TaskScheduler.Default);
    }

    private async Task HandleTerminalAttachmentAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message.PtySessionId) || message.Attachment is null)
        {
            Log("Invalid terminal.attachment.enqueue message");
            return;
        }

        var mimeType = message.Attachment.MimeType?.Trim();
        var base64Data = message.Attachment.Base64Data?.Trim();
        if (string.IsNullOrWhiteSpace(mimeType) || string.IsNullOrWhiteSpace(base64Data))
        {
            Log($"Terminal attachment for PTY {message.PtySessionId} is missing mimeType or base64Data");
            return;
        }

        if (!_config.AllowFileWrite)
        {
            Log($"SECURITY: terminal attachment for PTY {message.PtySessionId} refused: file writes are disabled (allowFileWrite: false)");
            return;
        }

        // Save image to file and paste [Image #N: path] into PTY.
        // The CLI running in the PTY (claude/codex/gemini) can then read the file.
        try
        {
            var bytes = Convert.FromBase64String(base64Data);

            var ext = mimeType switch
            {
                "image/png" => ".png",
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/webp" => ".webp",
                _ => ".png"
            };
            // Random suffix: two images within the same millisecond must not overwrite each other
            // (CreateNew refuses an existing file rather than replacing it).
            var safeName = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}{ext}";
            // Through FileWritePolicy: a committed .sidehub-images link (to a folder outside the
            // working directory, or inside it) makes the write fail instead of following it.
            string filePath;
            await using (var file = FileWritePolicy.OpenWrite(_workingDirectory,
                             Path.Combine(AttachmentsDirectory, safeName), FileMode.CreateNew, out filePath))
                await file.WriteAsync(bytes, ct);
            EnsureIgnoredByGit(AttachmentsDirectory);
            Log($"Attachment saved: {filePath} ({bytes.Length} bytes)");
            if (_sandboxes.Current(message.PtySessionId) is not null)
            {
                if (await _sandboxes.PutImageAsync(message.PtySessionId, safeName, bytes, ct) is not { } inSandbox)
                {
                    Log($"Attachment not given to the sandbox of PTY {message.PtySessionId}");
                    return;
                }
                filePath = inSandbox;
            }

            var imageNum = _ptyImageCounters.AddOrUpdate(message.PtySessionId, 1, (_, n) => n + 1);
            var pasteText = $"\x1b[200~[Image #{imageNum}: {filePath}] \x1b[201~";

            if (_ptySessions.TryGetValue(message.PtySessionId, out var session) && session.Executor.IsRunning)
            {
                await session.Executor.WriteAsync(pasteText, ct);
                Log($"Pasted image path into PTY session {message.PtySessionId}");
            }
            else if (_ptyExecutor?.IsRunning == true)
            {
                await _ptyExecutor.WriteAsync(pasteText, ct);
                Log($"Pasted image path into legacy PTY");
            }
            else
            {
                Log($"No running PTY for image paste");
            }
        }
        catch (Exception ex)
        {
            Log($"File-based attachment failed: {ex.Message}");
        }
    }

    private async Task HandleCommandExecuteAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.CommandId) ||
            string.IsNullOrEmpty(message.Command) ||
            string.IsNullOrEmpty(message.Shell))
        {
            Log("Invalid command message received");
            return;
        }

        if (!_config.AllowCommandExecute)
        {
            Log($"SECURITY: command {message.CommandId} refused: command.execute is disabled (allowCommandExecute: false)");
            await SendAsync(new CommandFailedMessage
            {
                CommandId = message.CommandId,
                ExitCode = -1,
                Error = "command.execute is disabled on this agent (allowCommandExecute: false)"
            }, ct);
            return;
        }

        if (_executor.IsBusy)
        {
            Log($"Busy, rejecting command {message.CommandId}");
            await SendAsync(new CommandBusyMessage { CommandId = message.CommandId }, ct);
            return;
        }

        // Only metadata: the command and its output may carry secrets or user data.
        Log($"Executing command {message.CommandId} ({message.Command.Length} chars)");

        try
        {
            long outputLines = 0;
            var exitCode = await _executor.ExecuteAsync(
                message.Command,
                message.Shell,
                async (stream, data) =>
                {
                    Interlocked.Increment(ref outputLines);
                    await SendAsync(new CommandOutputMessage
                    {
                        CommandId = message.CommandId,
                        Stream = stream,
                        Data = data
                    }, ct);
                },
                ct
            );

            Log($"Command {message.CommandId} completed (exit code {exitCode}, {Interlocked.Read(ref outputLines)} output lines)");
            await SendAsync(new CommandCompletedMessage
            {
                CommandId = message.CommandId,
                ExitCode = exitCode
            }, ct);
        }
        catch (Exception ex)
        {
            Log($"Command {message.CommandId} failed: {ex.Message}");
            await SendAsync(new CommandFailedMessage
            {
                CommandId = message.CommandId,
                ExitCode = -1,
                Error = ex.Message
            }, ct);
        }
    }

    private async Task HandleFileWriteStartAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.CommandId) || string.IsNullOrEmpty(message.Path))
        {
            Log("Invalid file.write.start message");
            return;
        }

        if (!_config.AllowFileWrite)
        {
            Log($"SECURITY: file write {message.CommandId} refused: file.write is disabled (allowFileWrite: false)");
            await SendFileWriteFailedAsync(message.CommandId, "file.write is disabled on this agent (allowFileWrite: false)", ct);
            return;
        }

        if (!FileWritePolicy.TryResolveTarget(_workingDirectory, message.Path, out var resolvedPath, out var error))
        {
            Log($"SECURITY: file write {message.CommandId} rejected: {error} (working directory '{_workingDirectory}')");
            await SendFileWriteFailedAsync(message.CommandId, error, ct);
            return;
        }

        // The path is pasted into the PTY: a control character in it (e.g. a committed symlink to a
        // directory named "x\e[201~\rcmd\r") would close the paste and type the rest as keystrokes.
        if (!PtyPastePolicy.IsSafeToPaste(resolvedPath))
        {
            Log($"SECURITY: file write {message.CommandId} rejected: resolved path contains control characters");
            await SendFileWriteFailedAsync(message.CommandId, "Path contains control characters", ct);
            return;
        }

        // Construct paste content: ask Claude CLI to read the image file
        var ptyPaste = PtyPastePolicy.BuildImagePaste(resolvedPath, message.PtyPaste);

        await ExpirePendingFileWritesAsync(ct);
        if (!_pendingFileWrites.TryStart(message.CommandId, resolvedPath, ptyPaste, message.PtySessionId))
        {
            Log($"SECURITY: file write {message.CommandId} refused: {PendingFileWrites.MaxConcurrentWrites} writes already in progress");
            await SendFileWriteFailedAsync(message.CommandId, $"Too many file writes in progress (max {PendingFileWrites.MaxConcurrentWrites})", ct);
            return;
        }
        Log($"File write started: {resolvedPath}");
    }

    private async Task HandleFileWriteChunkAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.CommandId) || string.IsNullOrEmpty(message.Data))
            return;
        switch (_pendingFileWrites.Append(message.CommandId, message.Data))
        {
            case FileWriteChunkResult.TooLarge:
                Log($"SECURITY: file write {message.CommandId} dropped: larger than {FileWritePolicy.MaxFileBytes} bytes");
                await SendFileWriteFailedAsync(message.CommandId, $"File is larger than the {FileWritePolicy.MaxFileBytes / (1024 * 1024)} MB limit", ct);
                break;
            case FileWriteChunkResult.OverBudget:
                Log($"SECURITY: file write {message.CommandId} dropped: file writes in progress already hold {PendingFileWrites.MaxTotalBytes} bytes");
                await SendFileWriteFailedAsync(message.CommandId, $"Too much file data in progress (max {PendingFileWrites.MaxTotalBytes / (1024 * 1024)} MB)", ct);
                break;
            case FileWriteChunkResult.Invalid:
                Log($"File write {message.CommandId} dropped: chunk is not valid base64");
                await SendFileWriteFailedAsync(message.CommandId, "File data is not valid base64", ct);
                break;
        }
    }

    /// <summary>Drops the writes whose file.write.end never came, so their chunks don't stay in memory.</summary>
    private async Task ExpirePendingFileWritesAsync(CancellationToken ct)
    {
        foreach (var commandId in _pendingFileWrites.RemoveExpired())
        {
            Log($"File write {commandId} expired: no file.write.end within {PendingFileWrites.Expiry.TotalMinutes:0} min");
            try { await SendFileWriteFailedAsync(commandId, "File write expired before file.write.end", ct); } catch { }
        }
    }

    private Task SendFileWriteFailedAsync(string commandId, string error, CancellationToken ct) =>
        SendAsync(new CommandFailedMessage { CommandId = commandId, ExitCode = -1, Error = error }, ct);

    private async Task HandleFileWriteEndAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.CommandId))
            return;

        if (!_pendingFileWrites.TryTake(message.CommandId, out var state))
        {
            Log("file.write.end received for unknown commandId");
            return;
        }

        using var _ = state;
        try
        {
            // Checked again right before writing: a link may have been planted since file.write.start.
            if (!FileWritePolicy.TryResolveTarget(_workingDirectory, state.Path, out var target, out var error) || target != state.Path)
            {
                Log($"SECURITY: file write {message.CommandId} rejected at write time: {(error.Length > 0 ? error : $"'{state.Path}' now resolves to '{target}'")}");
                await SendFileWriteFailedAsync(message.CommandId, error.Length > 0 ? error : $"Path '{state.Path}' changed during the upload", ct);
                return;
            }

            // The chunks were decoded and size-checked as they came: only a truncated last group is left to refuse.
            if (!state.IsComplete)
            {
                Log($"File write {message.CommandId} dropped: base64 data ends mid-group");
                await SendFileWriteFailedAsync(message.CommandId, "File data is not valid base64", ct);
                return;
            }
            // Opened without following any link, folders included: a link swapped in after the check
            // above makes the open fail instead of redirecting the write.
            var relativePath = Path.GetRelativePath(PathConfinement.RealPath(_workingDirectory), state.Path);
            await using (var file = FileWritePolicy.OpenWrite(_workingDirectory, relativePath, FileMode.Create, out var _))
                await state.WriteToAsync(file, ct);

            Log($"File written: {state.Path} ({state.Length} bytes)");

            // Paste into the correct PTY session (multi-PTY first, then legacy fallback)
            if (!string.IsNullOrEmpty(state.PtyPaste))
            {
                try
                {
                    var pasted = false;

                    // Try multi-PTY session first
                    if (!string.IsNullOrEmpty(state.PtySessionId) &&
                        _ptySessions.TryGetValue(state.PtySessionId, out var ptySession) &&
                        ptySession.Executor.IsRunning)
                    {
                        await ptySession.Executor.WriteAsync(state.PtyPaste, ct);
                        pasted = true;
                        Log($"Pasted image prompt into PTY session {state.PtySessionId}");
                    }

                    // Fall back to legacy single PTY
                    if (!pasted && _ptyExecutor?.IsRunning == true)
                    {
                        await _ptyExecutor.WriteAsync(state.PtyPaste, ct);
                        pasted = true;
                        Log($"Pasted image prompt into legacy PTY");
                    }

                    if (!pasted)
                        Log("No running PTY to paste image prompt into");
                }
                catch (Exception ex)
                {
                    Log($"Failed to paste image prompt into PTY: {ex.Message}");
                }
            }

            await SendAsync(new CommandCompletedMessage
            {
                CommandId = message.CommandId,
                ExitCode = 0
            }, ct);
        }
        catch (Exception ex)
        {
            Log($"File write failed: {ex.Message}");
            await SendAsync(new CommandFailedMessage
            {
                CommandId = message.CommandId,
                ExitCode = -1,
                Error = ex.Message
            }, ct);
        }
    }

    private async Task SendAsync<T>(T message, CancellationToken ct)
    {
        var ws = _ws;
        if (ws?.State != WebSocketState.Open) return;

        var json = JsonSerializer.Serialize(message, _jsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Sends one message of a run's end, or holds it for the next connection when the backend is away: a network cut
    /// leaves the run's CLI going, and the backend keeps the run active a while for its end.
    /// </summary>
    private async Task SendRunEndAsync(object message, CancellationToken ct)
    {
        if (await TrySendAsync(message, ct))
            return;
        lock (_heldRunEnds)
        {
            if (_heldRunEnds.Count >= MaxHeldRunEnds)
                return;
            _heldRunEnds.Add(message);
        }
        if (message is PtyExitedMessage exited)
            Log($"Backend away: exit of run PTY {exited.PtySessionId} (code {exited.ExitCode}) held for the next connection");
    }

    /// <summary>Sends, in order, the ends of runs held while the backend was away.</summary>
    private async Task ReplayHeldRunEndsAsync(CancellationToken ct)
    {
        List<object> held;
        lock (_heldRunEnds)
        {
            held = [.. _heldRunEnds];
            _heldRunEnds.Clear();
        }
        for (var i = 0; i < held.Count; i++)
        {
            if (!await TrySendAsync(held[i], ct))
            {
                lock (_heldRunEnds)
                    _heldRunEnds.InsertRange(0, held.Skip(i));
                return;
            }
            if (held[i] is PtyExitedMessage exited)
                Log($"Exit of run PTY {exited.PtySessionId} (code {exited.ExitCode}) sent after reconnecting");
        }
    }

    /// <summary>
    /// Like <see cref="SendAsync{T}"/>, but reports failure instead of dropping or throwing. A socket aborted during the
    /// send throws a cancellation: a failure like another, unless the agent itself is stopping.
    /// </summary>
    private async Task<bool> TrySendAsync<T>(T message, CancellationToken ct)
    {
        if (_ws?.State != WebSocketState.Open) return false;
        try
        {
            await SendAsync(message, ct);
            return _ws?.State == WebSocketState.Open;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log($"Send failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The terminal's folder as the shell's <c>getcwd</c> gives it (links resolved), for
    /// <c>sidehub-cli launch</c> to recognize it.</summary>
    private static string OpenedFolder(string cwd)
    {
        try { return PathConfinement.RealPath(cwd); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Path.GetFullPath(cwd); }
    }

    /// <summary>The cwd a pty.start asked for, confined to the agent's working directory and its
    /// subfolders; anything else falls back to the working directory.</summary>
    private string ResolvePtyWorkingDirectory(string? requested, string ptySessionId)
    {
        if (!PtyEnvironmentPolicy.TryResolveWorkingDirectory(_workingDirectory, requested, out var cwd))
            Log($"SECURITY: PTY {ptySessionId} working directory '{requested}' is outside '{_workingDirectory}', using the working directory");
        return cwd;
    }

    /// <summary>The shell a pty.start asked for, checked against <see cref="ShellPolicy"/>:
    /// <paramref name="shell"/> is the name reported back, <paramref name="shellPath"/> the binary
    /// actually spawned. A refused shell starts nothing (the backend sees no pty.started).</summary>
    private bool TryResolvePtyShell(string? requested, string ptySessionId, out string shell, out string shellPath)
    {
        if (!ShellPolicy.TryResolve(requested, out shellPath))
        {
            Log($"SECURITY: PTY {ptySessionId} refused: shell '{requested}' is not an allowed shell");
            shell = string.Empty;
            return false;
        }
        shell = Path.GetFileNameWithoutExtension(shellPath);
        return true;
    }

    private async Task HandlePtyStartAsync(IncomingMessage message, CancellationToken ct)
    {
        var ptySessionId = message.PtySessionId;
        // The updater is about to stop this agent: a terminal started now would be cut at once. Said explicitly, so
        // the run fails now with the reason and the terminal says it, rather than after the start timeout.
        if (_updates?.IsApplying == true)
        {
            Log($"PTY {ptySessionId} not started: the agent is being updated");
            await TrySendAsync(new PtyStartRefusedMessage
            {
                PtySessionId = ptySessionId,
                Reason = PtyStartRefusedMessage.AgentUpdating,
            }, ct);
            return;
        }

        // Multi-session mode (ptySessionId provided)
        if (!string.IsNullOrEmpty(ptySessionId))
        {
            if (_ptySessions.TryGetValue(ptySessionId, out var existing) && existing.Executor.IsRunning)
            {
                var isHealthy = await existing.Executor.IsHealthyAsync();
                if (isHealthy)
                {
                    // What is typed next is meant for a sandbox: never in a shell of this machine.
                    if (message.Sandbox is not null && !existing.Sandbox)
                    {
                        await RefuseSandboxAsync(ptySessionId, new SandboxRefusedException(SandboxRefusals.NotASandbox), ct);
                        return;
                    }
                    Log($"PTY session {ptySessionId} already running, sending started event for reconnection");
                    await SendAsync(existing.StartedMessage(ptySessionId, reattached: true), ct);
                    return;
                }
                Log($"PTY session {ptySessionId} unhealthy, recreating");
                await existing.Executor.DisposeAsync();
                _ptySessions.TryRemove(ptySessionId, out _);
            }

            if (!TryResolvePtyShell(message.Shell, ptySessionId, out var shell, out var shellPath))
                return;
            var columns = message.Columns ?? 120;
            var rows = message.Rows ?? 30;
            var cwd = ResolvePtyWorkingDirectory(message.WorkingDirectory, ptySessionId);
            var sandbox = message.Sandbox ?? (_sandboxes.Knows(ptySessionId) ? new SandboxRequest(SandboxHost.Claude, Login: false) : null);
            // The commits of the sandboxes still open are part of what the next task of the queue starts from. The CLI's
            // `task done` reaches the backend before this agent, whose next pty.start may come first.
            if (sandbox is { Login: false } || message.AdditionalEnv?.GetValueOrDefault(QueueWorktree.PlaceVariable) == QueueWorktree.QueuePlace)
                await _sandboxes.BringBackAllAsync(ct);

            // A run's CLI would start, then fail on an MCP server whose command is not installed here: refused before
            // anything is set up, with the server and the command, so the user reads what to install and where.
            if (await McpCommandCheck.MissingAsync(message.McpServers, McpCommandCheck.IsFoundAsync, ct) is { } missing)
            {
                Log($"PTY {ptySessionId} not started: {missing}");
                await TrySendAsync(new PtyStartRefusedMessage
                {
                    PtySessionId = ptySessionId, Reason = PtyStartRefusedMessage.McpCommandMissing, Detail = missing,
                }, ct);
                return;
            }

            // A run of a local test execution (doc 73) plays the application this agent starts, in the folder of the
            // queue's work as it is, and runs there too. Waiting for it to answer can take minutes (the backend waits
            // 5 for these runs): nothing of the PTY is set up before, so a refusal leaves nothing behind.
            LocalTestRun? localTest = null;
            if (message.AdditionalEnv?.GetValueOrDefault(TestAppHost.AppVariable) == TestAppHost.LocalApp)
            {
                localTest = await EnsureTestAppAsync(ptySessionId, message, ct);
                if (localTest is null)
                    return;
                cwd = localTest.App.Directory;
            }

            // Set up the CLI-session notification FIFO BEFORE building the env,
            // because the env points the wrappers at it.
            EnsureNotifyFifo(ptySessionId);
            var ptyEnv = BuildTerminalEnvironment(ptySessionId, message.AdditionalEnv, message.SecretKeys, message.McpServers);
            // Where a run's codex exec writes its last answer: it announces no session to find its transcript by
            if (RunUsageCollector.ResolveRunId(ptySessionId, message.AdditionalEnv) is not null)
            {
                if (_runAnswers.Prepare(ptySessionId, out var answerProblem) is { } answerFile)
                    ptyEnv[RunAnswerFiles.Variable] = answerFile;
                else
                    Log($"PTY {ptySessionId} has no answer file, its answer is read from the transcript: {answerProblem}");
            }

            // A question run reads a checkout of origin/<branch> prepared by the agent (never a path from the
            // backend), not the developer's working copy. Without one, nothing starts, and the run is refused with why:
            // the person reads it at once, not after the backend's wait for pty.started, nor only in this agent's log.
            PreparedCheckout? checkout = null;
            var runKind = ptyEnv.GetValueOrDefault(QuestionCheckout.RunKindKey);
            if (runKind == QuestionCheckout.QuestionKind)
            {
                var question = await _questionCheckout.PrepareAsync(
                    _workingDirectory, ptyEnv.GetValueOrDefault(QuestionCheckout.BaseBranchKey) ?? "", ptySessionId, ct);
                if (question.Checkout is null)
                {
                    Log($"PTY {ptySessionId} not started: its question checkout could not be prepared");
                    await RefuseCheckoutAsync(ptySessionId, PtyStartRefusedMessage.QuestionCheckoutFailed, question.Failure, ct);
                    return;
                }
                checkout = question.Checkout;
                cwd = checkout.Path;
                ptyEnv[QuestionCheckout.CommitKey] = checkout.CommitSha;
                Log($"PTY {ptySessionId} answers a question from {cwd} at {checkout.CommitSha}");
            }
            // A peer review run reads, the same way, a worktree at the end of the reviewed round, with its diff.
            else if (runKind == PeerReviewCheckout.ReviewKind)
            {
                var review = await _peerReviews.PrepareAsync(ptyEnv.GetValueOrDefault(PeerReviewCheckout.ReviewIdKey),
                    ptyEnv.GetValueOrDefault(PeerReviewCheckout.RoundKey),
                    RunUsageCollector.ResolveRunId(ptySessionId, message.AdditionalEnv), ptySessionId, ct);
                if (review.Checkout is null)
                {
                    await RefuseCheckoutAsync(ptySessionId, PtyStartRefusedMessage.ReviewCheckoutFailed, review.Failure, ct);
                    return;
                }
                checkout = review.Checkout;
                cwd = checkout.Path;
                Log($"PTY {ptySessionId} reviews a round from {cwd} at {checkout.CommitSha}");
            }

            // A task of the agent's queue runs in the queue's worktree (doc 71), never in the folder the user works in:
            // its review shows its changes alone. So does a tab opened on the queue's work ("Intégrer et pousser").
            // Without a usable worktree, in the agent's folder as before. Not a run of a local test execution: it plays
            // the worktree as its application was started in it, never fetched nor moved under it.
            PreparedWorktree? worktree = null;
            if (checkout is null && localTest is null && sandbox is not { Login: true }
                && (sandbox is not null || message.AdditionalEnv?.GetValueOrDefault(QueueWorktree.PlaceVariable) == QueueWorktree.QueuePlace))
            {
                worktree = await _queueWorktree.PrepareAsync(_workingDirectory, ct);
                if (worktree is not null)
                {
                    cwd = worktree.Path;
                    foreach (var (key, value) in _queueWorktree.TerminalEnvironment(Path.GetFullPath(_workingDirectory), worktree.Setup))
                        ptyEnv[key] = value;
                    Log($"PTY {ptySessionId} runs a queued task in {cwd} ({worktree.Branch})");
                    // A task launched on a branch that stayed behind its base is told not to rewrite it. Not the tab
                    // opened to integrate ("Intégrer et pousser"): it has no task, and integrating is its job.
                    if (worktree.Behind > 0 && message.AdditionalEnv?.GetValueOrDefault(TaskIdVariable) is { Length: > 0 }
                        && ptyEnv.GetValueOrDefault(QueueWorktree.PromptVariable) is { Length: > 0 } prompt)
                        ptyEnv[QueueWorktree.PromptVariable] = $"{prompt}\n\n{QueueWorktree.BehindNote(worktree.Behind, worktree.Base)}";
                }
                // Just fetched: SideHub learns how far behind the queue's branch stays before pty.started, so the queue
                // shows it from this task on, not at the push refused after several more.
                try { await _outgoing.RefreshAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Log($"Outgoing commits not read before PTY {ptySessionId}: {ex.Message}"); }
            }
            // A step of a workflow execution that leads a task works in that task's worktree, kept from one step to the
            // next, never in the folder the developer works in: its review shows the ticket's work alone. Its branch is
            // checked out there for the run only; checked out elsewhere, the run is refused with where.
            else if (checkout is null && localTest is null
                     && message.AdditionalEnv?.GetValueOrDefault(QueueWorktree.PlaceVariable) == TaskWorktrees.TaskPlace
                     && message.AdditionalEnv?.GetValueOrDefault(TaskIdVariable) is { Length: > 0 } worktreeTaskId)
            {
                var prepared = await _taskWorktrees.PrepareAsync(_workingDirectory, worktreeTaskId, ct,
                    message.AdditionalEnv?.GetValueOrDefault(TaskWorktrees.BranchVariable));
                if (prepared.Refusal is { } refusal)
                {
                    await TrySendAsync(new PtyStartRefusedMessage
                    {
                        PtySessionId = ptySessionId, Reason = PtyStartRefusedMessage.TaskWorktreeRefused, Detail = refusal,
                    }, ct);
                    CleanupNotifyFifo(ptySessionId);
                    return;
                }
                if (prepared.Worktree is { } taskWorktree)
                {
                    worktree = taskWorktree;
                    cwd = taskWorktree.Path;
                    foreach (var (key, value) in _taskWorktrees.TerminalEnvironment(Path.GetFullPath(_workingDirectory), cwd, taskWorktree.Setup))
                        ptyEnv[key] = value;
                    _ptyTaskWorktrees[ptySessionId] = (cwd, RunUsageCollector.ResolveRunId(ptySessionId, message.AdditionalEnv)?.ToString());
                    Log($"PTY {ptySessionId} works for task {worktreeTaskId} in {cwd}{(taskWorktree.Branch.Length > 0 ? $" ({taskWorktree.Branch})" : "")}");
                }
            }

            // A session a person opens in the repository's folder starts from the latest version of its branch. Before the
            // review's photo, so the commits it brings are not taken for the session's work.
            FolderUpdate? folder = null;
            if (message.UpdateFolder && _config.AllowFileWrite && checkout is null && localTest is null && worktree is null && sandbox is null)
            {
                try { folder = await FolderUpdater.UpdateAsync(cwd, () => AnyCliInTurn(ptySessionId, cwd), Log, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Log($"Folder not updated before PTY {ptySessionId}: {ex.Message}"); }
            }

            // In a container from here on, or not at all: every reason not to start one refuses the terminal.
            SandboxTerminal? sandboxed = null;
            if (sandbox is not null)
            {
                try
                {
                    sandboxed = await StartSandboxAsync(ptySessionId, sandbox, worktree, ptyEnv, message, ct);
                }
                catch (Exception ex) when (ex is SandboxRefusedException or IOException or UnauthorizedAccessException)
                {
                    CleanupNotifyFifo(ptySessionId);
                    await RefuseSandboxAsync(ptySessionId,
                        ex as SandboxRefusedException ?? new SandboxRefusedException(SandboxRefusals.StartFailed, ex.Message), ct);
                    return;
                }
                shell = "bash";
                shellPath = sandboxed.Executable;
                ptyEnv = new Dictionary<string, string>(sandboxed.Environment);
            }

            // Install the SideHub skill file (CLI commands + drive index) so any LLM
            // CLI launched from this terminal discovers sidehub-cli automatically. Not for a question or peer review
            // run: its read-only CLI cannot run sidehub-cli, and the excludes would land in the developer's repository.
            if (sandboxed is not null)
            {
                // Written in its clone
            }
            else if (_config.AllowFileWrite && checkout is null)
            {
                var apiUrl = DeriveApiUrl(_config.SidehubUrl!);
                await SkillInstaller.EnsureSkillFilesAsync(cwd, apiUrl, _config.AgentToken!, _config.WorkspaceId!, Log);
            }
            else if (!_config.AllowFileWrite)
            {
                Log($"Skill files not written for PTY {ptySessionId}: file writes are disabled (allowFileWrite: false)");
            }

            // The backend asks for this terminal's work to be reviewed: photo of the folder before the CLI starts.
            // Not for a question or peer review run (read-only, in its own checkout).
            if (checkout is null && Guid.TryParse(message.ReviewId, out var reviewId))
            {
                var runId = RunUsageCollector.ResolveRunId(ptySessionId, message.AdditionalEnv);
                Guid? taskId = Guid.TryParse(message.AdditionalEnv?.GetValueOrDefault(TaskIdVariable), out var t) ? t : null;
                await _reviews.StartRoundAsync(reviewId, ptySessionId, cwd, runId is null ? ReviewKinds.Task : ReviewKinds.Run,
                    runId, taskId, OtherCliWorking(ptySessionId, cwd), WorkReviewTracker.LaunchSnapshotTimeout, ct);
            }

            // Its CLI started here (the agent's repository, worktree or checkout) trusts the folder without asking.
            if (sandboxed is null)
            {
                ptyEnv[PtyEnvironmentPolicy.OpenedFolderVariable] = OpenedFolder(cwd);
                // Its Playwright drives a browser the agent starts on demand, so SideHub can show it live
                OpenBrowserEndpoint(ptySessionId, ptyEnv, ct);
            }

            Log($"Starting PTY session {ptySessionId} with {shell} ({columns}x{rows}) in {cwd}");

            try
            {
                var executor = new NodePtyExecutor(cwd);
                var startedAt = DateTime.UtcNow;
                await executor.StartAsync(
                    shellPath,
                    async output =>
                    {
                        _ptyLastOutput[ptySessionId] = DateTime.UtcNow;
                        await TrySendAsync(new PtyOutputMessage { Data = output, PtySessionId = ptySessionId }, ct);
                    },
                    async exitCode =>
                    {
                        Log($"PTY {ptySessionId} exited with code {exitCode}");
                        _ptySessions.TryRemove(ptySessionId, out _);
                        _ptyLastActivity.TryRemove(ptySessionId, out _);
                        _ptyLastOutput.TryRemove(ptySessionId, out _);
                        var isRun = RunUsageCollector.ResolveRunId(ptySessionId, message.AdditionalEnv) is not null;
                        // Taken before the cleanup forgets them: where the run's CLI wrote its last answer
                        var answerSource = isRun ? RunAnswerSourceOf(ptySessionId) : null;
                        CleanupNotifyFifo(ptySessionId);
                        // A run's last lines say why it failed (not logged in, command not found…); never logged here.
                        var lastOutput = isRun ? TerminalText.LastLines(executor.GetBufferedOutput()) : null;
                        // Its CLI lost its login, its plan ran out, and its CLI's last answer: the backend learns them
                        // before the exit (doc 60, 61)
                        var loggedOutCli = isRun ? await ReportRunLoggedOutAsync(ptySessionId, exitCode, lastOutput, ct) : null;
                        if (isRun)
                            await ReportRunLimitAsync(ptySessionId, exitCode, lastOutput, ct);
                        if (answerSource is not null)
                            await ReportRunLastMessageAsync(ptySessionId, answerSource,
                                SecretMasker.For(message.AdditionalEnv, message.SecretKeys), ct);
                        _cliLimits.TryRemove(ptySessionId, out _);
                        var exited = new PtyExitedMessage
                        {
                            ExitCode = exitCode, PtySessionId = ptySessionId, LastOutput = lastOutput, LoggedOutCli = loggedOutCli,
                        };
                        if (isRun)
                            await SendRunEndAsync(exited, ct);
                        else
                            await TrySendAsync(exited, ct);
                        HarvestFinalUsage(ptySessionId, "exit");
                        RefreshCliAuthAfterTerminal(afterFailedRun: isRun && exitCode != 0, userTerminal: !isRun, ct);
                    },
                    columns,
                    rows,
                    ptyEnv,
                    SecretMasker.For(message.AdditionalEnv, message.SecretKeys),
                    ct,
                    // A command started or ended in the shell: closing its tab asks first while one runs
                    foreground => TrySendAsync(new PtyForegroundMessage { PtySessionId = ptySessionId, Process = foreground.Process }, ct),
                    sandboxed?.Arguments
                );

                var session = new PtySession(executor, shell, startedAt, sandboxed is not null);
                _ptySessions[ptySessionId] = session;
                _ptySecrets[ptySessionId] = (message.AdditionalEnv, message.SecretKeys);
                if (message.AdditionalEnv?.GetValueOrDefault(TaskIdVariable) is { Length: > 0 } taskId)
                    _ptyOpenTasks[ptySessionId] = taskId;
                _ptyLastActivity[ptySessionId] = DateTime.UtcNow;
                try { _ptyCwd[ptySessionId] = Path.GetFullPath(cwd); }
                catch { _ptyCwd[ptySessionId] = cwd; }
                if (RunUsageCollector.ResolveRunId(ptySessionId, message.AdditionalEnv) is { } runId)
                {
                    _usageCollector.TrackRun(ptySessionId, runId, _ptyCwd[ptySessionId], checkout);
                    if (runKind == TestRunCaptures.RunKind)
                        _testRuns[ptySessionId] = new TestRun(runId, _ptyCwd[ptySessionId], startedAt, message.AdditionalEnv, message.SecretKeys,
                            localTest?.ExecutionId);
                }
                StartFifoReader(ptySessionId, ct);
                // The worktree's setup runs first: the shell reads the CLI's line, typed after pty.started, once it ends.
                if (worktree?.Setup is not null && sandboxed is null)
                {
                    if (QueueWorktree.SetupLine(shell) is { } setupLine)
                    {
                        await executor.WriteAsync(setupLine, ct);
                        Log($"PTY {ptySessionId} sets up its worktree first");
                    }
                    else
                        Log($"PTY {ptySessionId}: the worktree setup is not run by {shell}");
                }
                await SendAsync(session.StartedMessage(ptySessionId, reattached: false, folder), ct);
                Log($"PTY session {ptySessionId} started");
                // After pty.started: the backend knows the PTY when its place arrives
                var startedIn = _ptyCwd[ptySessionId];
                RunInBackground("git place", () => _gitPlaces.RefreshAsync(ptySessionId, startedIn, ct));
            }
            catch (Exception ex)
            {
                Log($"Failed to start PTY {ptySessionId}: {ex.Message}");
                CleanupNotifyFifo(ptySessionId);
                _reviews.Abandon(ptySessionId);
                _ptyTaskWorktrees.TryRemove(ptySessionId, out _);
                if (sandboxed is not null)
                    await _sandboxes.EndAsync(sandboxed.Run, CancellationToken.None);
            }
            return;
        }

        // Legacy mode (no ptySessionId): single PTY per agent
        if (_ptyExecutor?.IsRunning == true)
        {
            var isHealthy = await _ptyExecutor.IsHealthyAsync();
            if (isHealthy)
            {
                Log("PTY session already running and healthy, sending started event for reconnection");
                await SendAsync(new PtyStartedMessage
                {
                    Shell = _currentPtyShell ?? SystemInfoProvider.GetDefaultShell(),
                    StartedAt = _currentPtyStartedAt,
                }, ct);
                return;
            }

            Log("PTY session exists but is not healthy, stopping and creating new session");
            await _ptyExecutor.DisposeAsync();
            _ptyExecutor = null;
            _currentPtyShell = null;
        }

        {
            if (!TryResolvePtyShell(message.Shell, "legacy", out var shell, out var shellPath))
                return;
            var columns = message.Columns ?? 120;
            var rows = message.Rows ?? 30;
            var effectiveWorkingDirectory = ResolvePtyWorkingDirectory(message.WorkingDirectory, "legacy");

            Log($"Starting PTY session with {shell} ({columns}x{rows}) in {effectiveWorkingDirectory}");

            try
            {
                _ptyExecutor = new NodePtyExecutor(effectiveWorkingDirectory);
                await _ptyExecutor.StartAsync(
                    shellPath,
                    output => TrySendAsync(new PtyOutputMessage { Data = output }, ct),
                    async exitCode =>
                    {
                        Log($"PTY exited with code {exitCode}");
                        _currentPtyShell = null;
                        await TrySendAsync(new PtyExitedMessage { ExitCode = exitCode }, ct);
                    },
                    columns,
                    rows,
                    null,
                    null,
                    ct
                );

                _currentPtyShell = shell;
                _currentPtyStartedAt = DateTime.UtcNow;
                await SendAsync(new PtyStartedMessage { Shell = shell, StartedAt = _currentPtyStartedAt }, ct);
                Log("PTY session started");
            }
            catch (Exception ex)
            {
                Log($"Failed to start PTY: {ex.Message}");
            }
        }
    }

    /// <summary>The container of a sandboxed terminal: the one its CLI is logged in from, or a task's.</summary>
    private Task<SandboxTerminal> StartSandboxAsync(string ptySessionId, SandboxRequest sandbox, PreparedWorktree? worktree,
        Dictionary<string, string> ptyEnv, IncomingMessage message, CancellationToken ct)
    {
        if (sandbox.Login)
            return _sandboxes.StartLoginAsync(ptySessionId, sandbox.Cli, ct);
        if (worktree is null)
            throw new SandboxRefusedException(SandboxRefusals.RepositoryFailed, "the queue's worktree cannot be used");
        if (message.AdditionalEnv?.GetValueOrDefault(TaskIdVariable) is { Length: > 0 }
            && ptyEnv.GetValueOrDefault(QueueWorktree.PromptVariable) is { Length: > 0 } prompt)
            ptyEnv[QueueWorktree.PromptVariable] = $"{prompt}\n\n{SandboxEnvironment.PromptNote}";
        return _sandboxes.StartAsync(ptySessionId, sandbox.Cli, worktree, ptyEnv, GetFifoPath(ptySessionId),
            clone => _config.AllowFileWrite
                ? SkillInstaller.EnsureSkillFilesAsync(clone, DeriveApiUrl(_config.SidehubUrl!), _config.AgentToken!, _config.WorkspaceId!, Log)
                : Task.CompletedTask, ct);
    }

    private async Task RefuseSandboxAsync(string ptySessionId, SandboxRefusedException refusal, CancellationToken ct)
    {
        Log($"PTY {ptySessionId} not started: sandbox refused ({refusal.Reason}{(refusal.Detail is { } why ? $": {why}" : "")})");
        await TrySendAsync(new PtyStartRefusedMessage
        {
            PtySessionId = ptySessionId, Reason = PtyStartRefusedMessage.SandboxPrefix + refusal.Reason,
            Detail = refusal.Detail is { Length: > 600 } detail ? detail[..600] : refusal.Detail,
        }, ct);
        // Docker stopped, or the login gone, since it was last reported
        await RefreshSandboxAsync(askAgain: true, ct);
    }

    private async Task HandlePtyInputAsync(IncomingMessage message, CancellationToken ct)
    {
        var ptySessionId = message.PtySessionId;

        if (!string.IsNullOrEmpty(ptySessionId))
        {
            if (_ptySessions.TryGetValue(ptySessionId, out var session) && session.Executor.IsRunning && !string.IsNullOrEmpty(message.Input))
            {
                // Log backend-launched input lines (runs, legacy scheduler/workflow sessions) so we can
                // diagnose "claude never started" issues. Interactive keystrokes are skipped to avoid spam.
                // Only the program name and size: the rest of the line may hold a prompt or secrets.
                if (IsBackendManagedPtySession(ptySessionId))
                    Log($"PTY {ptySessionId} input: {ProgramNameForLog(message.Input!)} ({message.Input!.Length} chars)");
                _ptyLastActivity[ptySessionId] = DateTime.UtcNow;
                try { await session.Executor.WriteAsync(message.Input, ct); }
                catch (Exception ex) { Log($"Failed to write to PTY {ptySessionId}: {ex.Message}"); }
            }
            else if (_ptySessions.ContainsKey(ptySessionId) && !string.IsNullOrEmpty(message.Input))
            {
                Log($"WARN: pty.input received for {ptySessionId} but session is not running");
            }
            return;
        }

        if (_ptyExecutor?.IsRunning != true || string.IsNullOrEmpty(message.Input))
            return;

        try
        {
            await _ptyExecutor.WriteAsync(message.Input, ct);
        }
        catch (Exception ex)
        {
            Log($"Failed to write to PTY: {ex.Message}");
        }
    }

    private void HandlePtyResize(IncomingMessage message)
    {
        var ptySessionId = message.PtySessionId;
        var columns = message.Columns ?? 120;
        var rows = message.Rows ?? 30;

        if (!string.IsNullOrEmpty(ptySessionId))
        {
            if (_ptySessions.TryGetValue(ptySessionId, out var session) && session.Executor.IsRunning)
            {
                Log($"Resizing PTY {ptySessionId} to {columns}x{rows}");
                session.Executor.Resize(columns, rows);
            }
            return;
        }

        if (_ptyExecutor?.IsRunning != true)
            return;

        Log($"Resizing PTY to {columns}x{rows}");
        _ptyExecutor.Resize(columns, rows);
    }

    private async Task HandlePtyStopAsync(IncomingMessage? message = null)
    {
        var ptySessionId = message?.PtySessionId;

        if (!string.IsNullOrEmpty(ptySessionId))
        {
            if (_ptySessions.TryRemove(ptySessionId, out var session))
            {
                _ptyLastActivity.TryRemove(ptySessionId, out _);
                _ptyLastOutput.TryRemove(ptySessionId, out _);
                Log($"Stopping PTY session {ptySessionId}");
                try { await session.Executor.DisposeAsync(); }
                catch (Exception ex) { Log($"Error stopping PTY {ptySessionId}: {ex.Message}"); }
                CleanupNotifyFifo(ptySessionId);
                Log($"PTY session {ptySessionId} stopped");
                // DisposeAsync doesn't fire the exit callback, so the run's last report is sent here,
                // once the killed CLI has had a moment to write its final cost-state.
                HarvestFinalUsage(ptySessionId, "stop", TimeSpan.FromSeconds(2));
            }
            return;
        }

        if (_ptyExecutor?.IsRunning != true)
        {
            Log("PTY session not running, ignoring stop");
            return;
        }

        Log("Stopping PTY session");
        try
        {
            await _ptyExecutor.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log($"Error stopping PTY: {ex.Message}");
        }
        _ptyExecutor = null;
        _currentPtyShell = null;
        Log("PTY session stopped");
    }

    /// <summary>The PTY is gone: last report of its run (<c>run.usage</c>) or of its CLI sessions (<c>cli-session.usage</c>).</summary>
    private void HarvestFinalUsage(string ptySessionId, string trigger, TimeSpan delay = default)
    {
        // Now: the terminal may start again, in another container, before this one is stopped
        var sandbox = _sandboxes.Current(ptySessionId);
        RunInBackground("final usage", async () =>
        {
            // Closing its terminal does not end what runs in the container
            if (sandbox is not null)
            {
                var problem = await _sandboxes.EndAsync(sandbox, CancellationToken.None);
                if (sandbox.Login)
                    await RefreshSandboxAsync(askAgain: true, CancellationToken.None);
                else
                    NoteSandboxReturn(ptySessionId, problem);
            }
            else if (delay > TimeSpan.Zero) await Task.Delay(delay);
            // Before the usage: the review reads the CLI's last message while the run is still tracked.
            await _reviews.EndRoundAsync(ptySessionId, trigger, kind: null, CancellationToken.None);
            await _reviews.ForgetTerminalAsync(ptySessionId, CancellationToken.None);
            // After the review's last photo, which reads the ticket's branch: the branch is freed for the developer
            await ReleaseTaskWorktreeAsync(ptySessionId);
            await _outgoing.RefreshAsync(CancellationToken.None);
            // Before the usage too: the images a run of tests saw are read in the transcripts of the CLI sessions it tracks.
            if (_testRuns.TryGetValue(ptySessionId, out var testRun))
            {
                await _testCaptures.KeepAsync(testRun.RunId, ptySessionId, testRun.Cwd,
                    _usageCollector.RunCliSessions(ptySessionId), testRun.StartedAt, CancellationToken.None);
                _testRuns.TryRemove(ptySessionId, out _);
            }
            if (_usageCollector.IsTracked(ptySessionId))
                await _usageCollector.HarvestAsync(ptySessionId, trigger, final: true, CancellationToken.None);
            await _cliSessionUsage.PtyClosedAsync(ptySessionId, trigger, CancellationToken.None);
        });
    }

    /// <summary>A run in a task's worktree is over: its branch is noted and freed, and SideHub learns where the ticket's
    /// work is (<c>task.worktree</c>).</summary>
    private async Task ReleaseTaskWorktreeAsync(string ptySessionId)
    {
        if (!_ptyTaskWorktrees.TryRemove(ptySessionId, out var run))
            return;
        var othersWorking = _ptyTaskWorktrees.Values.Any(other => QueueWorktree.SamePath(other.Path, run.Path));
        if (await _taskWorktrees.ReleaseAsync(run.Path, othersWorking, CancellationToken.None) is not { } state)
            return;
        await TrySendAsync(new TaskWorktreeMessage
        {
            TaskId = state.TaskId, RunId = run.RunId, Path = state.Path, Branch = state.Branch, Head = state.Head,
        }, CancellationToken.None);
    }

    /// <summary><c>task.worktree.status.request</c>: what the task's worktree holds, for "Passer la main".</summary>
    private async Task HandleTaskWorktreeStatusRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || string.IsNullOrEmpty(message.TaskId))
        {
            Log("task.worktree.status.request ignored: requestId and taskId are required");
            return;
        }
        var status = await _taskWorktrees.StatusAsync(message.TaskId, ct);
        await SendAsync(new TaskWorktreeStatusMessage
        {
            RequestId = message.RequestId, TaskId = message.TaskId, Path = status.Path, Branch = status.Branch, Head = status.Head,
            Changes = status.Changes.Select(c => new TaskWorktreeChangeItem { Path = c.Path, Status = c.Status }).ToList(),
            ChangesTruncated = status.ChangesTruncated, Ahead = status.Ahead, Upstream = status.Upstream, Error = status.Error,
        }, ct);
    }

    /// <summary><c>task.handoff.request</c>: the task's work committed and pushed to origin for the next person's agent;
    /// the worktree's state goes out as at the end of a run (<c>task.worktree</c>) before the answer.</summary>
    private async Task HandleTaskHandoffRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || string.IsNullOrEmpty(message.TaskId))
        {
            Log("task.handoff.request ignored: requestId and taskId are required");
            return;
        }
        var result = await _taskWorktrees.HandOverAsync(message.TaskId, message.Branch, message.CommitMessage, ct);
        if (result.Outcome != TaskHandoffOutcomes.NoWorktree)
        {
            var othersWorking = _ptyTaskWorktrees.Values.Any(run => QueueWorktree.SamePath(run.Path, result.Path));
            if (await _taskWorktrees.ReleaseAsync(result.Path, othersWorking, ct) is { } state)
                await TrySendAsync(new TaskWorktreeMessage
                {
                    TaskId = state.TaskId, Path = state.Path, Branch = state.Branch, Head = state.Head,
                }, ct);
        }
        await SendAsync(new TaskHandoffMessage
        {
            RequestId = message.RequestId, TaskId = message.TaskId, Outcome = result.Outcome,
            Branch = result.Branch, Head = result.Head, Detail = result.Detail,
        }, ct);
    }

    /// <summary><c>task.worktrees.active</c>: the tasks still led by a workflow on this agent. The worktrees of the others
    /// are removed when they hold nothing uncommitted (their branch stays), and those unused for 30 days.</summary>
    private async Task HandleTaskWorktreesActiveAsync(IncomingMessage message, CancellationToken ct)
    {
        if (message.TaskIds is not { } active)
        {
            Log("task.worktrees.active ignored: taskIds is required");
            return;
        }
        var removed = await _taskWorktrees.RemoveInactiveAsync(_workingDirectory, active,
            path => _ptyTaskWorktrees.Values.Any(run => QueueWorktree.SamePath(run.Path, path)), ct);
        if (removed.Count > 0)
            Log($"Task worktrees removed for {removed.Count} task(s) no longer led by a workflow");
    }

    /// <summary>Whether the CLI of another terminal in the same folder is working right now. The previous task of
    /// the queue is not: it said <c>task done</c> and only ends its turn.</summary>
    private bool OtherCliWorking(string ptySessionId, string cwd)
    {
        string full;
        try { full = Path.GetFullPath(cwd); }
        catch { full = cwd; }
        return _ptyCwd.Any(entry => entry.Key != ptySessionId && entry.Value == full && _cliStates.Busy(entry.Key));
    }

    /// <summary>Whether a CLI is in the middle of a turn in <paramref name="cwd"/>, in a terminal of any agent of this
    /// process: the agents of a repository share its folder.</summary>
    private static bool AnyCliInTurn(string ptySessionId, string cwd)
    {
        string full;
        try { full = Path.GetFullPath(cwd); }
        catch { full = cwd; }
        return Clients.Keys.Any(client => client._ptyCwd.Any(entry =>
            entry.Key != ptySessionId && entry.Value == full && client._cliStates.InTurn(entry.Key)));
    }

    /// <summary>A fix is about to be typed in a terminal that is still open: photo of the folder first, then the
    /// backend types it (it waits for <c>review.round-started</c>).</summary>
    private async Task HandleReviewRoundStartAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || !Guid.TryParse(message.ReviewId, out var reviewId)
            || string.IsNullOrEmpty(message.PtySessionId))
        {
            Log("review.round-start ignored: requestId, reviewId and ptySessionId are required");
            return;
        }
        var ptySessionId = message.PtySessionId;
        var result = _ptySessions.ContainsKey(ptySessionId) && _ptyCwd.TryGetValue(ptySessionId, out var cwd)
            ? await _reviews.StartRoundAsync(reviewId, ptySessionId, cwd, kind: null, runId: null, taskId: null,
                OtherCliWorking(ptySessionId, cwd), WorkReviewTracker.SnapshotTimeout, ct)
            : new WorkReviewTracker.StartResult(null, ReviewDiffErrors.UnknownTerminal);
        await SendAsync(new ReviewRoundStartedMessage
        {
            RequestId = message.RequestId, ReviewId = reviewId, PtySessionId = ptySessionId,
            Round = result.Round, Error = result.Error,
        }, ct);
    }

    /// <summary>
    /// Someone asked for a review of a terminal's work (doc 63): its round ends now, or one is made from the terminal's
    /// base. The answer goes after the round's <c>review.changes</c>, so the backend has recorded it.
    /// </summary>
    private async Task HandleReviewRoundEndAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || !Guid.TryParse(message.ReviewId, out var reviewId)
            || string.IsNullOrEmpty(message.PtySessionId))
        {
            Log("review.round-end ignored: requestId, reviewId and ptySessionId are required");
            return;
        }
        var ptySessionId = message.PtySessionId;
        var result = _ptySessions.ContainsKey(ptySessionId)
            ? await _reviews.EndRoundOnRequestAsync(reviewId, ptySessionId, ct)
            : new WorkReviewTracker.EndResult(null, ReviewDiffErrors.UnknownTerminal);
        Log($"Review {reviewId} round asked in PTY {ptySessionId}: " + (result.Error ?? $"round {result.Round}"));
        await SendAsync(new ReviewRoundEndedMessage
        {
            RequestId = message.RequestId, ReviewId = reviewId, PtySessionId = ptySessionId,
            Round = result.Round, Error = result.Error,
        }, ct);
    }

    /// <summary>
    /// A CLI started in a terminal opened by hand or for a task: its first one gives the terminal the base a review asked
    /// from it starts from (doc 63). Not for a run, whose work is reviewed by the backend's own request.
    /// </summary>
    private void NoteSessionBase(string ptySessionId)
    {
        if (IsBackendManagedPtySession(ptySessionId) || _reviews.HasBase(ptySessionId)
            || !_ptyCwd.TryGetValue(ptySessionId, out var cwd))
            return;
        RunInBackground("session base", () => _reviews.NoteCliStartedAsync(ptySessionId, cwd, CancellationToken.None));
    }

    /// <summary>The diff of a review round, read from the photos on this machine.</summary>
    private async Task HandleReviewDiffRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || !Guid.TryParse(message.ReviewId, out var reviewId) || message.Round is not { } round)
        {
            Log("review.diff.request ignored: requestId, reviewId and round are required");
            return;
        }
        var answer = await _reviews.DiffAsync(message.RequestId, reviewId, round, message.Path, ct);
        Log($"Review {reviewId} round {round} diff: " + (answer.Error ?? (answer.Truncated ? "too large" : $"{answer.Diff?.Length ?? 0} chars")));
        await SendAsync(answer, ct);
    }

    /// <summary>An image kept with a review round (doc 70), read from this machine.</summary>
    private async Task HandleReviewCaptureRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || !Guid.TryParse(message.ReviewId, out var reviewId) || message.Image is not { Length: > 0 } image)
        {
            Log("review.capture.request ignored: requestId, reviewId and image are required");
            return;
        }
        var answer = await _reviews.CaptureAsync(message.RequestId, reviewId, image, ct);
        Log($"Review {reviewId} capture {image}: " + (answer.Error ?? $"{answer.Data!.Length} base64 chars"));
        await SendAsync(answer, ct);
    }

    /// <summary>An image kept with a run of tests (doc 73), read from this machine.</summary>
    private async Task HandleRunCaptureRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || !Guid.TryParse(message.RunId, out var runId) || message.Image is not { Length: > 0 } image)
        {
            Log("run.capture.request ignored: requestId, runId and image are required");
            return;
        }
        var answer = await _testCaptures.CaptureAsync(message.RequestId, runId, image, ct);
        Log($"Test run {runId} capture {image}: " + (answer.Error ?? $"{answer.Data!.Length} base64 chars"));
        await SendAsync(answer, ct);
    }

    /// <summary>
    /// The source of the script of a test (doc 73), read in this folder for the page of the test: the file as it is
    /// checked out here, which is the one an execution plays. Its content is never logged.
    /// </summary>
    private async Task HandleTestScriptRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || message.Path is not { Length: > 0 } file)
        {
            Log("test.script.request ignored: requestId and path are required");
            return;
        }
        var text = TestScriptSource.Read(_workingDirectory, file);
        var (branch, head) = text.Content is null ? (null, null) : await TestAppHost.ReadHeadAsync(_workingDirectory, ct);
        Log($"Test script {file}: " + (text.Error ?? $"{text.Content!.Length} chars sent"));
        await SendAsync(new TestScriptMessage { RequestId = message.RequestId, File = file, Content = text.Content, Branch = branch, Head = head, Error = text.Error }, ct);
    }

    /// <summary>
    /// Where the code explorer reads (side_hub docs/plans/2026-12-10-explorateur-de-code-design.md): the repository of
    /// the terminal named (the worktree of a task when it works there), or the agent's folder; null when that terminal
    /// is gone. Read as <c>pty.git-place</c> reads it, so the panel shows the branch the header shows.
    /// </summary>
    private async Task<PtyGitPlaces.Place?> FilesPlaceAsync(string? ptySessionId, CancellationToken ct)
    {
        var directory = _workingDirectory;
        if (ptySessionId is { Length: > 0 } pty)
        {
            if (!_ptySessions.ContainsKey(pty) || !_ptyCwd.TryGetValue(pty, out var cwd))
                return null;
            directory = cwd;
        }
        if (!Directory.Exists(directory))
            return null;
        return await PtyGitPlaces.ReadAsync(directory, ct) ?? new PtyGitPlaces.Place(directory, false, null, null, false);
    }

    /// <summary>The secrets the backend gave this agent's live terminals, masked in every file the explorer reads.</summary>
    private Func<string, string>? FilesMask()
    {
        var maskers = _ptySecrets
            .Where(entry => _ptySessions.ContainsKey(entry.Key))
            .Select(entry => SecretMasker.For(entry.Value.Env, entry.Value.Keys))
            .OfType<SecretMasker>()
            .ToList();
        return maskers.Count == 0 ? null : text => maskers.Aggregate(text, (masked, masker) => masker.Process(masked) + masker.Flush());
    }

    private static FilesPlace PlaceOf(PtyGitPlaces.Place place) => new()
    {
        Directory = place.Directory,
        Repository = place.Repository,
        Branch = place.Branch,
        Head = place.Head,
        Worktree = place.Worktree,
    };

    /// <summary>One folder of the code explorer, with what git says of its entries. Read when the person opens it.</summary>
    private async Task HandleFilesListRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            Log("files.list.request ignored: requestId is required");
            return;
        }
        var path = message.Path ?? string.Empty;
        if (await FilesPlaceAsync(message.PtySessionId, ct) is not { } place)
        {
            Log($"Folder '{path}' not listed: PTY {message.PtySessionId} is gone");
            await SendAsync(new FilesListMessage { RequestId = message.RequestId, Path = path, Error = FileExplorer.NoPlace }, ct);
            return;
        }
        var git = place.Repository && FileExplorer.Segments(path) is { } segments
            ? await GitStatus.ReadAsync(place.Directory, string.Join('/', segments), ct)
            : null;
        var listing = await Task.Run(() => FileExplorer.List(place.Directory, path, git), ct);
        Log($"Folder '{path}' in {place.Directory}: " + (listing.Error ?? $"{listing.Entries!.Count} entries{(listing.Truncated ? " (truncated)" : "")}{(place.Repository && git is null ? ", git did not answer" : "")}"));
        await SendAsync(new FilesListMessage
        {
            RequestId = message.RequestId,
            Path = path,
            Place = PlaceOf(place),
            Entries = listing.Entries?.Select(e => new FilesEntry { Name = e.Name, Kind = e.Kind, Size = e.Size, Git = e.Git, Ignored = e.Ignored }).ToList(),
            Truncated = listing.Truncated,
            Error = listing.Error,
        }, ct);
    }

    /// <summary>One file of the code explorer, read only. Its content is never logged.</summary>
    private async Task HandleFilesReadRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || message.Path is not { Length: > 0 } path)
        {
            Log("files.read.request ignored: requestId and path are required");
            return;
        }
        if (await FilesPlaceAsync(message.PtySessionId, ct) is not { } place)
        {
            Log($"File '{path}' not read: PTY {message.PtySessionId} is gone");
            await SendAsync(new FilesReadMessage { RequestId = message.RequestId, Path = path, Error = FileExplorer.NoPlace }, ct);
            return;
        }
        var mask = FilesMask();
        var reveal = message.Reveal == true;
        var file = await Task.Run(() => FileExplorer.Read(place.Directory, path, reveal, mask), ct);
        // The last commit's version for a diff: also for a deleted file, never for one that may hold secrets unasked
        OriginalContent? original = null;
        if (message.Original == true && (file.Error is null || file.Error == FileExplorer.NotFound))
        {
            var originalPath = message.OriginalPath is { Length: > 0 } from ? from : path;
            if (!reveal && FileExplorer.IsSensitive(System.IO.Path.GetFileName(originalPath.Replace('\\', '/').TrimEnd('/'))))
            {
                if (file.Error is null)
                    original = new(null, FileExplorer.Sensitive);
                else
                    file = file with { Error = FileExplorer.Sensitive };
            }
            // A place outside a repository: the repository one level below that holds the file (« Changements » lists them)
            else if (!place.Repository)
                original = await FileChanges.ReadOriginalBelowAsync(place.Directory, originalPath, mask, ct);
            else
                original = await FileChanges.ReadOriginalAsync(place.Directory, originalPath, mask, ct);
        }
        Log($"File '{path}' in {place.Directory}: " + (file.Error ?? $"{file.Size} bytes sent{(reveal ? " (asked to reveal)" : "")}")
            + (original is null ? "" : $", last commit's version: {original.Error ?? "sent"}"));
        await SendAsync(new FilesReadMessage
        {
            RequestId = message.RequestId,
            Path = path,
            Content = file.Content,
            Encoding = file.Encoding,
            MimeType = file.MimeType,
            Size = file.Size,
            ModifiedAt = file.ModifiedAt,
            Error = file.Error,
            Original = original?.Content,
            OriginalError = original?.Error,
        }, ct);
    }

    /// <summary>
    /// A search of the code explorer (lot 3) in the place's repository: « Aller au fichier », a text, the probable
    /// definitions or the references of a symbol. The query is logged by its length only: it can say what the code holds.
    /// </summary>
    private async Task HandleFilesSearchRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            Log("files.search.request ignored: requestId is required");
            return;
        }
        var kind = message.SearchKind ?? string.Empty;
        if (await FilesPlaceAsync(message.PtySessionId, ct) is not { } place)
        {
            Log($"Search not run: PTY {message.PtySessionId} is gone");
            await SendAsync(new FilesSearchMessage { RequestId = message.RequestId, Error = FileExplorer.NoPlace }, ct);
            return;
        }
        var listing = place.Repository
            ? await FileSearch.SearchAsync(place.Directory, kind, message.Query, message.Path, FilesMask(), ct)
            : new SearchListing(null, false, FileChanges.NoRepository);
        Log($"Search ({kind}, {message.Query?.Length ?? 0} chars) in {place.Directory}: "
            + (listing.Error ?? $"{listing.Results!.Count} results{(listing.Truncated ? " (truncated)" : "")}"));
        await SendAsync(new FilesSearchMessage
        {
            RequestId = message.RequestId,
            Place = PlaceOf(place),
            Results = listing.Results?.Select(r => new FilesSearchResult { Path = r.Path, Line = r.Line, Column = r.Column, Preview = r.Preview }).ToList(),
            Truncated = listing.Truncated,
            Error = listing.Error,
        }, ct);
    }

    /// <summary>
    /// The files of the place's repository that differ from its last commit, for the « Changements » view of the code
    /// explorer (lot 2): read when the person opens the view, and again when a turn of a CLI ends.
    /// </summary>
    private async Task HandleFilesChangesRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            Log("files.changes.request ignored: requestId is required");
            return;
        }
        if (await FilesPlaceAsync(message.PtySessionId, ct) is not { } place)
        {
            Log($"Changes not listed: PTY {message.PtySessionId} is gone");
            await SendAsync(new FilesChangesMessage { RequestId = message.RequestId, Error = FileExplorer.NoPlace }, ct);
            return;
        }
        // A place outside a repository (the agent's folder above its repositories): those one level below it, together
        var listing = place.Repository
            ? await FileChanges.ListAsync(place.Directory, ct, message.Since)
            : await FileChanges.ListBelowAsync(place.Directory, ct, message.Since);
        // Polled every few seconds while a CLI works: an unchanged list is not logged
        if (!listing.Unchanged)
            Log($"Changes in {place.Directory}: " + (listing.Error ?? $"{listing.Changes!.Count} files{(listing.Truncated ? " (truncated)" : "")}"
                + (listing.Repositories is { } below ? $" in {below.Count} repositories below" : "")));
        await SendAsync(new FilesChangesMessage
        {
            RequestId = message.RequestId,
            Place = PlaceOf(place),
            Changes = listing.Changes?.Select(c => new FilesChange
            {
                Path = c.Path, Git = c.Git, OriginalPath = c.OriginalPath, Staged = c.Staged, Unstaged = c.Unstaged,
                Added = c.Added, Removed = c.Removed, ModifiedAt = c.ModifiedAt,
            }).ToList(),
            Truncated = listing.Truncated,
            Fingerprint = listing.Fingerprint,
            Unchanged = listing.Unchanged,
            Repositories = listing.Repositories,
            Error = listing.Error,
        }, ct);
    }

    /// <summary>
    /// Whether this machine has the prerequisites of a workflow (side_hub doc 78), for its launch dialog: programs on
    /// the PATH, files of the repository on its default branch.
    /// </summary>
    private async Task HandlePrerequisitesCheckAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            Log("prerequisites.check ignored: requestId is required");
            return;
        }
        var (commands, files) = await PrerequisitesCheck.CheckAsync(
            _workingDirectory, message.Commands, message.Files, McpCommandCheck.IsFoundAsync, ct);
        var missing = commands.Where(c => !c.Value).Select(c => c.Key).Concat(files.Where(f => !f.Value).Select(f => f.Key)).ToList();
        Log($"Prerequisites checked ({commands.Count} command(s), {files.Count} file(s)): " +
            (missing.Count == 0 ? "all found" : "missing " + string.Join(", ", missing)));
        await SendAsync(new PrerequisitesResultMessage { RequestId = message.RequestId, Commands = commands, Files = files }, ct);
    }

    /// <summary>
    /// The conversation of a CLI session read whole, for its row in SideHub's Pilotage: a session over (or still going)
    /// that nobody follows in Conversation mode. Found by its id wherever its CLI wrote it on this machine, read with the
    /// parser of the Conversation mode; masked with the secrets of its PTY while it runs (a PTY that ended took them with
    /// it). Its content is never logged.
    /// </summary>
    private async Task HandleCliSessionConversationRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || message.Provider is not { Length: > 0 } provider || message.CliSessionId is not { Length: > 0 } cliSessionId)
        {
            Log("cli-session.conversation.request ignored: requestId, provider and cliSessionId are required");
            return;
        }
        CliSessionConversationMessage Failure(string error) => new() { RequestId = message.RequestId, Error = error };

        if (!ConversationFeed.Supports(provider) || !_lastMessageReaders.TryGetValue(provider, out var reader)
            || ConversationFeed.ParserFor(provider, _workingDirectory, ConversationImageDirectories()) is not { } parser)
        {
            await SendAsync(Failure("unsupported"), ct);
            return;
        }
        if (!FifoNotification.IsValidCliSessionId(cliSessionId))
        {
            await SendAsync(Failure("not-found"), ct);
            return;
        }
        var masker = message.PtySessionId is { } pty && _ptySecrets.TryGetValue(pty, out var secrets) ? SecretMasker.For(secrets.Env, secrets.Keys) : null;
        CliSessionConversationMessage answer;
        try
        {
            answer = await Task.Run(() =>
            {
                if (reader.SessionFiles(_workingDirectory, cliSessionId).FirstOrDefault() is not { } path || !File.Exists(path))
                    return Failure("not-found");
                var replay = ConversationFeed.ReadAll(provider, cliSessionId, path, parser,
                    text => text is not null && masker is not null ? masker.Process(text) + masker.Flush() : text);
                foreach (var type in replay.Unrecognized)
                    Log($"Conversation line not recognized in CLI session {cliSessionId} (provider={provider} cli={VersionInfo.CachedCliVersions?.GetValueOrDefault(provider) ?? "?"} type={type})");
                return new CliSessionConversationMessage { RequestId = message.RequestId, Events = replay.Events, Truncated = replay.Truncated };
            }, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            answer = Failure("failed");
        }
        Log(answer.Error is { } error
            ? $"Conversation of CLI session {cliSessionId} not read: {error} (provider={provider})"
            : $"Conversation of CLI session {cliSessionId} read: {answer.Events!.Count} events{(answer.Truncated ? ", older ones left out" : "")} (provider={provider})");
        await SendAsync(answer, ct);
    }

    /// <summary>A run of tests going on in a PTY: its folder, when it started, and its secrets (masked in the titles of its images).</summary>
    /// <param name="LocalExecution">Its execution, when it plays the application this agent started for it.</param>
    private sealed record TestRun(Guid RunId, string Cwd, DateTimeOffset StartedAt, Dictionary<string, string>? Env, List<string>? SecretKeys,
        Guid? LocalExecution = null);

    /// <summary>A run of a local test execution, and the application it plays.</summary>
    private sealed record LocalTestRun(Guid ExecutionId, TestAppStarted App);

    /// <summary>
    /// Before the PTY of a run of a local test execution (doc 73): the application of its execution is started, or found
    /// running, and the backend told where it plays (<c>test.app.started</c>). Null when it could not be made ready:
    /// the PTY is refused with the reason (<c>test-app-failed</c> and its detail), nothing is started.
    /// </summary>
    /// <summary>The checkout a question or peer review run reads could not be prepared: nothing of the PTY stays, and
    /// the backend is told why (<paramref name="failure"/>, already one line with the paths shortened).</summary>
    private async Task RefuseCheckoutAsync(string ptySessionId, string reason, string? failure, CancellationToken ct)
    {
        CleanupNotifyFifo(ptySessionId);
        await TrySendAsync(new PtyStartRefusedMessage { PtySessionId = ptySessionId, Reason = reason, Detail = failure }, ct);
    }

    private async Task<LocalTestRun?> EnsureTestAppAsync(string ptySessionId, IncomingMessage message, CancellationToken ct)
    {
        var env = message.AdditionalEnv!;
        string? failure;
        if (!Guid.TryParse(env.GetValueOrDefault(TestAppHost.ExecutionVariable), out var executionId)
            || RunUsageCollector.ResolveRunId(ptySessionId, env) is not { } runId)
            failure = $"The run does not say which test execution it belongs to ({TestAppHost.ExecutionVariable}): no application was started.";
        else
        {
            // A masker of its own: the PTY's follows its output, chunk after chunk.
            var result = await _testApp.EnsureAsync(executionId, env.GetValueOrDefault(TestAppHost.UrlVariable),
                SecretMasker.For(env, message.SecretKeys), ct);
            if (result.Started is { } app)
            {
                await TrySendAsync(new TestAppStartedMessage
                {
                    ExecutionId = executionId, RunId = runId, Directory = app.Directory, Worktree = app.Worktree,
                    Branch = app.Branch, Head = app.Head, ReadyAfterMs = app.ReadyAfterMs, Reused = app.Reused,
                }, ct);
                return new LocalTestRun(executionId, app);
            }
            failure = result.Failure;
        }
        Log($"PTY {ptySessionId} not started: the application of its test execution is not ready");
        await TrySendAsync(new PtyStartRefusedMessage
        {
            PtySessionId = ptySessionId, Reason = PtyStartRefusedMessage.TestAppFailed, Detail = failure,
        }, ct);
        return null;
    }

    /// <summary>Whether the PTY of a run of this local test execution is alive: it keeps the application running.</summary>
    private bool HasLiveTestTerminal(Guid executionId) =>
        _testRuns.Any(run => run.Value.LocalExecution == executionId
                             && _ptySessions.TryGetValue(run.Key, out var session) && session.Executor.IsRunning);

    /// <summary>
    /// The images the CLIs of a terminal saw since a moment (doc 70): the tool calls of their transcripts, read with the
    /// parser of the Conversation mode, in the order they came. Titles masked with the PTY's secrets while it has them
    /// (a run of tests keeps its own until its images are read).
    /// </summary>
    private IReadOnlyList<WorkReviewTracker.SeenImage> ReadSeenImages(
        string ptySessionId, string cwd, IReadOnlyList<KeyValuePair<string, string>> cliSessions, DateTimeOffset since)
    {
        var seen = new List<WorkReviewTracker.SeenImage>();
        var masker = _ptySecrets.TryGetValue(ptySessionId, out var secrets) ? SecretMasker.For(secrets.Env, secrets.Keys)
            : _testRuns.TryGetValue(ptySessionId, out var testRun) ? SecretMasker.For(testRun.Env, testRun.SecretKeys)
            : null;
        foreach (var (cliSessionId, provider) in cliSessions.Distinct())
        {
            if (!_lastMessageReaders.TryGetValue(provider, out var reader)
                || ConversationFeed.ParserFor(provider, cwd) is not { } parser
                || reader.SessionFiles(cwd, cliSessionId).FirstOrDefault() is not { } path
                || !File.Exists(path))
                continue;
            parser.Images.WithoutFiles = SandboxFiles.Contains(path);
            var calls = new Dictionary<string, ConversationEvent>(StringComparer.Ordinal);
            foreach (var line in new JsonlTail(path, ConversationFeed.MaxLineBytes).ReadNewLines())
                foreach (var e in parser.Parse(line))
                    if (e is { Kind: ConversationKinds.Tool, Images.Count: > 0 })
                        calls[e.Id] = e;
            foreach (var image in parser.Images.All())
                if (image.At is not { } at || at >= since.UtcDateTime)
                    if (calls.TryGetValue(image.CallId, out var call))
                        seen.Add(new WorkReviewTracker.SeenImage(image, call.Tool,
                            ConversationText.Cap(masker is null || call.Title is null ? call.Title : masker.Process(call.Title) + masker.Flush(), ConversationText.MaxTitleLength)));
        }
        return seen.OrderBy(s => s.Image.At ?? DateTime.MaxValue).ToList();
    }

    /// <summary>Pushes the commit a person confirmed in SideHub (doc 58); the fresh git.outgoing goes out before the answer.</summary>
    private async Task HandleGitPushRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(message.RequestId) || string.IsNullOrWhiteSpace(message.Head))
        {
            Log("git.push.request ignored: requestId and head are required");
            return;
        }
        await SendAsync(await _outgoing.PushAsync(message.RequestId, message.Head, ct), ct);
    }

    private async Task HandlePtyHistoryRequestAsync(IncomingMessage message, CancellationToken ct)
    {
        var requestId = message.RequestId ?? Guid.NewGuid().ToString();
        var ptySessionId = message.PtySessionId;

        if (!string.IsNullOrEmpty(ptySessionId))
        {
            if (_ptySessions.TryGetValue(ptySessionId, out var session) && session.Executor.IsRunning)
            {
                var hist = session.Executor.GetBufferedOutput();
                var size = session.Executor.BufferSize;
                Log($"Sending PTY {ptySessionId} history ({size} bytes)");
                await SendAsync(new PtyHistoryMessage { Data = hist, BufferSize = size, RequestId = requestId, PtySessionId = ptySessionId }, ct);
            }
            else
            {
                await SendAsync(new PtyHistoryMessage { Data = "", BufferSize = 0, RequestId = requestId, PtySessionId = ptySessionId }, ct);
            }
            return;
        }

        if (_ptyExecutor?.IsRunning != true)
        {
            Log("PTY history requested but no session running");
            await SendAsync(new PtyHistoryMessage { Data = "", BufferSize = 0, RequestId = requestId }, ct);
            return;
        }

        var history = _ptyExecutor.GetBufferedOutput();
        var bufferSize = _ptyExecutor.BufferSize;
        Log($"Sending PTY history ({bufferSize} bytes)");
        await SendAsync(new PtyHistoryMessage { Data = history, BufferSize = bufferSize, RequestId = requestId }, ct);
    }

    /// <summary>
    /// After reconnecting to backend, report any PTY sessions still alive
    /// so the backend can restore PtyOutputNotifier state and notify frontends.
    /// </summary>
    private async Task ReportAlivePtySessionsAsync(CancellationToken ct)
    {
        foreach (var (ptySessionId, session) in _ptySessions)
        {
            if (session.Executor.IsRunning)
            {
                Log($"Reporting alive PTY session {ptySessionId} (shell: {session.Shell})");
                // Reattached: the process (and any CLI inside it) survived, so the
                // frontend must not auto-type `<provider> --resume` into it.
                await SendAsync(session.StartedMessage(ptySessionId, reattached: true), ct);
                await ReportCliSessionAsync(ptySessionId, ct);
                if (_cliStates.Current(ptySessionId) is { } cliState)
                    await SendAsync(cliState, ct);
                if (_cliMessages.Current(ptySessionId) is { } cliMessage)
                    await SendAsync(cliMessage, ct);
                if (session.Executor.Foreground is { } foreground)
                    await SendAsync(new PtyForegroundMessage { PtySessionId = ptySessionId, Process = foreground.Process }, ct);
                await ReportOpenBrowserAsync(ptySessionId, ct);
            }
        }

        if (_ptyExecutor?.IsRunning == true)
        {
            Log("Reporting alive legacy PTY session");
            await SendAsync(new PtyStartedMessage
            {
                Shell = _currentPtyShell ?? SystemInfoProvider.GetDefaultShell(),
                Reattached = true,
                StartedAt = _currentPtyStartedAt,
            }, ct);
        }
    }

    /// <summary>The backend keeps CLI sessions in memory only: after it restarts, tell it again which
    /// conversation runs in the PTY and its title.</summary>
    private async Task ReportCliSessionAsync(string ptySessionId, CancellationToken ct)
    {
        if (!_ptyCliSessions.TryGetValue(ptySessionId, out var cliSession))
        {
            if (_ptyCliLaunches.TryGetValue(ptySessionId, out var launched))
                await SendAsync(new PtyCliLaunchedMessage { PtySessionId = ptySessionId, Provider = launched }, ct);
            return;
        }
        await SendAsync(new PtyCliSessionStartedMessage
        {
            PtySessionId = ptySessionId,
            Provider = cliSession.Provider,
            CliSessionId = cliSession.CliSessionId,
            Replayed = true,
        }, ct);
        if (cliSession.Title is { } title)
        {
            await SendAsync(new PtyCliSessionTitledMessage
            {
                PtySessionId = ptySessionId,
                CliSessionId = cliSession.CliSessionId,
                Title = title,
            }, ct);
        }
    }

    private static int CalculateReconnectDelay(int attempts)
    {
        var delay = (int)(MinReconnectDelayMs * Math.Pow(BackoffMultiplier, attempts));
        return Math.Min(delay, MaxReconnectDelayMs);
    }

    public async ValueTask DisposeAsync()
    {
        Clients.TryRemove(this, out _);
        _updates?.Detach(this);
        StopHeartbeat();
        _outgoing.Dispose();
        _defaultBranchTip.Dispose();
        _gitPlaces.Dispose();
        _cliSessionUsageTimer?.Dispose();
        _cliSessionUsageTimer = null;
        _rebootCheckTimer?.Dispose();
        _rebootCheckTimer = null;
        _sandboxCheckTimer?.Dispose();
        _sandboxCheckTimer = null;
        _sandboxLoginTimer?.Dispose();
        _sandboxLoginTimer = null;
        // The application of a local test execution does not outlive the agent that started it.
        await _testApp.DisposeAsync();
        await _lsp.DisposeAsync();
        // The terminals' browsers do not outlive the agent, nor their temporary profiles
        await Task.WhenAll(_ptyBrowsers.Keys.ToList().Select(CloseBrowserAsync));

        // Dispose multi-PTY sessions
        // Together: each one may give its CLI a moment to end, and the updater only waits 25 s for the agent
        await Task.WhenAll(_ptySessions.Select(async entry =>
        {
            try { await entry.Value.Executor.DisposeAsync(); } catch { }
            CleanupNotifyFifo(entry.Key);
        }));
        await _sandboxes.StopAllAsync();
        _ptySessions.Clear();
        _ptyLastActivity.Clear();
        _ptyLastOutput.Clear();
        _ptyCwd.Clear();
        _ptyCliSessions.Clear();
        _ptyCliLaunches.Clear();
        foreach (var sid in _codexTurnWatches.Keys.ToList())
            StopCodexTurnWatch(sid);
        _cliStates.ClearAll();
        _cliMessages.ClearAll();
        StopAllConversationWatches();
        foreach (var cts in _ptyFifoReaders.Values)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        _ptyFifoReaders.Clear();
        foreach (var cts in _claudeTitleWatchers.Values)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        _claudeTitleWatchers.Clear();

        if (_ptyExecutor != null)
        {
            await _ptyExecutor.DisposeAsync();
            _ptyExecutor = null;
        }
        if (_ws != null)
        {
            if (_ws.State == WebSocketState.Open)
            {
                try
                {
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Disposing", CancellationToken.None);
                }
                catch
                {
                    // Ignore
                }
            }
            _ws.Dispose();
        }
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using SideHub.Agent.Sandbox;

namespace SideHub.Agent.Models;

public class CommandExecuteMessage
{
    [JsonPropertyName("type")]
    public string Type => "command.execute";

    [JsonPropertyName("commandId")]
    public required string CommandId { get; init; }

    [JsonPropertyName("command")]
    public required string Command { get; init; }

    [JsonPropertyName("shell")]
    public required string Shell { get; init; }
}

public class CommandOutputMessage
{
    [JsonPropertyName("type")]
    public string Type => "command.output";

    [JsonPropertyName("commandId")]
    public required string CommandId { get; init; }

    [JsonPropertyName("stream")]
    public required string Stream { get; init; }

    [JsonPropertyName("data")]
    public required string Data { get; init; }
}

public class CommandCompletedMessage
{
    [JsonPropertyName("type")]
    public string Type => "command.completed";

    [JsonPropertyName("commandId")]
    public required string CommandId { get; init; }

    [JsonPropertyName("exitCode")]
    public required int ExitCode { get; init; }
}

public class CommandFailedMessage
{
    [JsonPropertyName("type")]
    public string Type => "command.failed";

    [JsonPropertyName("commandId")]
    public required string CommandId { get; init; }

    [JsonPropertyName("exitCode")]
    public required int ExitCode { get; init; }

    [JsonPropertyName("error")]
    public required string Error { get; init; }
}

public class CommandBusyMessage
{
    [JsonPropertyName("type")]
    public string Type => "command.busy";

    [JsonPropertyName("commandId")]
    public required string CommandId { get; init; }

    [JsonPropertyName("reason")]
    public string Reason => "Agent is already executing a command";
}

public class IncomingMessage
{
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("commandId")]
    public string? CommandId { get; init; }

    [JsonPropertyName("command")]
    public string? Command { get; init; }

    [JsonPropertyName("shell")]
    public string? Shell { get; init; }

    [JsonPropertyName("input")]
    public string? Input { get; init; }

    [JsonPropertyName("columns")]
    public int? Columns { get; init; }

    [JsonPropertyName("rows")]
    public int? Rows { get; init; }

    /// <summary>pty.start: a person opens this session, the repository's folder is brought up to date first
    /// (<see cref="FolderUpdater"/>).</summary>
    [JsonPropertyName("updateFolder")]
    public bool UpdateFolder { get; init; }

    [JsonPropertyName("requestId")]
    public string? RequestId { get; init; }

    /// <summary>agent.update: the release to install ("1.0.91") and its tag ("v1.0.91").</summary>
    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("tag")]
    public string? Tag { get; init; }

    /// <summary>agent.update: "when-idle" (default) or "now".</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; init; }

    [JsonPropertyName("workingDirectory")]
    public string? WorkingDirectory { get; init; }

    /// <summary><c>pty.start</c>: the terminal runs in a sandbox, or is refused.</summary>
    [JsonPropertyName("sandbox")]
    public SandboxRequest? Sandbox { get; init; }

    /// <summary><c>pty.conversation.watch</c>: whether someone looks at the PTY in Conversation mode (doc 69).</summary>
    /// <summary>Image of a conversation asked by a viewer (<c>pty.conversation.image</c>): a file name in the attachments folder.</summary>
    [JsonPropertyName("image")]
    public string? Image { get; init; }

    [JsonPropertyName("on")]
    public bool? On { get; init; }

    /// <summary><c>pty.browser.watch</c>: whether someone looks at the PTY's browser (frames are sent meanwhile).</summary>
    [JsonPropertyName("watch")]
    public bool? Watch { get; init; }

    /// <summary><c>pty.mask-secret</c>: a secret that appeared while the PTY runs (a value a test just set, SideHub doc 73),
    /// to mask in its output from now on.</summary>
    [JsonPropertyName("value")]
    public string? Value { get; init; }

    // file.write fields
    [JsonPropertyName("path")]
    public string? Path { get; init; }

    /// <summary><c>files.read.request</c>: the person asked to see a file that may hold secrets (side_hub explorer design).</summary>
    [JsonPropertyName("reveal")]
    public bool? Reveal { get; init; }

    /// <summary><c>files.read.request</c>: also send the file as the last commit holds it, for its diff (explorer, lot 2).</summary>
    [JsonPropertyName("original")]
    public bool? Original { get; init; }

    /// <summary><c>files.read.request</c> with <c>original</c>: where a renamed file was in the last commit.</summary>
    [JsonPropertyName("originalPath")]
    public string? OriginalPath { get; init; }

    /// <summary><c>files.changes.request</c>: the fingerprint of the list the page shows; the same one is answered
    /// <c>unchanged</c>, without the list (the « Changements » view polls it while a CLI works).</summary>
    [JsonPropertyName("since")]
    public string? Since { get; init; }

    /// <summary><c>files.search.request</c>: files, text, definition or references (explorer, lot 3).</summary>
    [JsonPropertyName("kind")]
    public string? SearchKind { get; init; }

    /// <summary><c>files.search.request</c>: a part of a file's path, a text, or a symbol.</summary>
    [JsonPropertyName("query")]
    public string? Query { get; init; }

    /// <summary><c>prerequisites.check</c>: programs looked up on the PATH, and files of the repository.</summary>
    [JsonPropertyName("commands")]
    public string[]? Commands { get; init; }

    [JsonPropertyName("files")]
    public string[]? Files { get; init; }

    [JsonPropertyName("data")]
    public string? Data { get; init; }

    /// <summary><c>lsp.open</c>, <c>lsp.message</c>, <c>lsp.close</c>: the session of a page with a language server (explorer, lot 4).</summary>
    [JsonPropertyName("lspSessionId")]
    public string? LspSessionId { get; init; }

    /// <summary><c>lsp.open</c>: which language server (<c>LspCatalog</c>).</summary>
    [JsonPropertyName("server")]
    public string? Server { get; init; }

    [JsonPropertyName("ptyPaste")]
    public string? PtyPaste { get; init; }

    [JsonPropertyName("ptySessionId")]
    public string? PtySessionId { get; init; }

    /// <summary><c>cli-session.conversation.request</c>: the CLI session whose transcript to read, and its CLI.</summary>
    [JsonPropertyName("cliSessionId")]
    public string? CliSessionId { get; init; }

    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    /// <summary>pty.start, review.round-start, review.diff.request: the work review (a GUID) the terminal's rounds belong
    /// to. On pty.start, the backend asks for the work done in this terminal to be reviewed.</summary>
    [JsonPropertyName("reviewId")]
    public string? ReviewId { get; init; }

    /// <summary>run.capture.request: the run of tests (a GUID) whose image is asked.</summary>
    [JsonPropertyName("runId")]
    public string? RunId { get; init; }

    /// <summary>task.worktrees.active: the tasks (GUIDs) still led by a workflow on this agent; the worktrees of the
    /// others are removed.</summary>
    [JsonPropertyName("taskIds")]
    public List<string>? TaskIds { get; init; }

    /// <summary>test.app.stop: the local test execution (a GUID) that is over, whose application is stopped.</summary>
    [JsonPropertyName("executionId")]
    public string? ExecutionId { get; init; }

    /// <summary>git.push.request: the commit the push was confirmed for (it must still be HEAD).</summary>
    [JsonPropertyName("head")]
    public string? Head { get; init; }

    /// <summary><c>task.worktree.status.request</c>, <c>task.handoff.request</c>: the task whose worktree is meant.</summary>
    [JsonPropertyName("taskId")]
    public string? TaskId { get; init; }

    /// <summary><c>task.handoff.request</c>: the branch to make when the task's worktree is on none.</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    /// <summary><c>task.handoff.request</c>: the commit message of the changed files.</summary>
    [JsonPropertyName("message")]
    public string? CommitMessage { get; init; }

    /// <summary>review.diff.request: which round of the review.</summary>
    [JsonPropertyName("round")]
    public int? Round { get; init; }

    [JsonPropertyName("attachment")]
    public TerminalAttachmentPayload? Attachment { get; init; }

    // pty.start: optional dict of extra env vars to merge into the PTY environment
    // (workflow execution context, run token…). Filtered by PtyEnvironmentPolicy: only SIDEHUB_* and an allow-list.
    [JsonPropertyName("additionalEnv")]
    public Dictionary<string, string>? AdditionalEnv { get; init; }

    // pty.start: the additionalEnv keys whose values are secrets (workspace secrets): the agent replaces
    // those values with *** in pty.output and in the replayed history (SecretMasker).
    [JsonPropertyName("secretKeys")]
    public List<string>? SecretKeys { get; init; }

    // pty.start: the workspace MCP servers the run may use, values referencing secrets of additionalEnv as ${NAME}.
    // Checked by McpServerPolicy and handed to sidehub-cli launch, which gives them to the CLI.
    [JsonPropertyName("mcpServers")]
    public List<PtyMcpServer>? McpServers { get; init; }
}

/// <summary>One entry of <c>pty.start.mcpServers</c>: <c>command</c>/<c>args</c>/<c>env</c> for the <c>stdio</c>
/// transport, <c>url</c>/<c>headers</c> for <c>http</c>.</summary>
public class PtyMcpServer
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("revision")]
    public int? Revision { get; init; }

    [JsonPropertyName("transport")]
    public string? Transport { get; init; }

    [JsonPropertyName("command")]
    public string? Command { get; init; }

    [JsonPropertyName("args")]
    public List<string>? Args { get; init; }

    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; init; }

    // stdio: the secrets (of additionalEnv) the agent writes to a private file in the secretsFile format (dotenv, raw),
    // whose path replaces ${secrets_file} in args and env (McpSecretsFiles). Both absent for a server without a file.
    [JsonPropertyName("secrets")]
    public List<string>? Secrets { get; init; }

    [JsonPropertyName("secretsFile")]
    public string? SecretsFile { get; init; }
}

public class TerminalAttachmentPayload
{
    [JsonPropertyName("fileName")]
    public string? FileName { get; init; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; init; }

    [JsonPropertyName("base64Data")]
    public string? Base64Data { get; init; }
}

public class PtyOutputMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.output";

    [JsonPropertyName("data")]
    public required string Data { get; init; }

    [JsonPropertyName("ptySessionId")]
    public string? PtySessionId { get; init; }
}

public class PtyStartedMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.started";

    [JsonPropertyName("shell")]
    public required string Shell { get; init; }

    [JsonPropertyName("ptySessionId")]
    public string? PtySessionId { get; init; }

    /// <summary>
    /// True when we reused an already-running PTY for this ptySessionId.
    /// False (default) when a fresh PTY was just spawned. The frontend uses
    /// this to decide whether to auto-resume a previously-captured CLI session.
    /// </summary>
    [JsonPropertyName("reattached")]
    public bool Reattached { get; init; }

    /// <summary>
    /// When the PTY was spawned (UTC), the same on every report of it: a reattach or the replay after a
    /// backend reconnect sends the original time, so the backend does not show the session as just started.
    /// Ignored by older backends.
    /// </summary>
    [JsonPropertyName("startedAt")]
    public DateTime? StartedAt { get; init; }

    /// <summary>It runs in a sandbox (a container of this machine). The backend types nothing in a terminal it asked to be
    /// one and that does not say so.</summary>
    [JsonPropertyName("sandbox"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Sandbox { get; init; }

    /// <summary>What the repository's folder became before this session, when there is something to say
    /// (<see cref="FolderUpdater"/>). Ignored by older backends.</summary>
    [JsonPropertyName("folder"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FolderUpdate? Folder { get; init; }
}

/// <summary>
/// Where a terminal works (<see cref="PtyGitPlaces"/>): the repository its folder is in, the branch checked out there and
/// whether it is a linked worktree (the task queue's, doc 71). The cockpit shows it and reads the terminal's git changes
/// there. Ignored by older backends.
/// </summary>
public class PtyGitPlaceMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.git-place";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    /// <summary>The repository's top folder, or the terminal's folder when it is not in a repository.</summary>
    [JsonPropertyName("directory")]
    public required string Directory { get; init; }

    [JsonPropertyName("repository")]
    public bool Repository { get; init; }

    /// <summary>The branch checked out; null when HEAD is detached (see <see cref="Head"/>) or outside a repository.</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    /// <summary>The short sha of a detached HEAD; null otherwise.</summary>
    [JsonPropertyName("head")]
    public string? Head { get; init; }

    /// <summary>The folder is a linked worktree, not the repository's main checkout.</summary>
    [JsonPropertyName("worktree")]
    public bool Worktree { get; init; }

    /// <summary>No uncommitted change, untracked files included; null when not known (outside a repository, git did not answer).</summary>
    [JsonPropertyName("clean")]
    public bool? Clean { get; init; }
}

/// <summary>
/// The agent will not start the PTY a <c>pty.start</c> asked for, and says why, so the backend fails the run at once
/// and the terminal tells the user, instead of waiting for a <c>pty.started</c> that never comes. Ignored by older
/// backends (they still time out).
/// </summary>
/// <summary>
/// A run of a task ended in the task's worktree: where the ticket's work is, and on which branch, so that SideHub shows
/// it in the task. Sent after the branch was freed.
/// </summary>
public class TaskWorktreeMessage
{
    [JsonPropertyName("type")]
    public string Type => "task.worktree";

    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }

    [JsonPropertyName("runId")]
    public string? RunId { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary>The ticket's branch, as the CLI named it; null until a run made one.</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    [JsonPropertyName("head")]
    public string? Head { get; init; }
}

/// <summary>Answer to <c>task.worktree.status.request</c>: what the task's worktree holds, for "Passer la main". Read
/// locally, no fetch. <c>error</c>: <c>no-worktree</c> (this agent has none for the task), <c>git-failed</c>.</summary>
public class TaskWorktreeStatusMessage
{
    [JsonPropertyName("type")]
    public string Type => "task.worktree.status";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary>The ticket's branch (checked out, or the one the worktree is detached on); null when on none.</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    [JsonPropertyName("head")]
    public string? Head { get; init; }

    /// <summary>The files not committed, <see cref="SideHub.Agent.TaskWorktrees.MaxChanges"/> at most.</summary>
    [JsonPropertyName("changes")]
    public required List<TaskWorktreeChangeItem> Changes { get; init; }

    [JsonPropertyName("changesTruncated")]
    public bool ChangesTruncated { get; init; }

    /// <summary>Commits not on the upstream (not on any branch of origin without one), as of the last fetch.</summary>
    [JsonPropertyName("ahead")]
    public int? Ahead { get; init; }

    /// <summary>What the branch follows (<c>origin/feature/x</c>); null when nothing.</summary>
    [JsonPropertyName("upstream")]
    public string? Upstream { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

public class TaskWorktreeChangeItem
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary><c>modified</c>, <c>added</c>, <c>deleted</c>, <c>renamed</c>, <c>untracked</c>, <c>conflicted</c>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }
}

/// <summary>Answer to <c>task.handoff.request</c>, sent after the <c>task.worktree</c> that announces the worktree's
/// state. <c>outcome</c>: <c>pushed</c>, <c>nothing</c>, <c>rejected</c>, <c>failed</c>, <c>no-worktree</c>,
/// <c>no-branch</c>.</summary>
public class TaskHandoffMessage
{
    [JsonPropertyName("type")]
    public string Type => "task.handoff";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }

    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    [JsonPropertyName("head")]
    public string? Head { get; init; }

    /// <summary>Why it did not push: a sentence, or the last line git wrote (credentials of URLs masked).</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}

public class PtyStartRefusedMessage
{
    /// <summary>The updater is replacing the agent: anything started now would be cut within seconds.</summary>
    public const string AgentUpdating = "agent-updating";
    /// <summary>The application a run of a local test execution plays could not be made ready (<see cref="Detail"/> says why).</summary>
    public const string TestAppFailed = "test-app-failed";
    /// <summary>The command of a stdio MCP server of the run is not found on this machine (<see cref="Detail"/> names the
    /// server and the command): the CLI would start and fail on it.</summary>
    public const string McpCommandMissing = "mcp-command-missing";
    /// <summary>The run's task worktree cannot take its branch: checked out in another folder (the developer's), or
    /// git refused (<see cref="Detail"/> says where and what to do).</summary>
    public const string TaskWorktreeRefused = "task-worktree-refused";
    /// <summary>The checkout a question run reads could not be prepared (<see cref="Detail"/>: the git step and its
    /// error, or the step the time ran out in).</summary>
    public const string QuestionCheckoutFailed = "question-checkout-failed";
    /// <summary>The checkout of the reviewed round a peer review run reads could not be prepared (<see cref="Detail"/>
    /// says why).</summary>
    public const string ReviewCheckoutFailed = "review-checkout-failed";
    /// <summary>Before one of <c>SandboxRefusals</c>: the sandbox asked for cannot start. Nothing is started instead.</summary>
    public const string SandboxPrefix = "sandbox-";

    [JsonPropertyName("type")]
    public string Type => "pty.start-refused";

    [JsonPropertyName("ptySessionId")]
    public string? PtySessionId { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }

    /// <summary>What a person needs to fix it, when the reason alone does not tell: a sentence or two, then the last
    /// lines of what failed, secrets of the PTY masked, 600 characters at most.</summary>
    [JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }
}

/// <summary>
/// Answer to <c>cli-session.conversation.request</c>: the conversation of a CLI session read whole in its transcript, for
/// SideHub's Pilotage, or why not (<c>error</c>: <c>unsupported</c>, <c>not-found</c>, <c>failed</c>). Relayed to the
/// person who asked, never kept by the backend.
/// </summary>
public class CliSessionConversationMessage
{
    [JsonPropertyName("type")]
    public string Type => "cli-session.conversation";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("events"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SideHub.Agent.Conversation.ConversationEvent>? Events { get; init; }

    /// <summary>Older events were left out (<see cref="SideHub.Agent.Conversation.ConversationFeed.MaxReplayEvents"/>).</summary>
    [JsonPropertyName("truncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Truncated { get; init; }

    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>
/// Answer to <c>prerequisites.check</c> (side_hub doc 78): for each program and each file asked, whether it was found.
/// </summary>
public class PrerequisitesResultMessage
{
    [JsonPropertyName("type")]
    public string Type => "prerequisites.result";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("commands")]
    public required Dictionary<string, bool> Commands { get; init; }

    [JsonPropertyName("files")]
    public required Dictionary<string, bool> Files { get; init; }
}

/// <summary>
/// Answer to <c>test.script.request</c> (doc 73): the source of the Playwright file of a scripted test, read in the
/// folder of the agent, with the commit it is at; or why it could not be read (<c>error</c>).
/// </summary>
public class TestScriptMessage
{
    [JsonPropertyName("type")]
    public string Type => "test.script";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("file")]
    public required string File { get; init; }

    [JsonPropertyName("content")]
    public string? Content { get; init; }

    /// <summary>The branch checked out in the folder (null when detached) and the commit the file was read at.</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    [JsonPropertyName("head")]
    public string? Head { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>Where the explorer reads (side_hub docs/plans/2026-12-10-explorateur-de-code-design.md), as <c>pty.git-place</c> says it.</summary>
public class FilesPlace
{
    [JsonPropertyName("directory")]
    public required string Directory { get; init; }

    [JsonPropertyName("repository")]
    public bool Repository { get; init; }

    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    [JsonPropertyName("head")]
    public string? Head { get; init; }

    [JsonPropertyName("worktree")]
    public bool Worktree { get; init; }
}

/// <summary>One entry of <see cref="FilesListMessage"/>.</summary>
public class FilesEntry
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>file, folder or link (listed, never followed).</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    /// <summary>modified, added, deleted, renamed, untracked, conflict; for a folder, modified when it holds a change.</summary>
    [JsonPropertyName("git")]
    public string? Git { get; init; }

    [JsonPropertyName("ignored")]
    public bool Ignored { get; init; }
}

/// <summary>
/// Answer to <c>files.list.request</c>: the entries of one folder below the place (a terminal's repository, or the
/// agent's folder), for the code explorer of the Agents page; or why it could not be listed (<c>error</c>).
/// </summary>
public class FilesListMessage
{
    [JsonPropertyName("type")]
    public string Type => "files.list";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("place")]
    public FilesPlace? Place { get; init; }

    [JsonPropertyName("entries")]
    public IReadOnlyList<FilesEntry>? Entries { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Answer to <c>files.read.request</c>: a file below the place, as text (secrets of the workspace masked) or an image
/// as base64; or why its content is not sent (<c>error</c>: too-large, binary, sensitive...), with its size and time.
/// </summary>
public class FilesReadMessage
{
    [JsonPropertyName("type")]
    public string Type => "files.read";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("content")]
    public string? Content { get; init; }

    /// <summary>text, or base64 for an image (<see cref="MimeType"/>).</summary>
    [JsonPropertyName("encoding")]
    public string? Encoding { get; init; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("modifiedAt")]
    public DateTime? ModifiedAt { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>Asked with <c>original</c>: the file as the last commit holds it (secrets masked), for its diff.</summary>
    [JsonPropertyName("original")]
    public string? Original { get; init; }

    /// <summary>Why <see cref="Original"/> is not sent: not-in-head (a new file), no-repository, too-large, binary, sensitive, git-failed.</summary>
    [JsonPropertyName("originalError")]
    public string? OriginalError { get; init; }
}

/// <summary>One place found by <see cref="FilesSearchMessage"/>.</summary>
public class FilesSearchResult
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary>From 1; none for a file found by « Aller au fichier ».</summary>
    [JsonPropertyName("line")]
    public int? Line { get; init; }

    /// <summary>From 1, in characters, where the match starts.</summary>
    [JsonPropertyName("column")]
    public int? Column { get; init; }

    /// <summary>The line, trimmed, cut around the match, secrets masked.</summary>
    [JsonPropertyName("preview")]
    public string? Preview { get; init; }
}

/// <summary>
/// Answer to <c>files.search.request</c>: the files, lines, definitions or references found in the place's repository
/// (code explorer, lot 3), 200 at most; or why the search could not run (<c>error</c>: no-place, no-repository,
/// invalid-query, git-failed).
/// </summary>
public class FilesSearchMessage
{
    [JsonPropertyName("type")]
    public string Type => "files.search";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("place")]
    public FilesPlace? Place { get; init; }

    [JsonPropertyName("results")]
    public IReadOnlyList<FilesSearchResult>? Results { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>A message of a language server for a page of SideHub (explorer, lot 4): JSON-RPC text, relayed as it is.</summary>
public class LspMessage
{
    [JsonPropertyName("type")]
    public string Type => "lsp.message";

    [JsonPropertyName("lspSessionId")]
    public required string LspSessionId { get; init; }

    [JsonPropertyName("data")]
    public required string Data { get; init; }
}

/// <summary>A session with a language server is over on the agent's side, and why (<c>LspCloseReasons</c>).</summary>
public class LspClosedMessage
{
    [JsonPropertyName("type")]
    public string Type => "lsp.closed";

    [JsonPropertyName("lspSessionId")]
    public required string LspSessionId { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }
}

/// <summary>One changed file of <see cref="FilesChangesMessage"/>.</summary>
public class FilesChange
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary>modified, added, deleted, renamed, untracked, conflict.</summary>
    [JsonPropertyName("git")]
    public required string Git { get; init; }

    /// <summary>For a rename or a copy, where it came from.</summary>
    [JsonPropertyName("originalPath")]
    public string? OriginalPath { get; init; }

    /// <summary>The index differs from the last commit.</summary>
    [JsonPropertyName("staged")]
    public bool Staged { get; init; }

    /// <summary>The disk differs from the index, or the file is not tracked.</summary>
    [JsonPropertyName("unstaged")]
    public bool Unstaged { get; init; }

    /// <summary>Lines added since the last commit; null for a binary file or when unknown.</summary>
    [JsonPropertyName("added")]
    public int? Added { get; init; }

    [JsonPropertyName("removed")]
    public int? Removed { get; init; }

    /// <summary>When the file last changed on the disk; null for a deleted file.</summary>
    [JsonPropertyName("modifiedAt")]
    public DateTime? ModifiedAt { get; init; }
}

/// <summary>
/// Answer to <c>files.changes.request</c>: the files of the place's repository that differ from its last commit, for
/// the « Changements » view of the code explorer (lot 2); or why they could not be listed (<c>error</c>:
/// no-place, no-repository, git-failed).
/// </summary>
public class FilesChangesMessage
{
    [JsonPropertyName("type")]
    public string Type => "files.changes";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("place")]
    public FilesPlace? Place { get; init; }

    [JsonPropertyName("changes")]
    public IReadOnlyList<FilesChange>? Changes { get; init; }

    /// <summary>Changes whenever the list would; sent back as <c>since</c> by the next request.</summary>
    [JsonPropertyName("fingerprint")]
    public string? Fingerprint { get; init; }

    /// <summary>The fingerprint is the request's <c>since</c>: no list is sent, the page keeps its own.</summary>
    [JsonPropertyName("unchanged")]
    public bool Unchanged { get; init; }

    /// <summary>The agent's folder is not a repository: the repositories one level below it, listed together.</summary>
    [JsonPropertyName("repositories")]
    public IReadOnlyList<string>? Repositories { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// The application a run of a local test execution plays answers (doc 73), started by the agent on its machine or
/// found running for the execution: sent for each of its runs, before the run's <c>pty.started</c>.
/// </summary>
public class TestAppStartedMessage
{
    [JsonPropertyName("type")]
    public string Type => "test.app.started";

    [JsonPropertyName("executionId")]
    public required Guid ExecutionId { get; init; }

    [JsonPropertyName("runId")]
    public required Guid RunId { get; init; }

    /// <summary>The folder played, absolute: the queue's worktree (<see cref="Worktree"/>) or the agent's folder.</summary>
    [JsonPropertyName("directory")]
    public required string Directory { get; init; }

    [JsonPropertyName("worktree")]
    public bool Worktree { get; init; }

    /// <summary>Null when HEAD is detached, or outside a git repository.</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    /// <summary>The full sha of HEAD; null outside a git repository.</summary>
    [JsonPropertyName("head")]
    public string? Head { get; init; }

    /// <summary>From the start of its command to its first answer; 0 when <see cref="Reused"/>.</summary>
    [JsonPropertyName("readyAfterMs")]
    public long ReadyAfterMs { get; init; }

    /// <summary>It was already running for this execution: a previous run started it.</summary>
    [JsonPropertyName("reused")]
    public bool Reused { get; init; }
}

public class PtyExitedMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.exited";

    [JsonPropertyName("exitCode")]
    public required int ExitCode { get; init; }

    [JsonPropertyName("ptySessionId")]
    public string? PtySessionId { get; init; }

    /// <summary>
    /// For a run (<c>run-*</c>): the last lines the terminal showed, as plain text with secrets masked, so a failed
    /// run says why (CLI not logged in, missing command…). Null otherwise. Ignored by older backends.
    /// </summary>
    [JsonPropertyName("lastOutput")]
    public string? LastOutput { get; init; }

    /// <summary>
    /// For a run that failed because its CLI could not authenticate with its login (<see cref="CliLoginFailures"/>):
    /// that CLI ("claude", "codex"), so SideHub says what to do and tries elsewhere. Null otherwise. Ignored by older
    /// backends.
    /// </summary>
    [JsonPropertyName("loggedOutCli")]
    public string? LoggedOutCli { get; init; }
}

public class PtyHistoryMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.history";

    [JsonPropertyName("data")]
    public required string Data { get; init; }

    [JsonPropertyName("bufferSize")]
    public required int BufferSize { get; init; }

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("ptySessionId")]
    public string? PtySessionId { get; init; }
}

/// <summary>
/// Emitted when a CLI session is started inside a PTY (e.g. the user typed
/// <c>claude</c> and our wrapper minted a UUID via <c>--session-id</c>). The
/// agent's FIFO reader posts this back to the backend so SideHub can link the
/// session to a task or display it in the UI.
/// </summary>
public class PtyCliSessionStartedMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.cli-session-started";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    [JsonPropertyName("cliSessionId")]
    public required string CliSessionId { get; init; }

    /// <summary>Re-sent after a backend reconnect for a CLI session already reported: the backend
    /// restores its state without treating it as a new conversation.</summary>
    [JsonPropertyName("replayed")]
    public bool Replayed { get; init; }
}

/// <summary>
/// What the CLI in a PTY is doing (<c>working</c>, <c>waiting-input</c> or <c>idle</c>, see <see cref="CliStates"/>),
/// reported by its hooks through <c>sidehub-cli cli-state</c>. Sent on each change and replayed after a backend
/// reconnect; nothing is sent when the CLI ends (the backend clears the state itself).
/// </summary>
public class PtyCliStateMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.cli-state";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    /// <summary>The session the hook reported; null when it gave none.</summary>
    [JsonPropertyName("cliSessionId")]
    public string? CliSessionId { get; init; }

    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    /// <summary>When the agent received the report (UTC).</summary>
    [JsonPropertyName("at")]
    public required DateTime At { get; init; }

    /// <summary>What the CLI asks while <c>waiting-input</c>, when its hook said (<see cref="PtyCliPrompt"/>).</summary>
    [JsonPropertyName("prompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PtyCliPrompt? Prompt { get; init; }
}

/// <summary>
/// What a waiting CLI asks, from its hook (<c>sidehub-cli cli-state</c>, see <c>CliPrompt</c> in SideHub.Cli), so the
/// phone can offer taps instead of arrow keys: a <c>question</c> (one single-choice question and its options) or a
/// <c>permission</c> (the tool and what it would act on). Untrusted like any FIFO line: bounded by
/// <see cref="FifoNotification"/>, shown as plain text.
/// </summary>
public sealed record PtyCliPrompt(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("question"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Question = null,
    [property: JsonPropertyName("header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Header = null,
    [property: JsonPropertyName("options"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PtyCliPromptOption>? Options = null,
    [property: JsonPropertyName("tool"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Tool = null,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null,
    [property: JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null)
{
    public const string QuestionKind = "question";
    public const string PermissionKind = "permission";

    // Same limits as sidehub-cli's CliPrompt, plus the ellipsis it adds when it cuts a text.
    public const int MaxQuestion = 301;
    public const int MaxDescription = 201;
    public const int MaxLabel = 121;
    public const int MaxHeader = 61;
    public const int MaxTool = 100;
    public const int MaxDetail = 501;
    public const int MaxOptions = 4;

    /// <summary>Same content (records compare their option lists by reference).</summary>
    public bool SameAs(PtyCliPrompt? other) =>
        other is not null && JsonSerializer.Serialize(this) == JsonSerializer.Serialize(other);
}

public sealed record PtyCliPromptOption(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);

/// <summary>
/// The conversation of the CLI in a PTY, read from its transcript while someone looks at the PTY in Conversation mode
/// (doc 69): a snapshot (<see cref="Reset"/>) when watching starts or the CLI session changes, then the events added or
/// changed. Secrets of the PTY masked. Never stored by the backend: relayed to the PTY's viewers only.
/// </summary>
public class PtyConversationMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.conversation";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    /// <summary>The CLI whose conversation it is; null when no CLI runs in the PTY.</summary>
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    [JsonPropertyName("cliSessionId")]
    public string? CliSessionId { get; init; }

    /// <summary>The events replace the thread shown (a snapshot), instead of being added to it.</summary>
    [JsonPropertyName("reset")]
    public bool Reset { get; init; }

    /// <summary>The conversation cannot be read (no CLI with Conversation mode, transcript not found): the terminal stays.</summary>
    [JsonPropertyName("unavailable"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unavailable { get; init; }

    [JsonPropertyName("events")]
    public required IReadOnlyList<SideHub.Agent.Conversation.ConversationEvent> Events { get; init; }
}

/// <summary>
/// The browser of a PTY (live view of the agent's browser): <c>opened</c> when Playwright started it and each time the
/// address of its active page changes, <c>closed</c> when it stops; replayed at the backend's reconnection for the
/// browsers still open. No image here: frames come while someone watches (<see cref="PtyBrowserFrameMessage"/>).
/// </summary>
public class PtyBrowserMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.browser";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    /// <summary><c>opened</c> or <c>closed</c>.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("viewport")]
    public PtyBrowserViewport? Viewport { get; init; }

    [JsonPropertyName("at")]
    public DateTime At { get; init; }
}

public class PtyBrowserViewport
{
    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }
}

/// <summary>An image of the PTY's browser while someone watches it (<c>pty.browser.watch</c>): JPEG as base64, at most 5 a second.</summary>
public class PtyBrowserFrameMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.browser.frame";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("data")]
    public required string Data { get; init; }

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("at")]
    public DateTime At { get; init; }
}

/// <summary>What the PTY's CLI did in its browser (a Playwright tool call read from its transcript), while it is watched.</summary>
public class PtyBrowserActionMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.browser.action";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    /// <summary>The Playwright tool: <c>browser_click</c>, <c>browser_navigate</c>…</summary>
    [JsonPropertyName("tool")]
    public required string Tool { get; init; }

    /// <summary>A short label: « Clique « Appliquer » ».</summary>
    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("at")]
    public DateTime At { get; init; }
}

/// <summary>The answer to <c>pty.browser.still.request</c>: one image of the active page, or <see cref="Error"/>.</summary>
public class PtyBrowserStillMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.browser.still";

    [JsonPropertyName("requestId")]
    public required string RequestId { get; init; }

    [JsonPropertyName("ptySessionId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PtySessionId { get; init; }

    [JsonPropertyName("data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; init; }

    [JsonPropertyName("width"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Width { get; init; }

    [JsonPropertyName("height"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Height { get; init; }

    [JsonPropertyName("at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? At { get; init; }

    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>
/// An image of a message of the conversation, asked by a viewer of the PTY (<c>pty.conversation.image</c>, doc 69): the
/// file of the attachments folder as base64, or <see cref="Error"/>. Relayed to the PTY's viewers, never stored.
/// </summary>
public class PtyConversationImageMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.conversation.image";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    /// <summary>File name in the attachments folder, as in the event's <c>images</c>.</summary>
    [JsonPropertyName("image")]
    public required string Image { get; init; }

    [JsonPropertyName("mimeType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; init; }

    [JsonPropertyName("data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; init; }

    /// <summary><c>not-found</c>, <c>too-large</c>, <c>invalid</c>, <c>no-pty</c>.</summary>
    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>
/// The last answer of the CLI in a PTY (its last message with text, read from its transcript at the end of a turn), for
/// the phone's Reading mode. Secrets of the PTY masked, cut to <see cref="CliMessageTracker.MaxLength"/>. Replayed
/// after a backend reconnect.
/// </summary>
public class PtyCliMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.cli-message";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    [JsonPropertyName("cliSessionId")]
    public string? CliSessionId { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }

    /// <summary>When the agent read it (UTC).</summary>
    [JsonPropertyName("at")]
    public required DateTime At { get; init; }
}

/// <summary>
/// A coding CLI started in a PTY without a session id yet (<c>sidehub-cli launch</c> wrote <c>cli-launched</c>: codex,
/// which writes its session only once the conversation starts). The backend knows the tab runs that CLI from its
/// launch, so its Conversation mode is offered before the first message; <c>pty.cli-session-started</c> follows.
/// </summary>
public class PtyCliLaunchedMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.cli-launched";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("provider")]
    public required string Provider { get; init; }
}

/// <summary>
/// What runs in the foreground of a terminal (pty-helper reads the terminal's foreground process group): null while its
/// shell waits at the prompt, else the program's name (<c>sleep</c>, <c>npm</c>), never its arguments. Sent when it
/// changes and again at each connection, so closing a tab asks first while a command still runs. Never sent on Windows
/// (unknown there). Ignored by older backends.
/// </summary>
public class PtyForegroundMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.foreground";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("process")]
    public string? Process { get; init; }
}

/// <summary>
/// The coding CLI of a PTY has exited (<c>sidehub-cli launch</c> wrote <c>cli-exited</c>): the terminal is a plain
/// shell again. The backend forgets the PTY's CLI (provider, state) so the UI stops treating it as a CLI.
/// </summary>
public class PtyCliExitedMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.cli-exited";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    /// <summary>The session that ended; null when the launcher knew none (a new codex session).</summary>
    [JsonPropertyName("cliSessionId")]
    public string? CliSessionId { get; init; }
}

/// <summary>
/// The CLI of a PTY stopped because its plan's usage window ran out (doc 60), see <see cref="CliLimitReport"/>. For a
/// run, sent before its <c>pty.exited</c>: the backend knows why the run stopped when the exit arrives.
/// </summary>
public class CliLimitMessage
{
    [JsonPropertyName("type")]
    public string Type => "cli.limit";

    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    /// <summary>The run of a <c>run-*</c> PTY; null for a terminal.</summary>
    [JsonPropertyName("runId")]
    public Guid? RunId { get; init; }

    [JsonPropertyName("cliSessionId")]
    public string? CliSessionId { get; init; }

    /// <summary>One of <see cref="CliLimitWindows"/>.</summary>
    [JsonPropertyName("window")]
    public required string Window { get; init; }

    /// <summary>When the window resets (UTC); null when the CLI did not say.</summary>
    [JsonPropertyName("resetsAt")]
    public DateTime? ResetsAt { get; init; }

    /// <summary>One of <see cref="CliLimitSources"/>.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    /// <summary>What the CLI said, secrets masked, at most <see cref="CliLimitReport.MaxMessageLength"/> characters.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("at")]
    public required DateTime At { get; init; }
}

/// <summary>
/// Emitted when the agent observes that Claude has generated a conversation
/// title for a running CLI session (the "ai-title" line Claude writes to its
/// project JSONL). The backend forwards this over SSE so the UI can suggest it
/// as a tab label.
/// </summary>
public class PtyCliSessionTitledMessage
{
    [JsonPropertyName("type")]
    public string Type => "pty.cli-session-titled";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("cliSessionId")]
    public required string CliSessionId { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }
}


/// <summary>
/// Raw token usage harvested for a SideHub-launched run (<c>run-*</c> PTY), per model.
/// No pricing: the backend stores it as-is. Re-sending for the same run and source replaces
/// the previous report, so the agent can report early (step end) and again at exit.
/// </summary>
public class RunUsageMessage
{
    [JsonPropertyName("type")]
    public string Type => "run.usage";

    [JsonPropertyName("runId")]
    public required Guid RunId { get; init; }

    /// <summary>Harvesting source (e.g. "claude-transcript"), or "unavailable" when usage cannot be measured.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("collectedAt")]
    public required DateTimeOffset CollectedAt { get; init; }

    [JsonPropertyName("models")]
    public required IReadOnlyList<ModelUsageReport> Models { get; init; }
}

/// <summary>
/// The final message of a question run (a read-only CLI answering a question about the repository from a
/// dedicated checkout), sent once when the run ends.
/// </summary>
public class RunAnswerMessage
{
    [JsonPropertyName("type")]
    public string Type => "run.answer";

    [JsonPropertyName("runId")]
    public required Guid RunId { get; init; }

    /// <summary>The CLI's last message (markdown), capped; null when none was found (see <see cref="Error"/>).</summary>
    [JsonPropertyName("text")]
    public string? Text { get; init; }

    /// <summary>The commit the checkout was at: what the answer describes.</summary>
    [JsonPropertyName("commitSha")]
    public string? CommitSha { get; init; }

    [JsonPropertyName("commitDate")]
    public DateTimeOffset? CommitDate { get; init; }

    /// <summary>Commits reachable from <see cref="CommitSha"/>: the backend compares it with the default branch's tip
    /// to refresh the repository card every N commits (side_hub doc 51). Null when not read.</summary>
    [JsonPropertyName("commitCount")]
    public long? CommitCount { get; init; }

    /// <summary>Why there is no text (e.g. "no-final-message"); null when there is.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

public class ModelUsageReport
{
    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("inputTokens")]
    public long InputTokens { get; init; }

    [JsonPropertyName("outputTokens")]
    public long OutputTokens { get; init; }

    [JsonPropertyName("cacheReadTokens")]
    public long CacheReadTokens { get; init; }

    [JsonPropertyName("cacheWriteTokens")]
    public long CacheWriteTokens { get; init; }

    [JsonPropertyName("reasoningTokens")]
    public long? ReasoningTokens { get; init; }

    [JsonPropertyName("requests")]
    public int Requests { get; init; }
}

/// <summary>
/// Raw token usage of a CLI session started in a terminal (not a <c>run-*</c> PTY: those report
/// <c>run.usage</c>), per model. A cumulative snapshot of the whole session: the backend replaces the
/// previous one for the same <c>cliSessionId</c>, never adds. <c>final</c> once the CLI has exited.
/// </summary>
public class CliSessionUsageMessage
{
    [JsonPropertyName("type")]
    public string Type => "cli-session.usage";

    [JsonPropertyName("ptySessionId")]
    public required string PtySessionId { get; init; }

    [JsonPropertyName("cliSessionId")]
    public required string CliSessionId { get; init; }

    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    /// <summary>Harvesting source, as in <c>run.usage</c> (e.g. "claude-transcript").</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("collectedAt")]
    public required DateTimeOffset CollectedAt { get; init; }

    [JsonPropertyName("final")]
    public required bool Final { get; init; }

    [JsonPropertyName("models")]
    public required IReadOnlyList<ModelUsageReport> Models { get; init; }
}

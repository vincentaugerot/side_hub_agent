using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using SideHub.Agent.Models;

namespace SideHub.Agent.Usage;

/// <summary>
/// Reads a run's usage from its Codex rollouts (<c>&lt;sessions&gt;/YYYY/MM/DD/rollout-*.jsonl</c>).
/// Codex has no pre-set session id, so each launch announced by the <c>codex</c> wrapper is tied to its
/// rollouts in one of two ways:
/// <list type="bullet">
/// <item>Observed: the rollouts its process was seen holding open for writing (<see cref="LaunchObservation"/>). Certain,
/// including a resumed session (written since the launch, counted from it on) or a new one opened later (<c>/new</c>).</item>
/// <item>Otherwise guessed: the rollout whose <c>session_meta</c> has the same cwd and starts within
/// <see cref="StartupWindow"/> of the launch, among the rollouts no launch was seen holding. The guess must
/// be one-to-one: a launch near two rollouts, or a rollout near another launch that could not be observed
/// either, makes the whole run unavailable rather than wrongly attributed.</item>
/// </list>
/// Only top-level sessions are read (<c>session_meta.source</c> cli/exec), not sub-agent rollouts.
/// <para>
/// <para>
/// A rollout's <c>token_count</c> events carry cumulative totals; the last one is the session's usage. It is
/// split per model at each <c>turn_context</c> (the model can change mid-session). OpenAI counts cached
/// input inside <c>input_tokens</c> and reasoning inside <c>output_tokens</c>: input is reported without
/// the cached part (as Claude does), reasoning as a subset of output.
/// </para>
/// </summary>
public sealed class CodexRolloutHarvester(string sessionsRoot)
    : IUsageHarvester, ICliSessionUsageHarvester, IFinalMessageReader, ICliLimitReader
{
    public const string SourceName = "codex-rollout";

    /// <summary>How long after its launch codex may start its session.</summary>
    public static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(60);

    // The launch is timed when the agent reads the wrapper's notification, which can trail codex's own clock.
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(5);

    // session_meta.source of top-level sessions (not the app-server's "vscode", not sub-agents).
    private static readonly HashSet<string> CliSources = ["cli", "exec"];

    private const string UnknownModel = "unknown";

    public string Source => SourceName;

    /// <summary><c>$CODEX_HOME/sessions</c>, else <c>~/.codex/sessions</c>; null when no HOME is known.</summary>
    public static string? SessionsRoot()
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrEmpty(codexHome))
            return Path.Combine(codexHome, "sessions");

        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".codex", "sessions");
    }

    /// <summary>
    /// Usage of the rollouts started by the run's launches; null when the run launched no codex, no
    /// rollout was found, or a rollout cannot be attributed with certainty.
    /// </summary>
    public IReadOnlyList<ModelUsageReport>? Harvest(RunUsageContext run)
    {
        if (OwnedRollouts(run) is not { Count: > 0 } owned)
            return null;

        var perModel = new Dictionary<string, TokenTotals>(StringComparer.Ordinal);
        foreach (var (path, since) in owned)
            ReadRollout(path, since, perModel);

        return Reports(perModel);
    }

    /// <summary>
    /// The last agent message of the run's most recently written rollout: the <c>last_agent_message</c> of its
    /// <c>task_complete</c>, or the last <c>agent_message</c> when the turn did not complete.
    /// </summary>
    public string? ReadFinalMessage(RunUsageContext run) =>
        OwnedRollouts(run)?
            .Select(o => o.Path)
            .OrderBy(File.GetLastWriteTimeUtc)
            .Select(LastAgentMessage)
            .LastOrDefault(message => message is not null);

    /// <summary>
    /// The rollouts started by the run's launches, each with when to count from (a resumed session's launch);
    /// null when the run launched no codex or a rollout cannot be attributed with certainty.
    /// </summary>
    private List<(string Path, DateTimeOffset Since)>? OwnedRollouts(RunUsageContext run)
    {
        if (run.Launches.Count == 0)
            return null;

        // Rollout file name (unique: it holds the session id) → when to count from (a resumed session's launch).
        var owned = new Dictionary<string, (string Path, DateTimeOffset Since)>(StringComparer.Ordinal);
        void Own(string path, DateTimeOffset since)
        {
            var name = Path.GetFileName(path);
            if (!owned.TryGetValue(name, out var seen) || since < seen.Since)
                owned[name] = (path, since);
        }

        // Observations are still being updated: look at each launch once.
        var guessed = new List<CliLaunch>();
        foreach (var launch in run.Launches)
        {
            var files = launch.Observation?.Files ?? [];
            if (files.Count == 0 && launch.Observation?.IsComplete != true)
            {
                guessed.Add(launch);
                continue;
            }
            foreach (var file in files)
            {
                if (ReadSessionMeta(file) is not { } meta)
                    continue;
                if (StartedBy(meta, launch.At))
                    Own(file, DateTimeOffset.MinValue);
                else if (WrittenSince(file, launch.At))
                    Own(file, launch.At - ClockSkew); // resumed: counted from the launch on
            }
        }

        if (guessed.Count > 0)
        {
            var allLaunches = run.Launches.Concat(run.OtherLaunches).ToList();
            var held = allLaunches
                .SelectMany(l => l.Observation?.Files ?? [])
                .Select(Path.GetFileName)
                .ToHashSet(StringComparer.Ordinal);
            var unobserved = guessed.Concat(run.OtherLaunches.Where(l => !IsObserved(l))).ToList();
            var candidates = FindSessions(
                    guessed.Min(l => l.At) - ClockSkew,
                    guessed.Max(l => l.At) + StartupWindow)
                .Where(s => !held.Contains(Path.GetFileName(s.Path)))
                .ToList();

            foreach (var launch in guessed)
            {
                var near = candidates.Where(s => IsNear(launch, s)).ToList();
                if (near.Count == 0)
                    continue; // codex failed before starting a session
                if (near.Count > 1 || unobserved.Count(l => IsNear(l, near[0])) > 1)
                    return null;
                Own(near[0].Path, DateTimeOffset.MinValue);
            }
        }

        return owned.Values.ToList();
    }

    /// <summary>
    /// The session of a codex launch, among the rollouts its process was seen holding (<see cref="LaunchObservation"/>):
    /// the first one it started, else the first older one written since the launch (a resumed session). Null while
    /// there is none: a resumed rollout is only written once the conversation goes on.
    /// </summary>
    public static string? SessionOfLaunch(IEnumerable<string> observed, DateTimeOffset launchedAt)
    {
        var sessions = observed
            .Where(f => SessionIdOf(f) is not null)
            .Select(ReadSessionMeta)
            .OfType<SessionMeta>()
            .ToList();
        return (sessions.FirstOrDefault(s => StartedBy(s, launchedAt))
                ?? sessions.FirstOrDefault(s => WrittenSince(s.Path, launchedAt)))?.Path;
    }

    /// <summary>Started by a launch at <paramref name="launchedAt"/>, rather than an earlier session it resumed.</summary>
    private static bool StartedBy(SessionMeta session, DateTimeOffset launchedAt) =>
        session.StartedAt >= launchedAt - ClockSkew;

    /// <summary>
    /// An older rollout the launch's process held is its own (resumed) only if written since: codex also reads the
    /// rollouts of other sessions of the machine, those of other directories and agents included.
    /// </summary>
    private static bool WrittenSince(string rollout, DateTimeOffset launchedAt)
    {
        try
        {
            return File.GetLastWriteTimeUtc(rollout) >= (launchedAt - ClockSkew).UtcDateTime;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The limit reached by the run's most recently written rollout (see <see cref="RateLimitOf"/>).</summary>
    public CliLimitReport? ReadLimit(RunUsageContext run) =>
        OwnedRollouts(run)?
            .Select(o => o.Path)
            .OrderBy(File.GetLastWriteTimeUtc)
            .LastOrDefault() is { } path
            ? RateLimitOf(path)
            : null;

    /// <summary>The limit an interactive session reached, as of its rollout's last snapshot (see <see cref="RateLimitOf"/>).</summary>
    public CliLimitReport? ReadSessionLimit(string cliSessionId) =>
        FindRollout(cliSessionId) is { } path ? RateLimitOf(path) : null;

    /// <summary>
    /// Whether a rollout's last <c>rate_limits</c> snapshot says a limit is reached. Codex writes one with each
    /// <c>token_count</c>: <c>{"limit_id","primary":{"used_percent","window_minutes","resets_at"},"secondary",…,
    /// "rate_limit_reached_type"}</c> (codex-cli 0.162; not documented by OpenAI). <c>rate_limit_reached_type</c> is null
    /// until a limit is reached. The format is codex's own: a missing field gives an unknown window or reset, an
    /// unknown shape concludes nothing.
    /// </summary>
    public static CliLimitReport? RateLimitOf(string path)
    {
        string? last = null;
        try
        {
            using var reader = TranscriptLines.Open(path);
            foreach (var line in TranscriptLines.Read(reader))
            {
                if (line.Contains("\"rate_limits\"", StringComparison.Ordinal) && line.Contains("\"token_count\"", StringComparison.Ordinal))
                    last = line;
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        if (last is null)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(last);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("rate_limits", out var limits))
                return null;
            return FromRateLimits(limits, SessionIdOf(path));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A <c>rate_limits</c> snapshot (see <see cref="RateLimitOf"/>) as a limit; null when none is reached.</summary>
    public static CliLimitReport? FromRateLimits(JsonElement limits, string? cliSessionId)
    {
        if (limits.ValueKind != JsonValueKind.Object
            || !limits.TryGetProperty("rate_limit_reached_type", out var reached)
            || reached.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False)
            return null;

        // The window that ran out: the one the reached type names, else the fullest
        var reachedText = reached.ValueKind == JsonValueKind.String ? reached.GetString() ?? "" : reached.GetRawText();
        var windows = new[] { "primary", "secondary" }
            .Where(name => limits.TryGetProperty(name, out var w) && w.ValueKind == JsonValueKind.Object)
            .Select(name => (Name: name, Window: limits.GetProperty(name)))
            .ToList();
        var named = windows.Where(w => reachedText.Contains(w.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var window = (named.Count == 1 ? named : windows)
            .OrderByDescending(w => Double(w.Window, "used_percent") ?? -1)
            .Select(w => (JsonElement?)w.Window)
            .FirstOrDefault();

        string kind = CliLimitWindows.Unknown;
        DateTimeOffset? resetsAt = null;
        if (window is { } full)
        {
            kind = Double(full, "window_minutes") switch
            {
                300 => CliLimitWindows.FiveHour,
                10080 => CliLimitWindows.Weekly,
                >= 40320 and <= 44640 => CliLimitWindows.Monthly,
                _ => CliLimitWindows.Unknown,
            };
            if (Double(full, "resets_at") is { } epoch && epoch > 0 && epoch < 253402300799)
                resetsAt = DateTimeOffset.FromUnixTimeSeconds((long)epoch);
        }
        return new CliLimitReport("codex", kind, resetsAt, CliLimitSources.Rollout, null, cliSessionId);
    }

    private static double? Double(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    // Session id → its rollout: found by walking the day directories, which a periodic report must not redo.
    private readonly ConcurrentDictionary<string, string> _rolloutsById = new();

    /// <summary>
    /// An interactive session, resumed ones included: all of it (every launch that resumed it). The rollout is the
    /// top-level one named after the session id.
    /// </summary>
    public IReadOnlyList<ModelUsageReport>? HarvestSession(string cwd, string cliSessionId)
    {
        if (FindRollout(cliSessionId) is not { } path)
            return null;
        var perModel = new Dictionary<string, TokenTotals>(StringComparer.Ordinal);
        ReadRollout(path, DateTimeOffset.MinValue, perModel);
        return Reports(perModel);
    }

    public IReadOnlyList<string> SessionFiles(string cwd, string cliSessionId) =>
        FindRollout(cliSessionId) is { } path ? [path] : [];

    public string? LastMessage(string cwd, string cliSessionId) =>
        FindRollout(cliSessionId) is { } path ? LastAgentMessage(path) : null;

    /// <summary>The top-level rollout of a session (<c>rollout-&lt;time&gt;-&lt;id&gt;.jsonl</c>), or null.</summary>
    private string? FindRollout(string cliSessionId)
    {
        // The id comes from the notification FIFO and ends up in a file pattern: only UUIDs.
        if (!FifoNotification.IsValidCliSessionId(cliSessionId))
            return null;
        if (_rolloutsById.TryGetValue(cliSessionId, out var known) && File.Exists(known))
            return known;
        if (!Directory.Exists(sessionsRoot))
            return null;

        try
        {
            var found = Directory.EnumerateFiles(sessionsRoot, $"rollout-*-{cliSessionId}.jsonl", SearchOption.AllDirectories)
                .FirstOrDefault(f => ReadSessionMeta(f) is not null);
            if (found is not null)
                _rolloutsById[cliSessionId] = found;
            return found;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static List<ModelUsageReport> Reports(Dictionary<string, TokenTotals> perModel) =>
        perModel
            .Select(kv => new ModelUsageReport
            {
                Model = kv.Key,
                InputTokens = Math.Max(0, kv.Value.Input - kv.Value.Cached),
                OutputTokens = kv.Value.Output,
                CacheReadTokens = kv.Value.Cached,
                CacheWriteTokens = 0,
                ReasoningTokens = kv.Value.Reasoning,
                Requests = kv.Value.Requests,
            })
            .OrderBy(r => r.Model, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Its rollouts are known: its process was seen holding one, or was watched from start to exit
    /// without opening any (codex failed before starting a session).
    /// </summary>
    private static bool IsObserved(CliLaunch launch) =>
        launch.Observation is { } o && (o.Files.Count > 0 || o.IsComplete);

    /// <summary>A rollout path as <c>/proc/&lt;pid&gt;/fd</c> shows it.</summary>
    public static bool IsRolloutPath(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("rollout-", StringComparison.Ordinal) && name.EndsWith(".jsonl", StringComparison.Ordinal);
    }

    private static bool IsNear(CliLaunch launch, SessionMeta session) =>
        SameDirectory(launch.Cwd, session.Cwd)
        && session.StartedAt >= launch.At - ClockSkew
        && session.StartedAt <= launch.At + StartupWindow;

    // Windows paths are case-insensitive and may end with a backslash.
    private static bool SameDirectory(string a, string b) =>
        string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The session id at the end of a rollout's file name (<c>rollout-&lt;time&gt;-&lt;uuid&gt;.jsonl</c>), or null.</summary>
    public static string? SessionIdOf(string rolloutPath)
    {
        var name = Path.GetFileNameWithoutExtension(rolloutPath);
        return IsRolloutPath(rolloutPath) && name.Length > 36 && Guid.TryParseExact(name[^36..], "D", out _)
            ? name[^36..]
            : null;
    }

    /// <summary>Rollouts of the top-level sessions started in <paramref name="cwd"/> since <paramref name="since"/>.</summary>
    public IReadOnlyList<string> SessionsStartedIn(string cwd, DateTimeOffset since) =>
        FindSessions(since - ClockSkew, DateTimeOffset.UtcNow + ClockSkew)
            .Where(s => SameDirectory(s.Cwd, cwd))
            .Select(s => s.Path)
            .ToList();

    /// <summary>Top-level sessions that started between <paramref name="from"/> and <paramref name="to"/>.</summary>
    private List<SessionMeta> FindSessions(DateTimeOffset from, DateTimeOffset to)
    {
        var sessions = new List<SessionMeta>();
        // Day directories follow codex's local time: look one day around the UTC range.
        for (var day = from.UtcDateTime.Date.AddDays(-1); day <= to.UtcDateTime.Date.AddDays(1); day = day.AddDays(1))
        {
            var dir = Path.Combine(sessionsRoot, day.ToString("yyyy", CultureInfo.InvariantCulture),
                day.ToString("MM", CultureInfo.InvariantCulture), day.ToString("dd", CultureInfo.InvariantCulture));
            if (!Directory.Exists(dir))
                continue;

            foreach (var file in Directory.EnumerateFiles(dir, "rollout-*.jsonl"))
            {
                // Written after the session started: an older file cannot be a candidate.
                if (File.GetLastWriteTimeUtc(file) < from.UtcDateTime)
                    continue;
                if (ReadSessionMeta(file) is { } meta && meta.StartedAt >= from && meta.StartedAt <= to)
                    sessions.Add(meta);
            }
        }
        return sessions;
    }

    /// <summary>The rollout's first line: <c>{"type":"session_meta","payload":{"id","timestamp","cwd","source",…}}</c>.</summary>
    private static SessionMeta? ReadSessionMeta(string path)
    {
        try
        {
            string? line;
            using (var reader = TranscriptLines.Open(path))
                line = new BoundedLineReader(reader, TranscriptLines.MaxLineLength).ReadLine() is { TooLong: false } first
                    ? first.Text
                    : null;
            if (string.IsNullOrEmpty(line))
                return null;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Str(root, "type") != "session_meta"
                || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                return null;

            var cwd = Str(payload, "cwd");
            var source = Str(payload, "source");
            if (string.IsNullOrEmpty(cwd) || source is null || !CliSources.Contains(source)
                || !DateTimeOffset.TryParse(Str(payload, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var startedAt))
                return null;

            return new SessionMeta(path, cwd, startedAt);
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Adds each <c>token_count</c>'s increase of <c>info.total_token_usage</c> to the model of the latest
    /// <c>turn_context</c>. Each increase is one model response. Events before <paramref name="since"/>
    /// (a resumed session's earlier runs) only set the baseline.
    /// </summary>
    private static void ReadRollout(string path, DateTimeOffset since, Dictionary<string, TokenTotals> perModel)
    {
        var model = UnknownModel;
        var previous = default(TokenTotals);
        try
        {
            using var reader = TranscriptLines.Open(path);
            foreach (var line in TranscriptLines.Read(reader))
            {
                if (line.Contains("\"turn_context\"", StringComparison.Ordinal))
                {
                    if (TryParseTurnModel(line) is { } turnModel)
                        model = turnModel;
                }
                else if (line.Contains("\"token_count\"", StringComparison.Ordinal)
                    && TryParseTotal(line, out var at) is { } total
                    && total.Total > previous.Total)
                {
                    if (at >= since)
                    {
                        var delta = total.Minus(previous);
                        perModel[model] = perModel.TryGetValue(model, out var sum) ? sum.Plus(delta) : delta;
                    }
                    previous = total;
                }
            }
        }
        catch (IOException) { /* deleted or unreadable: count what we have */ }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary><c>{"type":"event_msg","payload":{"type":"task_complete","last_agent_message":…}}</c> or
    /// <c>{"type":"event_msg","payload":{"type":"agent_message","message":…}}</c>, whichever comes last.</summary>
    private static string? LastAgentMessage(string path)
    {
        string? last = null;
        try
        {
            using var reader = TranscriptLines.Open(path);
            foreach (var line in TranscriptLines.Read(reader))
            {
                if (!line.Contains("\"task_complete\"", StringComparison.Ordinal)
                    && !line.Contains("\"agent_message\"", StringComparison.Ordinal))
                    continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object
                        || Str(root, "type") != "event_msg"
                        || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                        continue;
                    var message = Str(payload, "type") switch
                    {
                        "task_complete" => Str(payload, "last_agent_message"),
                        "agent_message" => Str(payload, "message"),
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(message))
                        last = message;
                }
                catch (JsonException) { /* half-written line */ }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return last;
    }

    private static string? TryParseTurnModel(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && Str(root, "type") == "turn_context"
                && root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                && Str(payload, "model") is { Length: > 0 } model
                    ? model
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{…}}}}</c>; info is null before the first response.</summary>
    private static TokenTotals? TryParseTotal(string line, out DateTimeOffset at)
    {
        at = DateTimeOffset.MaxValue;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Str(root, "type") != "event_msg"
                || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object
                || Str(payload, "type") != "token_count"
                || !payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object
                || !info.TryGetProperty("total_token_usage", out var u) || u.ValueKind != JsonValueKind.Object)
                return null;

            // An event without a readable time is counted.
            if (DateTimeOffset.TryParse(Str(root, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
                at = parsed;

            return new TokenTotals(
                Long(u, "input_tokens"),
                Long(u, "cached_input_tokens"),
                Long(u, "output_tokens"),
                Long(u, "reasoning_output_tokens"),
                Requests: 1);
        }
        catch (JsonException)
        {
            return null; // corrupted or half-written line
        }
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Long(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0
            ? n : 0;

    private sealed record SessionMeta(string Path, string Cwd, DateTimeOffset StartedAt);

    private readonly record struct TokenTotals(long Input, long Cached, long Output, long Reasoning, int Requests)
    {
        public long Total => Input + Output;

        public TokenTotals Minus(TokenTotals other) => new(
            Math.Max(0, Input - other.Input),
            Math.Max(0, Cached - other.Cached),
            Math.Max(0, Output - other.Output),
            Math.Max(0, Reasoning - other.Reasoning),
            Requests);

        public TokenTotals Plus(TokenTotals other) => new(
            Input + other.Input,
            Cached + other.Cached,
            Output + other.Output,
            Reasoning + other.Reasoning,
            Requests + other.Requests);
    }
}

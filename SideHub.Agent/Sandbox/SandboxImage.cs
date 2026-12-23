using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SideHub.Agent.Sandbox;

/// <summary>
/// The image the sandboxes run, built on this machine the first time (about a minute): git, Node, Claude Code and the
/// agent's own <c>sidehub-cli</c>, for a user that is never root. Its tag names what it is made of, so an agent update
/// builds its own; Claude Code is installed again every week, since it cannot update itself there.
/// </summary>
public sealed class SandboxImage(DockerRunner docker, Action<string> log, uint userId, string? programs = null)
{
    public const string Repository = "sidehub-sandbox";
    public const string Label = "sidehub.sandbox";
    public const string Home = "/home/sidehub-sandbox";

    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan KeepOthers = TimeSpan.FromDays(30);

    private readonly string _programs = programs ?? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _tag;
    private Task? _refresh;

    /// <summary>/root is opened to the user because a clone is mounted where the queue's worktree is on the machine, which
    /// is below root's home when the agent runs as root; the image has nothing else there.</summary>
    internal const string Dockerfile = """
        FROM node:24-bookworm-slim
        ARG SANDBOX_UID
        RUN apt-get update \
         && apt-get install -y --no-install-recommends git ca-certificates curl less procps ripgrep jq python3 nftables openssh-client \
         && rm -rf /var/lib/apt/lists/*
        RUN (userdel -r node || true) \
         && useradd --non-unique --uid ${SANDBOX_UID} --create-home --home-dir /home/sidehub-sandbox --shell /bin/bash sandbox \
         && chmod 755 /root
        COPY --chmod=755 sidehub-cli /usr/local/lib/sidehub/sidehub-cli
        COPY --chmod=755 cli-wrappers /usr/local/lib/sidehub/cli-wrappers
        ENV PATH=/usr/local/lib/sidehub/cli-wrappers:/usr/local/lib/sidehub:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
            DISABLE_AUTOUPDATER=1 LANG=C.UTF-8
        ARG CLAUDE_INSTALLED
        RUN npm install -g @anthropic-ai/claude-code && npm cache clean --force
        USER sandbox
        # Both start here: without its environment, sidehub-cli only says what it misses
        RUN claude --version && (sidehub-cli whoami 2>&1 || true) | grep -q SIDEHUB_API_URL
        """;

    public string Tag => _tag ??= $"{Repository}:{Fingerprint(_programs, userId)}";

    internal static string Fingerprint(string programs, uint userId)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{Dockerfile}\n{userId}\n"));
        foreach (var file in ProgramFiles(programs))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file) + "\n"));
            using var stream = File.OpenRead(file);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    private static IEnumerable<string> ProgramFiles(string programs) =>
        [Path.Combine(programs, "sidehub-cli"),
         .. Directory.GetFiles(Path.Combine(programs, "cli-wrappers")).Order(StringComparer.Ordinal)];

    public async Task<bool> ExistsAsync(CancellationToken ct) => await CreatedAsync(ct) is not null;

    private async Task<DateTimeOffset?> CreatedAsync(CancellationToken ct) =>
        await docker(["image", "inspect", "--format", "{{.Created}}", Tag], TimeSpan.FromSeconds(10), null, ct) is { Succeeded: true } image
            ? ParseDate(image.Output)
            : null;

    /// <summary>The image, built first when this machine does not have it; an old one is used while it is built again.</summary>
    /// <returns>Why it could not be built; null when it is there.</returns>
    public async Task<string?> EnsureAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (await CreatedAsync(ct) is not { } created)
                return await BuildAsync(ct);
            if (DateTimeOffset.UtcNow - created > MaxAge && _refresh is not { IsCompleted: false })
                _refresh = Task.Run(async () =>
                {
                    if (await BuildAsync(CancellationToken.None) is { } problem)
                        log($"Sandbox image not refreshed, the one of {created:yyyy-MM-dd} is used: {problem}");
                }, CancellationToken.None);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<string?> BuildAsync(CancellationToken ct)
    {
        var context = Path.Combine(SandboxFiles.BaseDirectory, $"build-{Guid.NewGuid():N}");
        try
        {
            log($"Building the sandbox image {Tag}");
            PrivateFiles.CreateDirectory(context);
            Directory.CreateDirectory(Path.Combine(context, "cli-wrappers"));
            foreach (var file in ProgramFiles(_programs))
                File.Copy(file, Path.Combine(context, Path.GetRelativePath(_programs, file)));
            await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"), Dockerfile, ct);
            var built = await docker(
                ["build", "--pull", "--label", $"{Label}=image", "--build-arg", $"SANDBOX_UID={userId}",
                 "--build-arg", $"CLAUDE_INSTALLED={DateTime.UtcNow:yyyy-MM-dd}", "--tag", Tag, context],
                BuildTimeout, null, ct);
            if (!built.Succeeded)
                return built.Problem;
            log($"Sandbox image {Tag} built");
            await RemoveOldAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        finally
        {
            try { if (Directory.Exists(context)) Directory.Delete(context, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"{context} not deleted: {ex.Message}"); }
        }
    }

    /// <summary>The images SideHub built for sandboxes that are a month old, never another one: docker keeps those in use.</summary>
    private async Task RemoveOldAsync(CancellationToken ct)
    {
        var listed = await docker(["image", "ls", "--no-trunc", "--quiet", "--filter", $"label={Label}=image"], TimeSpan.FromSeconds(10), null, ct);
        foreach (var id in listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct())
        {
            var created = await docker(["image", "inspect", "--format", "{{.Created}}", id], TimeSpan.FromSeconds(10), null, ct);
            if (ParseDate(created.Output) is { } date && DateTimeOffset.UtcNow - date > KeepOthers)
                await docker(["image", "rm", id], TimeSpan.FromSeconds(30), null, ct);
        }
    }

    private static DateTimeOffset? ParseDate(string text) =>
        DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
}

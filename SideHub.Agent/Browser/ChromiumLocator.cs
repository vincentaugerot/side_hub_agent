using System.Text.RegularExpressions;

namespace SideHub.Agent.Browser;

/// <summary>
/// The Chromium a terminal's browser runs (live view of the agent's browser): the one Playwright installed
/// (<c>~/.cache/ms-playwright/chromium-*</c>, or <c>$PLAYWRIGHT_BROWSERS_PATH</c>), the newest first, else the machine's
/// Chrome or Chromium. None found: the terminal gets no endpoint and Playwright launches its own browser as before.
/// </summary>
public static partial class ChromiumLocator
{
    public const string BrowsersPathVariable = "PLAYWRIGHT_BROWSERS_PATH";

    [GeneratedRegex(@"^chromium-(\d+)$")]
    private static partial Regex RevisionFolder();

    /// <summary>Where a Playwright install keeps its Chromium, under one revision folder, per OS.</summary>
    private static readonly string[] PlaywrightExecutables =
    [
        "chrome-linux64/chrome",
        "chrome-linux/chrome",
        "chrome-mac-arm64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing",
        "chrome-mac-x64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing",
        "chrome-mac/Chromium.app/Contents/MacOS/Chromium",
        "chrome-win64/chrome.exe",
        "chrome-win/chrome.exe",
    ];

    /// <summary>The Chromium to run, or null. <paramref name="env"/> reads the terminal's environment (then the agent's).</summary>
    public static string? Find(Func<string, string?> env)
    {
        foreach (var cache in PlaywrightCaches(env, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            if (FromPlaywrightCache(cache, File.Exists) is { } found)
                return found;
        return SystemBrowser(env);
    }

    /// <summary>
    /// The folders Playwright installs its browsers in: <c>$PLAYWRIGHT_BROWSERS_PATH</c> when set (<c>0</c> means inside
    /// <c>node_modules</c>, not looked into), else its default cache for the OS.
    /// </summary>
    public static IReadOnlyList<string> PlaywrightCaches(Func<string, string?> env, string home)
    {
        if (env(BrowsersPathVariable) is { Length: > 0 } configured)
            return configured == "0" ? [] : [configured];
        if (OperatingSystem.IsWindows())
            return env("LOCALAPPDATA") is { Length: > 0 } local ? [Path.Combine(local, "ms-playwright")] : [];
        if (string.IsNullOrEmpty(home))
            return [];
        if (OperatingSystem.IsMacOS())
            return [Path.Combine(home, "Library", "Caches", "ms-playwright")];
        var cache = env("XDG_CACHE_HOME") is { Length: > 0 } xdg && Path.IsPathRooted(xdg) ? xdg : Path.Combine(home, ".cache");
        return [Path.Combine(cache, "ms-playwright")];
    }

    /// <summary>
    /// The Chromium of the newest complete revision in a Playwright cache (<c>chromium-&lt;n&gt;</c> with its
    /// <c>INSTALLATION_COMPLETE</c> mark); the headless shell and the MCP profiles (<c>mcp-chrome-*</c>) are not browsers to run.
    /// </summary>
    public static string? FromPlaywrightCache(string cache, Func<string, bool> exists)
    {
        IEnumerable<string> folders;
        try
        {
            if (!Directory.Exists(cache))
                return null;
            folders = Directory.EnumerateDirectories(cache).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var revisions = folders
            .Select(folder => (Folder: folder, Match: RevisionFolder().Match(Path.GetFileName(folder))))
            .Where(r => r.Match.Success && long.TryParse(r.Match.Groups[1].Value, out _))
            .OrderByDescending(r => long.Parse(r.Match.Groups[1].Value));
        foreach (var (folder, _) in revisions)
        {
            if (!exists(Path.Combine(folder, "INSTALLATION_COMPLETE")))
                continue;
            foreach (var relative in PlaywrightExecutables)
            {
                var candidate = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
                if (exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    /// <summary>Google Chrome or Chromium installed on the machine.</summary>
    private static string? SystemBrowser(Func<string, string?> env)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { env("ProgramFiles"), env("ProgramFiles(x86)"), env("LOCALAPPDATA") })
                if (root is { Length: > 0 } && Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe") is var chrome && File.Exists(chrome))
                    return chrome;
            return null;
        }
        if (OperatingSystem.IsMacOS())
            return new[]
            {
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                "/Applications/Chromium.app/Contents/MacOS/Chromium",
            }.FirstOrDefault(File.Exists);
        foreach (var name in new[] { "google-chrome", "google-chrome-stable", "chromium", "chromium-browser" })
            if (ExecutableResolver.ResolveUnix(name, env("PATH"), ["/usr/bin", "/usr/local/bin", "/opt/google/chrome"], File.Exists) is { } found)
                return found;
        return null;
    }
}

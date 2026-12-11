namespace SideHub.Agent.Browser;

/// <summary>
/// How a terminal's Chromium is started: a temporary profile of its own, its DevTools port chosen by Chromium on
/// 127.0.0.1 (read back from <c>DevToolsActivePort</c>), without a window on a machine with no screen.
/// </summary>
public static class BrowserLaunch
{
    /// <summary>The size of the window, and so of the page Playwright drives when it sets none (as its own browser).</summary>
    public const int WindowWidth = 1280;
    public const int WindowHeight = 720;

    /// <summary>The file Chromium writes in its profile once its DevTools port listens: the port, then the browser's path.</summary>
    public const string ActivePortFile = "DevToolsActivePort";

    /// <summary>
    /// Without a window on Linux when the terminal has no screen (<c>DISPLAY</c> nor <c>WAYLAND_DISPLAY</c>), as on a
    /// server; with one elsewhere, as Playwright MCP opens it on a workstation today.
    /// </summary>
    public static bool Headless(Func<string, string?> env, bool isLinux) =>
        isLinux && string.IsNullOrEmpty(env("DISPLAY")) && string.IsNullOrEmpty(env("WAYLAND_DISPLAY"));

    /// <param name="noSandbox">The agent runs as root: Chromium refuses to start sandboxed.</param>
    public static IReadOnlyList<string> Arguments(string profile, bool headless, bool noSandbox, bool isLinux)
    {
        var args = new List<string>
        {
            "--remote-debugging-port=0",
            $"--user-data-dir={profile}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-background-networking",
            "--disable-component-update",
            "--disable-sync",
            "--password-store=basic",
            "--use-mock-keychain",
            $"--window-size={WindowWidth},{WindowHeight}",
        };
        if (headless)
            args.AddRange(["--headless=new", "--remote-debugging-address=127.0.0.1", "--hide-scrollbars", "--mute-audio"]);
        if (noSandbox)
            args.Add("--no-sandbox");
        if (isLinux)
            args.Add("--disable-dev-shm-usage");
        args.Add("about:blank");
        return args;
    }

    /// <summary>The port and browser path of <c>DevToolsActivePort</c>, null while it is not (completely) written.</summary>
    public static (int Port, string BrowserPath)? ReadActivePort(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2 || !int.TryParse(lines[0], out var port) || port is <= 0 or > 65535
            || !lines[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
            return null;
        return (port, lines[1]);
    }
}

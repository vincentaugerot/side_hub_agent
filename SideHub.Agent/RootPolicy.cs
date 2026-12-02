namespace SideHub.Agent;

/// <summary>
/// Refuses to set up or run the agent as root (Unix). The backend drives the agent's terminals, so
/// running it as root hands the backend the whole machine; `curl … | sudo bash` with a token used to do
/// exactly that. <c>--allow-root</c> (or <see cref="AllowEnvVar"/>=1) opts in explicitly, and install.sh asks the
/// question in the terminal. The answer is kept in <see cref="ConsentPath"/>: later commands, the boot entry and
/// updates run as root without the flag. Deleting the file brings the refusal back.
/// </summary>
public static class RootPolicy
{
    public const string AllowFlag = "--allow-root";

    /// <summary>For service managers and scripts that cannot add a flag (the daemon gets the flag forwarded).</summary>
    public const string AllowEnvVar = "SIDEHUB_ALLOW_ROOT";

    /// <summary>Commands that neither write the config nor run the agent, so root may use them (e.g. to stop a
    /// daemon). Everything else is guarded, including unknown commands, which run as <c>start</c>.</summary>
    private static readonly HashSet<string> UnguardedCommands = new(StringComparer.Ordinal)
    {
        "stop", "status", "logs", "doctor", "help", "--help", "-h", "version", "--version",
    };

    public static bool IsGuarded(string command) => !UnguardedCommands.Contains(command);

    public static bool IsAllowedExplicitly(string[] args, string? envValue) =>
        args.Contains(AllowFlag) || envValue is "1" || string.Equals(envValue, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Root's consent, once given on this machine (root's home: only root reads or writes it).</summary>
    public static string ConsentPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sidehub", "allow-root");

    /// <summary>The error to print, or null when the command may run.</summary>
    public static string? Check(string command, string[] args, bool isRoot, string? envValue, bool consentKept = false)
    {
        if (!isRoot || !IsGuarded(command) || consentKept || IsAllowedExplicitly(args, envValue))
            return null;

        return "Refusing to run as root: the SideHub backend drives this agent's terminals, so as root it would control the whole machine.\n" +
               "[SideHub] Run it as an unprivileged user that owns the project (`sidehub-agent service install` then starts it at boot),\n" +
               $"[SideHub] or pass {AllowFlag} once (or set {AllowEnvVar}=1) if you really mean it: this machine then remembers it.";
    }

    /// <summary>Keeps root's consent in <paramref name="path"/> (0600, in a 0700 folder); kept as is when already there.</summary>
    public static void KeepConsent(string path)
    {
        if (File.Exists(path)) return;
        PrivateFiles.CreateDirectory(Path.GetDirectoryName(path)!);
        PrivateFiles.WriteAllText(path,
            $"Root allowed for the SideHub agent on {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC: SideHub controls this machine.\n" +
            "Delete this file to have the agent refuse root again.\n");
    }

    /// <summary>The warning printed when root is allowed.</summary>
    public static string Warning =>
        $"WARNING: running as root (allowed on this machine): the SideHub backend has full control of it. Delete {ConsentPath} to have it refused again.";

    /// <summary>Effective UID 0 on Unix. Windows (elevated or not) is not guarded.</summary>
    public static bool IsCurrentUserRoot() => !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;
}

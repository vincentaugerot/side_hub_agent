using SideHub.Agent.Usage;

namespace SideHub.Agent.Sandbox;

/// <summary>
/// The environment of a sandboxed terminal: the SideHub variables and the workspace secrets of the terminal the agent would
/// start on the machine, without those that name something of the machine (its PATH, its wrappers, its repository).
/// </summary>
public static class SandboxEnvironment
{
    /// <summary>Where the terminal's FIFO is in the container.</summary>
    public const string FifoPath = "/run/sidehub-notify";

    private static readonly HashSet<string> OfTheMachine = new(StringComparer.Ordinal)
    {
        "PATH", "SIDEHUB_CLI_WRAPPERS", "SIDEHUB_BASHRC", "SIDEHUB_LAUNCHED_CLI",
        QueueWorktree.RepositoryVariable, QueueWorktree.SetupVariable, QueueWorktree.SetupMarkerVariable,
        QueueWorktree.PlaceVariable, McpServerPolicy.EnvironmentKey, RunAnswerFiles.Variable,
    };

    /// <summary>What the terminal gets, from what the agent built for a normal one (<paramref name="terminal"/>).</summary>
    /// <param name="folder">The folder it opens in, which its CLI trusts.</param>
    public static Dictionary<string, string> For(IReadOnlyDictionary<string, string> terminal, string folder)
    {
        var environment = terminal
            // A workspace secret called DOCKER_HOST would send the docker client to another daemon.
            .Where(v => !OfTheMachine.Contains(v.Key) && !v.Key.StartsWith("DOCKER_", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
        if (environment.ContainsKey("SIDEHUB_PTY_NOTIFY_FIFO"))
            environment["SIDEHUB_PTY_NOTIFY_FIFO"] = FifoPath;
        environment[PtyEnvironmentPolicy.OpenedFolderVariable] = folder;
        return environment;
    }

    /// <summary>
    /// Added to the prompt of a task launched in a sandbox: what differs from the folder it would expect, and that only
    /// commits leave it.
    /// </summary>
    public const string PromptNote =
        "Note: you work in a sandbox, a container that holds a fresh clone of the repository and nothing else of the machine."
        + " Only what you commit leaves it: commit all your work before `sidehub-cli task done`."
        + " Dependencies are not installed and local files such as `.env` are absent: install what you need, and say what you"
        + " could not check. There is no remote to pull from or push to, and no access to the services of the machine.";
}

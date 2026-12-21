using System.Text.Json;

namespace SideHub.Cli.Commands;

/// <summary>
/// The user's other workspaces, from a terminal they opened: those whose settings accept tasks from it
/// (<c>task create --workspace</c>). Everything else stays in the terminal's workspace.
/// </summary>
public static class WorkspaceCommands
{
    private const string HowToOpen =
        "A workspace accepts them once its Owner or an Admin says so in SideHub: its settings, \"Tasks from other workspaces\".";

    public static async Task<int> ListAsync(SideHubApiClient client, bool json)
    {
        var workspaces = await client.GetOtherWorkspacesAsync();
        if (json)
        {
            Console.WriteLine(SideHubApiClient.Serialize(workspaces));
            return 0;
        }

        if (workspaces.GetArrayLength() == 0)
        {
            Console.WriteLine($"No other workspace accepts tasks from this terminal. {HowToOpen}");
            return 0;
        }

        foreach (var workspace in workspaces.EnumerateArray())
        {
            var canQueue = workspace.GetProperty("canQueue").GetBoolean();
            Console.WriteLine($"{Name(workspace)} ({Id(workspace)}): {(canQueue ? "create and queue tasks" : "create tasks")}");
            var repositories = workspace.GetProperty("repositories").EnumerateArray().ToList();
            Console.WriteLine($"  Repositories: {(repositories.Count == 0 ? "(none)" : string.Join(", ", repositories.Select(Name)))}");
            if (!canQueue)
                continue;
            var agents = workspace.GetProperty("agents").EnumerateArray().ToList();
            Console.WriteLine(agents.Count == 0 ? "  Agents: (none)" : "  Agents:");
            foreach (var agent in agents)
            {
                var repository = repositories.FirstOrDefault(r => Id(r) == agent.GetProperty("repositoryId").GetString());
                Console.WriteLine($"    {Name(agent)} ({Id(agent)})"
                    + (repository.ValueKind == JsonValueKind.Object ? $", {Name(repository)}" : "")
                    + (agent.GetProperty("online").GetBoolean() ? "" : ", offline"));
            }
        }
        return 0;
    }

    /// <summary>The id of the workspace <paramref name="idOrName"/> names, or null with the reason on stderr.</summary>
    public static async Task<string?> FindAsync(SideHubApiClient client, string idOrName)
    {
        var workspaces = (await client.GetOtherWorkspacesAsync()).EnumerateArray().ToList();
        var wanted = idOrName.Trim();
        var named = workspaces.Where(w => string.Equals(Id(w), wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Name(w), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 1)
            return Id(named[0]);

        Console.Error.WriteLine(named.Count > 1
            ? $"Several workspaces are named '{wanted}', give the id: {string.Join(", ", named.Select(Id))}"
            : $"Workspace '{wanted}' does not accept tasks from this terminal, or you are not a member of it. "
              + $"Accepting: {(workspaces.Count == 0 ? "(none)" : string.Join(", ", workspaces.Select(Name)))}. {HowToOpen}");
        return null;
    }

    private static string Id(JsonElement element) => element.GetProperty("id").GetString()!;

    private static string Name(JsonElement element) => element.GetProperty("name").GetString()!;
}

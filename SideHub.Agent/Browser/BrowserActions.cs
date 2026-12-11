using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideHub.Agent.Browser;

/// <summary>One thing the CLI did in its browser (<c>pty.browser.action</c>): its Playwright tool and a short label.</summary>
public sealed record BrowserAction(string Id, string Tool, string Label, DateTime At);

/// <summary>
/// The CLI's actions in its browser, read from its transcript as the Conversation mode reads it: the calls of a
/// Playwright MCP tool (<c>browser_*</c>). claude writes them as <c>tool_use</c> blocks named
/// <c>mcp__&lt;server&gt;__browser_click</c>; codex as <c>McpToolCall</c> items (<c>item_started</c>, then
/// <c>item_completed</c>). Each call is returned once.
/// </summary>
public sealed class BrowserActionReader(string provider)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public static bool Supports(string provider) => provider is "claude" or "codex";

    public IReadOnlyList<BrowserAction> Parse(string line)
    {
        if (!line.Contains("browser_", StringComparison.Ordinal))
            return [];
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return [];
            var at = Timestamp(root) ?? DateTime.UtcNow;
            return provider switch
            {
                "claude" => Claude(root, at),
                "codex" => Codex(root, at),
                _ => [],
            };
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private List<BrowserAction> Claude(JsonElement root, DateTime at)
    {
        var actions = new List<BrowserAction>();
        if (Str(root, "type") != "assistant" || !root.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return actions;
        foreach (var part in content.EnumerateArray())
        {
            if (Str(part, "type") != "tool_use" || Str(part, "id") is not { } id
                || BrowserActionLabels.ToolName(Str(part, "name")) is not { } tool || !_seen.Add(id))
                continue;
            var input = part.TryGetProperty("input", out var i) ? i : default;
            actions.Add(new BrowserAction(id, tool, BrowserActionLabels.Label(tool, input), at));
        }
        return actions;
    }

    private List<BrowserAction> Codex(JsonElement root, DateTime at)
    {
        if (Str(root, "type") != "event_msg" || !root.TryGetProperty("payload", out var payload)
            || Str(payload, "type") is not ("item_started" or "item_completed")
            || !payload.TryGetProperty("item", out var item) || Str(item, "type") != "McpToolCall"
            || Str(item, "id") is not { } id || BrowserActionLabels.ToolName(Str(item, "tool")) is not { } tool
            || !_seen.Add(id))
            return [];
        var arguments = item.TryGetProperty("arguments", out var a) ? a : default;
        return [new BrowserAction(id, tool, BrowserActionLabels.Label(tool, arguments), at)];
    }

    private static DateTime? Timestamp(JsonElement root) =>
        Str(root, "timestamp") is { } text && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    public static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>The short label of a Playwright tool call, as the browser view lists it (« Clique « Appliquer » »).</summary>
public static partial class BrowserActionLabels
{
    private const int MaxQuoted = 60;

    [GeneratedRegex(@"^mcp__.+__(browser_[a-z_]+)$")]
    private static partial Regex McpToolName();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary><c>browser_click</c> for claude's <c>mcp__playwright__browser_click</c> or codex's <c>browser_click</c>; null for any other tool.</summary>
    public static string? ToolName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (McpToolName().Match(name) is { Success: true } m) return m.Groups[1].Value;
        return name.StartsWith("browser_", StringComparison.Ordinal) && name.Length > "browser_".Length ? name : null;
    }

    public static string Label(string tool, JsonElement args)
    {
        string? S(string name) => BrowserActionReader.Str(args, name) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;
        bool B(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        string? N(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetRawText()
            : null;
        string On(string verb, string? element) => element is null ? verb : $"{verb} {Quote(element)}";

        switch (tool)
        {
            case "browser_navigate":
                return S("url") is { } url ? $"Ouvre {Address(url)}" : "Ouvre une page";
            case "browser_navigate_back":
                return "Revient à la page précédente";
            case "browser_navigate_forward":
                return "Avance d'une page";
            case "browser_click":
                return On(B("doubleClick") ? "Double-clique" : S("button") == "right" ? "Clic droit sur" : "Clique", S("element"));
            case "browser_type":
                return On("Saisit du texte dans", S("element")) + (B("submit") ? " et valide" : "");
            case "browser_fill_form":
            {
                var names = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array
                    ? fields.EnumerateArray().Select(f => BrowserActionReader.Str(f, "name")).OfType<string>().Where(n => n.Trim().Length > 0).ToList()
                    : [];
                return names.Count == 0 ? "Remplit un formulaire" : $"Remplit {string.Join(", ", names.Take(3).Select(Quote))}{(names.Count > 3 ? "…" : "")}";
            }
            case "browser_select_option":
                return On("Choisit une option dans", S("element"));
            case "browser_hover":
                return On("Survole", S("element"));
            case "browser_drag":
                return S("startElement") is { } from && S("endElement") is { } to ? $"Glisse {Quote(from)} vers {Quote(to)}" : "Glisse un élément";
            case "browser_press_key":
                return S("key") is { } key ? $"Appuie sur {Clip(key)}" : "Appuie sur une touche";
            case "browser_snapshot":
                return "Lit la page";
            case "browser_take_screenshot":
                return "Prend une capture d'écran";
            case "browser_wait_for":
                return S("text") is { } text ? $"Attend {Quote(text)}"
                    : S("textGone") is { } gone ? $"Attend la disparition de {Quote(gone)}"
                    : N("time") is { } time ? $"Attend {time} s"
                    : "Attend";
            case "browser_evaluate":
                return "Exécute un script dans la page";
            case "browser_run_code":
                return "Exécute du code Playwright";
            case "browser_tabs":
                return S("action") switch
                {
                    "new" => "Ouvre un onglet",
                    "close" => "Ferme un onglet",
                    "select" => "Change d'onglet",
                    _ => "Liste les onglets",
                };
            case "browser_close":
                return "Ferme le navigateur";
            case "browser_resize":
                return N("width") is { } w && N("height") is { } h ? $"Redimensionne la page en {w}×{h}" : "Redimensionne la page";
            case "browser_console_messages":
                return "Lit la console";
            case "browser_network_requests":
                return "Lit les requêtes réseau";
            case "browser_handle_dialog":
                return B("accept") ? "Accepte la boîte de dialogue" : "Refuse la boîte de dialogue";
            case "browser_file_upload":
                return "Envoie un fichier";
            case "browser_install":
                return "Installe le navigateur";
            case "browser_pdf_save":
                return "Enregistre la page en PDF";
            case "browser_mouse_click_xy":
                return N("x") is { } x && N("y") is { } y ? $"Clique en {x}, {y}" : "Clique";
            case "browser_mouse_move_xy":
                return "Déplace la souris";
            case "browser_mouse_drag_xy":
                return "Glisse avec la souris";
            default:
                if (tool.StartsWith("browser_verify_", StringComparison.Ordinal))
                    return "Vérifie la page";
                return tool["browser_".Length..].Replace('_', ' ');
        }
    }

    /// <summary>« text », on one line, cut when long.</summary>
    private static string Quote(string text) => $"« {Clip(text)} »";

    private static string Clip(string text)
    {
        var line = Spaces().Replace(text, " ").Trim();
        return line.Length <= MaxQuoted ? line : line[..(MaxQuoted - 1)].TrimEnd() + "…";
    }

    /// <summary>The host and path of an address, without its query (it may carry a token) nor fragment.</summary>
    public static string Address(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return Clip(url.Split('?', '#')[0]);
        var path = uri.AbsolutePath == "/" ? "" : uri.AbsolutePath;
        return Clip(uri.IsDefaultPort ? $"{uri.Host}{path}" : $"{uri.Host}:{uri.Port}{path}");
    }
}

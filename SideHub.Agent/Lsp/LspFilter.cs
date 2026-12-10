using System.Text.Json.Nodes;
using SideHub.Agent.Files;

namespace SideHub.Agent.Lsp;

/// <summary>
/// What passes between SideHub and a language server (side_hub explorer design, lot 4), read only: the requests that
/// navigate and the document notifications, nothing that renames, fixes or formats. The rules are here, on the agent: a
/// page that was changed cannot get past them.
/// <para>
/// Paths: SideHub never sends one of the machine. A document is <c>root:///src/app/x.ts</c>, relative to the place's
/// folder, turned into the server's <c>file://</c> URI here; a <c>file:</c> URI from SideHub is refused. On the way
/// back, a <c>file://</c> URI inside the folder becomes <c>root:///</c> again.
/// </para>
/// </summary>
public static class LspFilter
{
    public const string RootScheme = "root:///";

    /// <summary>The string a JSON value holds, null for anything else (a page or a server may send what it likes).</summary>
    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    /// <summary>The requests SideHub may send, besides <c>initialize</c> (answered by the agent after the first).</summary>
    public static readonly IReadOnlySet<string> Requests = new HashSet<string>(StringComparer.Ordinal)
    {
        "textDocument/definition", "textDocument/declaration", "textDocument/typeDefinition", "textDocument/implementation",
        "textDocument/references", "textDocument/hover", "textDocument/documentSymbol", "workspace/symbol",
    };

    /// <summary>The requests whose answer is a place in the code: the agent adds the line found there.</summary>
    public static readonly IReadOnlySet<string> LocationRequests = new HashSet<string>(StringComparer.Ordinal)
    {
        "textDocument/definition", "textDocument/declaration", "textDocument/typeDefinition", "textDocument/implementation",
        "textDocument/references",
    };

    /// <summary>The capabilities a server keeps in its answer to <c>initialize</c>: what navigates, and how documents
    /// are synchronized.</summary>
    private static readonly HashSet<string> Capabilities = new(StringComparer.Ordinal)
    {
        "positionEncoding", "textDocumentSync", "hoverProvider", "definitionProvider", "declarationProvider",
        "typeDefinitionProvider", "implementationProvider", "referencesProvider", "documentSymbolProvider",
        "workspaceSymbolProvider",
    };

    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int ServerNotInitialized = -32002;

    // --- Paths ---

    /// <summary>The <c>file://</c> URI of <paramref name="directory"/>.</summary>
    public static string FolderUri(string directory) => new Uri(Path.TrimEndingDirectorySeparator(directory)).AbsoluteUri;

    /// <summary>The server's URI of <c>root:///&lt;path&gt;</c>, or null when it is not a plain path inside the folder.</summary>
    public static string? ToFileUri(string rootUri, string directory)
    {
        if (!rootUri.StartsWith(RootScheme, StringComparison.Ordinal))
            return null;
        var relative = rootUri[RootScheme.Length..];
        string decoded;
        try { decoded = string.Join('/', relative.Split('/').Select(Uri.UnescapeDataString)); }
        catch (UriFormatException) { return null; }
        if (decoded.Length == 0)
            return FolderUri(directory);
        if (FileExplorer.Segments(decoded) is not { Length: > 0 } segments)
            return null;
        return new Uri(Path.Combine([directory, .. segments])).AbsoluteUri;
    }

    /// <summary><c>root:///&lt;path&gt;</c> for a server's <c>file://</c> URI inside the folder; null for any other.</summary>
    public static string? ToRootUri(string fileUri, string directory)
    {
        if (!fileUri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(fileUri, UriKind.Absolute, out var uri) || !uri.IsFile)
            return null;
        string relative;
        try { relative = Path.GetRelativePath(directory, Path.GetFullPath(uri.LocalPath)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (relative == ".")
            return RootScheme;
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal))
            return null;
        return RootScheme + string.Join('/', relative.Split(Path.DirectorySeparatorChar, '/').Select(Uri.EscapeDataString));
    }

    /// <summary>
    /// Every <c>root:///</c> string of a message from SideHub turned into the server's URI. False when the message holds
    /// a path of the machine (<c>file:</c>) or a <c>root:///</c> one that leaves the folder: it does not pass.
    /// </summary>
    public static bool ToServer(JsonNode? node, string directory)
    {
        var ok = true;
        Rewrite(node, value =>
        {
            if (value.StartsWith(RootScheme, StringComparison.Ordinal))
            {
                var mapped = ToFileUri(value, directory);
                if (mapped is null) ok = false;
                return mapped ?? value;
            }
            if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                ok = false;
            return value;
        });
        return ok;
    }

    /// <summary>
    /// A message of the server for SideHub: its URIs inside the folder as <c>root:///</c>, and the workspace's secrets
    /// masked in every text (a hover may show a literal).
    /// </summary>
    public static void ToClient(JsonNode? node, string directory, Func<string, string>? mask) =>
        Rewrite(node, value =>
        {
            if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return ToRootUri(value, directory) ?? value;
            return mask is null ? value : mask(value);
        });

    /// <summary>Replaces each string value of <paramref name="node"/> (property names stay) by what <paramref name="map"/> gives.</summary>
    private static void Rewrite(JsonNode? node, Func<string, string> map)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (child is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        var mapped = map(text);
                        if (!ReferenceEquals(mapped, text) && mapped != text)
                            obj[key] = mapped;
                    }
                    else
                        Rewrite(child, map);
                }
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        var mapped = map(text);
                        if (mapped != text)
                            array[i] = mapped;
                    }
                    else
                        Rewrite(array[i], map);
                }
                break;
        }
    }

    // --- initialize ---

    /// <summary>
    /// The parameters of SideHub's <c>initialize</c> for the server: the place's folder as the root (SideHub does not know
    /// it), the agent's process (a server that outlives the agent ends), every <c>dynamicRegistration</c> off so the
    /// server says all it does in its answer, no workspace edits, and the agent's own options for the server.
    /// </summary>
    public static JsonObject InitializeParams(JsonObject? fromClient, string directory, JsonObject? initializationOptions = null)
    {
        var parameters = fromClient?.DeepClone() as JsonObject ?? [];
        var rootUri = FolderUri(directory);
        parameters["processId"] = Environment.ProcessId;
        parameters["rootUri"] = rootUri;
        parameters["rootPath"] = directory;
        parameters["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = rootUri, ["name"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)) });
        parameters["clientInfo"] = new JsonObject { ["name"] = "SideHub code explorer" };
        parameters.Remove("initializationOptions");
        if (initializationOptions is not null)
            parameters["initializationOptions"] = initializationOptions.DeepClone();
        var capabilities = parameters["capabilities"] as JsonObject ?? [];
        parameters["capabilities"] = capabilities;
        NoDynamicRegistration(capabilities);
        var workspace = capabilities["workspace"] as JsonObject ?? [];
        capabilities["workspace"] = workspace;
        workspace["applyEdit"] = false;
        workspace.Remove("workspaceEdit");
        workspace["workspaceFolders"] = true;
        workspace["configuration"] = true;
        return parameters;
    }

    private static void NoDynamicRegistration(JsonNode? node)
    {
        if (node is not JsonObject obj)
            return;
        foreach (var (key, child) in obj.ToList())
        {
            if (key == "dynamicRegistration")
                obj[key] = false;
            else
                NoDynamicRegistration(child);
        }
    }

    /// <summary>The server's answer to <c>initialize</c> with only the capabilities SideHub may use.</summary>
    public static JsonObject InitializeResult(JsonObject? result)
    {
        var kept = new JsonObject();
        if (result?["capabilities"] is JsonObject capabilities)
        {
            foreach (var (key, value) in capabilities)
            {
                if (Capabilities.Contains(key))
                    kept[key] = value?.DeepClone();
            }
        }
        var answer = new JsonObject { ["capabilities"] = kept };
        if (result?["serverInfo"] is JsonObject info)
            answer["serverInfo"] = info.DeepClone();
        return answer;
    }

    // --- Requests of the server ---

    /// <summary>
    /// The agent's answer to a request of the server: SideHub never gets one. Its settings are the defaults, a workspace
    /// edit is refused (read only), progress and messages need no one. <c>Error</c> set for a request it does not know.
    /// </summary>
    public static (JsonNode? Result, string? Error) AnswerServerRequest(string method, JsonNode? parameters, string directory) => method switch
    {
        "workspace/configuration" => (new JsonArray((parameters?["items"] as JsonArray ?? []).Select(_ => (JsonNode?)null).ToArray()), null),
        "workspace/workspaceFolders" => (new JsonArray(new JsonObject
        {
            ["uri"] = FolderUri(directory),
            ["name"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
        }), null),
        "workspace/applyEdit" => (new JsonObject { ["applied"] = false, ["failureReason"] = "The SideHub code explorer is read only." }, null),
        "window/showDocument" => (new JsonObject { ["success"] = false }, null),
        "client/registerCapability" or "client/unregisterCapability" or "window/workDoneProgress/create"
            or "window/showMessageRequest" or "workspace/codeLens/refresh" or "workspace/semanticTokens/refresh"
            or "workspace/inlayHint/refresh" or "workspace/inlineValue/refresh" or "workspace/diagnostic/refresh"
            or "workspace/foldingRange/refresh" => (null, null),
        _ => (null, $"{method} is not handled by the SideHub code explorer."),
    };

    // --- Messages ---

    public static JsonObject Response(JsonNode? id, JsonNode? result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

    public static JsonObject ErrorResponse(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    public static JsonObject Notification(string method, JsonNode? parameters) =>
        new() { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };

    public static JsonObject Request(long id, string method, JsonNode? parameters) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };

    // --- Lines of the places found ---

    /// <summary>
    /// Adds to each place of an answer (Location or LocationLink, one or a list) inside the folder the line found there,
    /// as <c>sidehubPreview</c>, cut and masked as the lines of a search: the explorer's « Recherche » view lists them. A
    /// file that may hold secrets shows no line. Reads each file once, the first <paramref name="maxFiles"/> files only.
    /// </summary>
    public static void AddPreviews(JsonNode? result, string directory, Func<string, string>? mask, int maxPlaces = 200, int maxFiles = 50)
    {
        var places = result switch
        {
            JsonArray array => array.OfType<JsonObject>().Take(maxPlaces).ToList(),
            JsonObject single => [single],
            _ => [],
        };
        var files = new Dictionary<string, string[]?>(StringComparer.Ordinal);
        foreach (var place in places)
        {
            var uri = Text(place["uri"] ?? place["targetUri"]);
            var range = (place["range"] ?? place["targetSelectionRange"] ?? place["targetRange"]) as JsonObject;
            if (uri is null || !uri.StartsWith(RootScheme, StringComparison.Ordinal) || range?["start"] is not JsonObject start)
                continue;
            var path = string.Join('/', uri[RootScheme.Length..].Split('/').Select(Uri.UnescapeDataString));
            if (!files.TryGetValue(path, out var lines))
            {
                if (files.Count >= maxFiles)
                    continue;
                var read = FileExplorer.Read(directory, path, reveal: false, mask);
                lines = read is { Error: null, Encoding: "text", Content: { } content } ? content.Split('\n') : null;
                files[path] = lines;
            }
            var line = Number(start["line"]) ?? -1;
            var character = Number(start["character"]) ?? 0;
            if (lines is null || line < 0 || line >= lines.Length)
                continue;
            place["sidehubPreview"] = FileSearch.Preview(lines[line].TrimEnd('\r'), character + 1, null);
        }
    }
}

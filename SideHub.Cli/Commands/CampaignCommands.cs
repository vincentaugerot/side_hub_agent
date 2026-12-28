using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SideHub.Cli.Commands;

/// <summary>One company of an import: its SIREN is its key, its address a generic one (contact@), never a person's.</summary>
public sealed record CampaignContactRow(string? Siren, string? Company, string? Commune, string? Website, string? Email, string? Phone = null);

/// <summary>The companies a file names, and the columns (or JSON properties) it has that are none of theirs.</summary>
public sealed record CampaignContactsFile(IReadOnlyList<CampaignContactRow> Contacts, IReadOnlyList<string> IgnoredColumns);

/// <summary>
/// The automations of an acquisition campaign: its companies, SideHub's grant before each message, and what happened to
/// each message. In a step of one of the campaign's automations (a run token) the campaign is found on its own; elsewhere
/// <c>--campaign &lt;id&gt;</c> names it. Company data and reply texts come from outside: they are printed as plain text.
/// </summary>
public static class CampaignCommands
{
    /// <summary>The exit code of <c>send-request</c> when SideHub refuses: the message must not be sent.</summary>
    public const int Refused = 3;

    /// <summary>The most companies the API takes in one call: a bigger file is sent in chunks of that size.</summary>
    public const int BatchSize = 500;

    private static readonly string[] Fields = ["siren", "company", "commune", "website", "email", "phone"];
    private static readonly string[] States = ["pending", "to-validate", "sent", "replied", "refused", "bounced"];
    private static readonly string[] Intents = ["meeting", "later", "no"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    /// <summary>The campaign of this run, or with <c>--campaign</c> and a person's token, the campaign as its page reads it.</summary>
    public static async Task<int> GetAsync(SideHubApiClient client, string[] args, bool json)
    {
        const string usage = "Usage: sidehub-cli campaign get [--campaign <id>]";
        if (CommandArgs.Parse(args, ["--campaign"]) is not { } options)
        {
            Console.Error.WriteLine(usage);
            return 1;
        }

        JsonElement campaign;
        if (!client.IsRunToken && options.Get("--campaign") is not null)
        {
            if (await CampaignIdAsync(client, options) is not { } campaignId)
                return 1;
            campaign = await client.GetCampaignAsync(campaignId);
        }
        else if (await OfRunAsync(client) is { } ofRun)
        {
            campaign = ofRun;
        }
        else
        {
            return 1;
        }

        if (json)
        {
            Console.WriteLine(SideHubApiClient.Serialize(campaign));
            return 0;
        }

        Print(campaign);
        return 0;
    }

    /// <summary>What a campaign is and where it stands; a run is only given the first lines.</summary>
    internal static void Print(JsonElement campaign)
    {
        Console.WriteLine($"Campaign:      {Plain(Prop(campaign, "name"))} ({Prop(campaign, "id")})");
        Console.WriteLine($"Type:          {Prop(campaign, "type") ?? "-"}");
        Console.WriteLine($"Status:        {Prop(campaign, "status") ?? "-"}");
        Console.WriteLine($"Sends per day: {Prop(campaign, "dailySendCap") ?? "-"}");
        if (Prop(campaign, "contactCount") is { } contacts)
            Console.WriteLine($"Companies:     {contacts}");
        if (Prop(campaign, "listsToValidate") is { } lists)
            Console.WriteLine($"Lists to validate: {lists}");
        if (Prop(campaign, "repliesToHandle") is { } replies)
            Console.WriteLine($"Replies to handle: {replies}");
        if (campaign.TryGetProperty("goal", out var goal) && goal.ValueKind == JsonValueKind.Object)
            Console.WriteLine($"Result:        {(campaign.TryGetProperty("result", out var result) ? Int(result, "value") : 0)} of {Int(goal, "target")} {Prop(goal, "measure")}");
        if (Prop(campaign, "endsOn") is { } endsOn)
            Console.WriteLine($"Ends on:       {endsOn}{(Prop(campaign, "isDue") == "true" ? " (reached: the user decides in SideHub to continue, change or stop it)" : "")}");
        var automations = Items(campaign, "automations");
        if (automations.Count > 0)
            Console.WriteLine("Automations:");
        foreach (var automation in automations)
        {
            var launches = Items(automation, "launches").Select(l =>
                (Prop(l, "cron") is { } cron ? $"{Plain(Prop(l, "label") ?? cron)} ({Prop(l, "timeZone") ?? "UTC"})"
                    : Prop(l, "sourceWorkflowName") is { } source ? $"after {Plain(source)}" : Prop(l, "kind") ?? "")
                + (Prop(l, "isActive") == "true" ? "" : ", off"));
            Console.WriteLine($"  {Prop(automation, "workflowId")}  {Plain(Prop(automation, "name"))}: {string.Join("; ", launches.DefaultIfEmpty("by hand"))}");
        }
        var missing = Items(campaign, "missing");
        if (missing.Count > 0)
            Console.WriteLine("Still missing before it can start:");
        foreach (var item in missing)
            Console.WriteLine($"  {(Prop(item, "kind") == "secret" ? "secret" : "MCP server")} {Plain(Prop(item, "name"))}, for {Plain(Prop(item, "workflowName"))} ({Prop(item, "workflowId")})");
    }

    /// <summary><c>campaign contacts [--state &lt;state&gt;]</c>: the companies of the campaign and where each stands.</summary>
    public static async Task<int> ContactsAsync(SideHubApiClient client, string[] args, bool json)
    {
        const string usage = "Usage: sidehub-cli campaign contacts [--state pending|to-validate|sent|replied|refused|bounced] [--campaign <id>]";
        if (CommandArgs.Parse(args, ["--state", "--campaign"]) is not { } options
            || (options.Get("--state") is { } wanted && !States.Contains(wanted)))
        {
            Console.Error.WriteLine(usage);
            return 1;
        }
        if (await CampaignIdAsync(client, options) is not { } campaignId)
            return 1;

        var state = options.Get("--state");
        var contacts = (await client.GetCampaignContactsAsync(campaignId)).EnumerateArray()
            .Where(contact => state is null || StateOf(contact, campaignId) == state
                || (state == "refused" && contact.TryGetProperty("refused", out var r) && r.ValueKind == JsonValueKind.True))
            .ToList();

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(contacts, JsonOptions));
            return 0;
        }
        if (contacts.Count == 0)
        {
            Console.WriteLine(state is null ? "No company in this campaign." : $"No company of this campaign is {state}.");
            return 0;
        }

        Console.WriteLine($"{"SIREN",-10} {"STATE",-12} {"LAST EVENT",-30} {"COMPANY"}");
        Console.WriteLine(new string('-', 110));
        foreach (var contact in contacts)
        {
            var entry = EntryOf(contact, campaignId);
            var stateText = contact.TryGetProperty("refused", out var r) && r.ValueKind == JsonValueKind.True ? "refused" : StateOf(contact, campaignId) ?? "-";
            var last = entry is { } e && e.TryGetProperty("lastEvent", out var ev) && ev.ValueKind == JsonValueKind.Object
                ? $"{Prop(ev, "kind")}{(Prop(ev, "messageKey") is { } key ? $" {key}" : "")} {Day(Prop(ev, "at"))}"
                : "-";
            var details = new[] { Prop(contact, "commune"), Prop(contact, "email"), Prop(contact, "phone"), Prop(contact, "website") }
                .Where(d => !string.IsNullOrWhiteSpace(d)).Select(Plain);
            var waits = entry is { } w && w.TryGetProperty("replyWaits", out var rw) && rw.ValueKind == JsonValueKind.True ? " (reply to handle)" : "";
            Console.WriteLine($"{Plain(Prop(contact, "siren")),-10} {stateText,-12} {Plain(last),-30} {Plain(Prop(contact, "company"))}{waits}");
            if (details.Any())
                Console.WriteLine($"{"",-10} {"",-12} {"",-30} {string.Join(", ", details)}");
        }
        Console.WriteLine();
        Console.WriteLine($"{contacts.Count} compan{(contacts.Count == 1 ? "y" : "ies")}.");
        return 0;
    }

    /// <summary>
    /// <c>campaign contacts-import &lt;file.json|file.csv|-&gt;</c>: sent in chunks of <see cref="BatchSize"/>, the results
    /// summed. Importing a file again never duplicates a company: what changed is updated, the rest left as it is.
    /// </summary>
    public static async Task<int> ImportAsync(SideHubApiClient client, string[] args, bool json)
    {
        const string usage = "Usage: sidehub-cli campaign contacts-import <file.json|file.csv|-> [--campaign <id>]\n"
            + "       a JSON array of { siren, company, commune, website, email, phone }, or a CSV whose header row names those columns";
        if (CommandArgs.Parse(args, ["--campaign"]) is not { } options || options.Positional is not { } path)
        {
            Console.Error.WriteLine(usage);
            return 1;
        }

        string text;
        if (path == "-")
        {
            text = await Console.In.ReadToEndAsync();
        }
        else if (!File.Exists(path))
        {
            Console.Error.WriteLine($"Error: file not found: {path}");
            return 1;
        }
        else
        {
            text = await File.ReadAllTextAsync(path);
        }

        CampaignContactsFile file;
        try
        {
            file = ReadContacts(text);
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine(usage);
            return 1;
        }
        if (file.Contacts.Count == 0)
        {
            Console.Error.WriteLine("Error: the file names no company.");
            return 1;
        }
        if (file.IgnoredColumns.Count > 0)
            Console.Error.WriteLine($"Ignored (not a field of a company): {string.Join(", ", file.IgnoredColumns.Select(Plain))}. "
                + $"The fields are {string.Join(", ", Fields)}.");

        if (await CampaignIdAsync(client, options) is not { } campaignId)
            return 1;

        int added = 0, updated = 0, unchanged = 0;
        var refused = new List<string>();
        var errors = new List<ImportError>();
        for (var start = 0; start < file.Contacts.Count; start += BatchSize)
        {
            var chunk = file.Contacts.Skip(start).Take(BatchSize).ToList();
            JsonElement result;
            try
            {
                result = await client.ImportCampaignContactsAsync(campaignId, chunk);
            }
            catch (HttpRequestException) when (start > 0)
            {
                Console.Error.WriteLine($"Stopped after {start} of {file.Contacts.Count} companies: importing the file again never duplicates them.");
                throw;
            }
            added += Int(result, "added");
            updated += Int(result, "updated");
            unchanged += Int(result, "unchanged");
            refused.AddRange(Items(result, "refused").Select(s => s.GetString()).OfType<string>());
            errors.AddRange(Items(result, "errors").Select(e => new ImportError(start + Int(e, "index"), Prop(e, "siren"), Prop(e, "error") ?? "")));
        }

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { added, updated, unchanged, refused, errors }, JsonOptions));
            return 0;
        }

        Console.WriteLine($"Imported {file.Contacts.Count} compan{(file.Contacts.Count == 1 ? "y" : "ies")}: {added} added, {updated} updated, "
            + $"{unchanged} unchanged, {refused.Count} refused, {errors.Count} error(s).");
        if (refused.Count > 0)
            Console.WriteLine($"Refused (the workspace does not contact them): {string.Join(", ", refused.Select(Plain))}");
        foreach (var error in errors)
            Console.WriteLine($"  #{error.Index + 1}{(error.Siren is null ? "" : $" (siren {Plain(error.Siren)})")}: {Plain(error.Error)}");
        return 0;
    }

    /// <summary>
    /// <c>campaign send-request &lt;siren&gt; --message &lt;key&gt;</c>: SideHub's grant to send that message to that company.
    /// Exit code 0 when granted, with the values to send; <see cref="Refused"/> when refused: then nothing is sent.
    /// </summary>
    public static async Task<int> SendRequestAsync(SideHubApiClient client, string[] args, bool json)
    {
        const string usage = "Usage: sidehub-cli campaign send-request <siren> --message <key> [--list <listId>] [--item <itemId>] [--campaign <id>]\n"
            + "       exit code 0: granted, send the values printed; exit code 3: refused, send nothing";
        if (CommandArgs.Parse(args, ["--message", "--list", "--item", "--campaign"]) is not { } options
            || options.Positional is not { } siren || string.IsNullOrWhiteSpace(options.Get("--message")))
        {
            Console.Error.WriteLine(usage);
            return 1;
        }
        var listId = options.Get("--list");
        if (listId is not null && !Guid.TryParse(listId, out _))
        {
            Console.Error.WriteLine($"Error: --list takes the id of a list (a GUID), not '{Plain(listId)}'.");
            return 1;
        }
        if (await CampaignIdAsync(client, options) is not { } campaignId)
            return 1;

        var messageKey = options.Get("--message")!;
        var result = await client.RequestCampaignSendAsync(campaignId, siren, messageKey, listId, options.Get("--item"));
        var granted = result.TryGetProperty("granted", out var g) && g.ValueKind == JsonValueKind.True;

        if (json)
        {
            Console.WriteLine(SideHubApiClient.Serialize(result));
            return granted ? 0 : Refused;
        }

        if (!granted)
        {
            Console.Error.WriteLine($"Refused ({Prop(result, "refusal") ?? "refused"}): {Plain(Prop(result, "message") ?? "SideHub does not grant this message.")}");
            Console.Error.WriteLine($"Do not send message {Plain(messageKey)} to {Plain(siren)}, and do not ask again for it.");
            return Refused;
        }

        Console.WriteLine($"Granted: message {Plain(messageKey)} to {Plain(siren)} (authorization {Prop(result, "authorizationId")}, "
            + $"{Prop(result, "grantedToday") ?? "?"} of {Prop(result, "dailyCap") ?? "?"} granted today).");
        if (result.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object && values.EnumerateObject().Any())
        {
            Console.WriteLine("Values to send (as a person kept them):");
            foreach (var value in values.EnumerateObject())
            {
                var lines = (Prop(values, value.Name) ?? "").ReplaceLineEndings("\n").Split('\n');
                if (lines.Length == 1)
                {
                    Console.WriteLine($"  {Plain(value.Name)}: {Plain(lines[0])}");
                    continue;
                }
                Console.WriteLine($"  {Plain(value.Name)}:");
                foreach (var line in lines)
                    Console.WriteLine($"    {Plain(line)}");
            }
        }
        Console.WriteLine($"Once sent: sidehub-cli campaign note-sent {Plain(siren)} --message {Plain(messageKey)}");
        return 0;
    }

    /// <summary>The <c>note-*</c> commands: what happened to the company in the campaign.</summary>
    /// <param name="kind">prepared, sent, reply, refusal, bounce or error.</param>
    public static async Task<int> NoteAsync(SideHubApiClient client, string[] args, bool json, string kind)
    {
        var usage = kind switch
        {
            "sent" => "Usage: sidehub-cli campaign note-sent <siren> --message <key> [--campaign <id>]",
            "reply" => "Usage: sidehub-cli campaign note-reply <siren> (--text \"...\" | --text-file <path>) [--intent meeting|later|no] [--month yyyy-MM] [--campaign <id>]",
            "refusal" => "Usage: sidehub-cli campaign note-refusal <siren> [--text \"...\" | --text-file <path>] [--campaign <id>]",
            "bounce" => "Usage: sidehub-cli campaign note-bounce <siren> --message <key> [--text \"...\" | --text-file <path>] [--campaign <id>]",
            "error" => "Usage: sidehub-cli campaign note-error <siren> --message <key> [--text \"...\" | --text-file <path>] [--campaign <id>]",
            _ => "Usage: sidehub-cli campaign note-prepared <siren> [--message <key>] [--campaign <id>]"
        };
        string[] valued = kind switch
        {
            "sent" => ["--message", "--campaign"],
            "prepared" => ["--message", "--campaign"],
            "reply" => ["--text", "--text-file", "--intent", "--month", "--campaign"],
            "refusal" => ["--text", "--text-file", "--campaign"],
            _ => ["--message", "--text", "--text-file", "--campaign"]
        };
        if (CommandArgs.Parse(args, valued) is not { } options || options.Positional is not { } siren)
        {
            Console.Error.WriteLine(usage);
            return 1;
        }

        var messageKey = options.Get("--message");
        var intent = options.Get("--intent");
        var month = options.Get("--month");
        var needsMessage = kind is "sent" or "bounce" or "error";
        if ((needsMessage && string.IsNullOrWhiteSpace(messageKey))
            || (options.Get("--text") is not null && options.Get("--text-file") is not null)
            || (intent is not null && !Intents.Contains(intent))
            || (month is not null && !DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
        {
            Console.Error.WriteLine(usage);
            return 1;
        }

        var text = options.Get("--text");
        if (options.Get("--text-file") is { } textFile)
        {
            if (textFile != "-" && !File.Exists(textFile))
            {
                Console.Error.WriteLine($"Error: file not found: {textFile}");
                return 1;
            }
            text = textFile == "-" ? await Console.In.ReadToEndAsync() : await File.ReadAllTextAsync(textFile);
        }
        if (kind == "reply" && string.IsNullOrWhiteSpace(text))
        {
            Console.Error.WriteLine(usage);
            Console.Error.WriteLine("A reply is noted with its text.");
            return 1;
        }

        if (await CampaignIdAsync(client, options) is not { } campaignId)
            return 1;

        var contact = await client.NoteCampaignContactAsync(campaignId, siren, kind, messageKey, text, intent, month);

        if (json)
        {
            Console.WriteLine(SideHubApiClient.Serialize(contact));
            return 0;
        }

        Console.WriteLine($"Noted {kind}{(messageKey is null ? "" : $" of message {Plain(messageKey)}")} for {Plain(siren)}"
            + $"{(Prop(contact, "campaignName") is { } name ? $" in {Plain(name)}" : "")}: {Prop(contact, "state") ?? "-"}.");
        if (kind == "refusal")
            Console.WriteLine("No campaign of the workspace writes to this company any more.");
        return 0;
    }

    /// <summary>
    /// The companies a JSON array (or <c>{ "contacts": [...] }</c>) or a CSV with a header row names, by the field names
    /// <c>siren, company, commune, website, email, phone</c> in any case. A CSV is separated by commas, semicolons or tabs, as
    /// its header row is. Blank lines are skipped; the server checks each company.
    /// </summary>
    /// <exception cref="FormatException">The text is neither, or a CSV header names no <c>siren</c> column.</exception>
    public static CampaignContactsFile ReadContacts(string text)
    {
        text = text.TrimStart('\uFEFF');
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
            return ReadJson(trimmed);
        return ReadCsv(text);
    }

    private static CampaignContactsFile ReadJson(string text)
    {
        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"the file is not valid JSON ({ex.Message})");
        }
        if (root.ValueKind == JsonValueKind.Object && TryGetIgnoreCase(root, "contacts", out var inner))
            root = inner;
        if (root.ValueKind != JsonValueKind.Array)
            throw new FormatException("the JSON must be an array of companies");

        var contacts = new List<CampaignContactRow>();
        var ignored = new SortedSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in root.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object)
                throw new FormatException($"company #{index} is not a JSON object");
            foreach (var property in item.EnumerateObject())
                if (!Fields.Contains(property.Name.Trim().ToLowerInvariant()))
                    ignored.Add(property.Name);

            string? Field(string name) => TryGetIgnoreCase(item, name, out var v) ? v.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => Blank(v.GetString()),
                _ => v.GetRawText()
            } : null;
            var row = new CampaignContactRow(Field("siren"), Field("company"), Field("commune"), Field("website"), Field("email"), Field("phone"));
            if (!IsEmpty(row))
                contacts.Add(row);
        }
        return new CampaignContactsFile(contacts, ignored.ToList());
    }

    private static CampaignContactsFile ReadCsv(string text)
    {
        var firstLine = text.ReplaceLineEndings("\n").Split('\n')[0];
        var separator = new[] { ',', ';', '\t' }.OrderByDescending(c => firstLine.Count(ch => ch == c)).First();
        var records = ParseCsv(text, separator);
        if (records.Count == 0)
            return new CampaignContactsFile([], []);

        var header = records[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        if (!header.Contains("siren"))
            throw new FormatException($"the CSV header row must name the columns {string.Join(", ", Fields)} (no siren column in '{firstLine.Trim()}')");
        var ignored = records[0].Where(h => !Fields.Contains(h.Trim().ToLowerInvariant()) && h.Trim().Length > 0).Select(h => h.Trim()).ToList();

        string? Cell(List<string> record, string name)
        {
            var column = header.IndexOf(name);
            return column < 0 || column >= record.Count ? null : Blank(record[column]);
        }

        var contacts = records.Skip(1)
            .Select(r => new CampaignContactRow(Cell(r, "siren"), Cell(r, "company"), Cell(r, "commune"), Cell(r, "website"), Cell(r, "email"), Cell(r, "phone")))
            .Where(row => !IsEmpty(row))
            .ToList();
        return new CampaignContactsFile(contacts, ignored);
    }

    /// <summary>RFC 4180 records: a field between double quotes may hold the separator, line breaks and <c>""</c>.</summary>
    public static List<List<string>> ParseCsv(string text, char separator)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
                continue;
            }
            if (c == '"' && field.Length == 0) { quoted = true; continue; }
            if (c == separator) { record.Add(field.ToString()); field.Clear(); continue; }
            if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                record.Add(field.ToString());
                field.Clear();
                if (record.Any(f => f.Length > 0)) records.Add(record);
                record = [];
                continue;
            }
            field.Append(c);
        }
        record.Add(field.ToString());
        if (record.Any(f => f.Length > 0)) records.Add(record);
        return records;
    }

    /// <summary>The id <c>--campaign</c> gives, or the campaign of this run; null with the reason on stderr.</summary>
    private static async Task<string?> CampaignIdAsync(SideHubApiClient client, CommandArgs options)
    {
        if (options.Get("--campaign") is { } given)
        {
            if (Guid.TryParse(given, out var id))
                return id.ToString();
            Console.Error.WriteLine($"Error: --campaign takes the id of a campaign (a GUID), not '{Plain(given)}'.");
            return null;
        }
        return await OfRunAsync(client) is { } campaign ? Prop(campaign, "id") : null;
    }

    private static async Task<JsonElement?> OfRunAsync(SideHubApiClient client)
    {
        if (!client.IsRunToken)
        {
            Console.Error.WriteLine("No campaign: pass --campaign <id>. Only a step of one of the campaign's automations finds it on its own.");
            return null;
        }
        try
        {
            return await client.GetCampaignOfRunAsync();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            Console.Error.WriteLine($"The campaign of this run is unknown: {ex.Message.TrimEnd('.')}. Pass --campaign <id>.");
            return null;
        }
    }

    /// <summary>Where the company stands in this campaign (the first one listed when none is this one).</summary>
    private static JsonElement? EntryOf(JsonElement contact, string campaignId)
    {
        var entries = Items(contact, "campaigns");
        return entries.Where(e => string.Equals(Prop(e, "campaignId"), campaignId, StringComparison.OrdinalIgnoreCase))
            .Select(e => (JsonElement?)e).FirstOrDefault() ?? entries.Select(e => (JsonElement?)e).FirstOrDefault();
    }

    private static string? StateOf(JsonElement contact, string campaignId) =>
        EntryOf(contact, campaignId) is { } entry ? Prop(entry, "state") : null;

    private sealed record ImportError(int Index, string? Siren, string Error);

    private static bool IsEmpty(CampaignContactRow row) =>
        row.Siren is null && row.Company is null && row.Commune is null && row.Website is null && row.Email is null
        && row.Phone is null;

    internal static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryGetIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>Text from outside (a company, a reply) on one terminal line: control characters (escape sequences
    /// included) become spaces, so it can never drive the terminal.</summary>
    internal static string Plain(string? value) =>
        value is null ? "" : new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    internal static string Day(string? at) =>
        at is not null && DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";

    internal static List<JsonElement> Items(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().ToList() : [];

    internal static int Int(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    internal static string? Prop(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()
            : null;
}

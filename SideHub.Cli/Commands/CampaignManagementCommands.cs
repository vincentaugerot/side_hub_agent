using System.Globalization;
using System.Text.Json;
using static SideHub.Cli.Commands.CampaignCommands;

namespace SideHub.Cli.Commands;

/// <summary>
/// Creating and running a campaign for the person of the terminal: refused to a run and to a queued task by the API.
/// A secret is never granted from here: what is missing is named, and the campaign stays in preparation.
/// </summary>
public static class CampaignManagementCommands
{
    private static readonly string[] Measures = ["meetings", "replies", "contacted"];
    private static readonly string[] Languages = ["fr", "en"];

    /// <summary>What only a template takes: refused when starting from scratch.</summary>
    private static readonly string[] TemplateOnly = ["--answer", "--agent", "--provider", "--tz", "--lang"];

    public static async Task<int> ListAsync(SideHubApiClient client, string[] args, bool json)
    {
        if (CommandArgs.Parse(args, []) is null)
            return Usage("Usage: sidehub-cli campaign list");
        var campaigns = await client.ListCampaignsAsync();
        if (json)
            return Json(campaigns);
        if (campaigns.GetArrayLength() == 0)
        {
            Console.WriteLine("No campaign in this workspace.");
            return 0;
        }
        Console.WriteLine($"{"ID",-37} {"STATUS",-10} {"ENDS ON",-11} {"RESULT",-20} NAME");
        Console.WriteLine(new string('-', 110));
        foreach (var campaign in campaigns.EnumerateArray())
        {
            var (goal, result) = (campaign.GetProperty("goal"), campaign.GetProperty("result"));
            Console.WriteLine($"{Prop(campaign, "id"),-37} {Prop(campaign, "status"),-10} {Prop(campaign, "endsOn"),-11} "
                + $"{$"{Int(result, "value")}/{Int(goal, "target")} {Prop(goal, "measure")}",-20} {Plain(Prop(campaign, "name"))}"
                + (Prop(campaign, "isDue") == "true" ? " (end date reached: waits for a decision)" : ""));
        }
        return 0;
    }

    public static async Task<int> TemplatesAsync(SideHubApiClient client, string[] args, bool json)
    {
        if (CommandArgs.Parse(args, ["--lang"]) is not { } options || !TryLanguage(options, out var language))
            return Usage("Usage: sidehub-cli campaign templates [--lang fr|en]");
        var templates = await client.ListCampaignTemplatesAsync(language);
        if (json)
            return Json(templates);
        foreach (var (title, name) in new[] { ("Saved by this workspace", "workspace"), ("From SideHub", "sideHub") })
        {
            var items = Items(templates, name);
            if (items.Count == 0)
                continue;
            Console.WriteLine($"{title}:");
            foreach (var template in items)
            {
                Console.WriteLine($"  {Prop(template, "id")}  {Plain(Prop(template, "name"))} "
                    + $"({Aim(template)}, {Prop(template, "durationDays")} days, {Items(template, "automations").Count} automation(s))");
                if (Prop(template, "description") is { } description)
                    Console.WriteLine($"      {Plain(description)}");
            }
        }
        Console.WriteLine();
        Console.WriteLine("Read one before creating from it: sidehub-cli campaign template-get <templateId>");
        return 0;
    }

    public static async Task<int> TemplateGetAsync(SideHubApiClient client, string[] args, bool json)
    {
        const string usage = "Usage: sidehub-cli campaign template-get (<templateId> | --file <path>) [--lang fr|en]";
        if (CommandArgs.Parse(args, ["--file", "--lang"]) is not { } options || !TryLanguage(options, out var language)
            || options.Positional is null == options.Get("--file") is null)
            return Usage(usage);
        if (await ReadTemplateAsync(client, options.Positional, options.Get("--file"), language) is not { } read)
            return 1;
        if (json)
            return Json(read.Template);

        var summary = read.Template.GetProperty("summary");
        Console.WriteLine($"Template:    {Plain(Prop(summary, "name"))}");
        if (Prop(summary, "description") is { } about)
            Console.WriteLine($"             {Plain(about)}");
        Console.WriteLine($"Aim:         {Aim(summary)} in {Prop(summary, "durationDays")} days (--target, --ends-on)");
        var questions = Items(read.Template, "questions");
        if (questions.Count > 0)
            Console.WriteLine("Questions (--answer name=value):");
        foreach (var question in questions)
        {
            var kind = Prop(question, "default") is { Length: > 0 } preset ? $"default {Plain(preset)}"
                : Prop(question, "required") == "true" ? "required" : "optional";
            Console.WriteLine($"  {Prop(question, "name")} ({Prop(question, "type")}, {kind}): {Plain(Prop(question, "label"))}"
                + (Items(question, "options") is { Count: > 0 } choices ? $" [{string.Join(", ", choices.Select(c => Plain(c.ToString())))}]" : ""));
            if (Prop(question, "description") is { } description)
                Console.WriteLine($"      {Plain(description)}");
        }
        var automations = Items(read.Template, "automations");
        if (automations.Count > 0)
            Console.WriteLine("Automations it installs:");
        foreach (var automation in automations)
            Console.WriteLine($"  {Plain(Prop(automation, "name"))}: {LaunchOf(automation)}");
        PrintRequirements(read.Template);
        if (Prop(read.Template, "refusal") is { } refusal)
            Console.WriteLine($"The user cannot create from it: {Plain(refusal)}");
        return 0;
    }

    /// <summary>
    /// From scratch, or from a template read first: everything it lacks (answers, time zone, agent) is said at once and
    /// nothing is created. A campaign that lacks nothing runs at once.
    /// </summary>
    public static async Task<int> CreateAsync(SideHubApiClient client, string[] args, bool json)
    {
        const string usage = "Usage: sidehub-cli campaign create --name \"...\" --target <n> --ends-on yyyy-MM-dd [--measure meetings|replies|contacted] [--description \"...\"]\n"
            + "       sidehub-cli campaign create (--template <templateId> | --file <path>) [--name \"...\"] [--answer question=value]* [--target <n>]\n"
            + "         [--ends-on yyyy-MM-dd] [--agent <id>] [--provider <cli>] [--tz <IANA zone>] [--lang fr|en]";
        if (CommandArgs.Parse(args, ["--name", "--description", "--measure", "--target", "--ends-on", "--template", "--file", .. TemplateOnly]) is not { } options
            || options.Positional is not null || !TryTarget(options, out var target) || !TryDay(options, "--ends-on", out var endsOn)
            || !TryMeasure(options, out var measure) || !TryLanguage(options, out var language))
            return Usage(usage);
        var (templateId, file) = (options.Get("--template"), options.Get("--file"));

        if (templateId is null && file is null)
        {
            if (TemplateOnly.FirstOrDefault(flag => options.Get(flag) is not null) is { } wrong)
                return Usage($"Error: {wrong} goes with --template or --file.\n{usage}");
            if (Blank(options.Get("--name")) is not { } name || target is null || endsOn is null)
                return Usage($"Error: a campaign from scratch takes --name, --target and --ends-on.\n{usage}");
            return Created(await client.CreateCampaignAsync(new
            {
                name, description = options.Get("--description"), type = "acquisition",
                goal = new { measure = measure ?? "meetings", target }, endsOn,
            }), null, json);
        }

        if (templateId is not null && file is not null)
            return Usage(usage);
        if (new[] { "--measure", "--description" }.FirstOrDefault(flag => options.Get(flag) is not null) is { } fixedByTemplate)
            return Usage($"Error: {fixedByTemplate} comes from the template: change it afterwards with campaign update.");
        var answers = new Dictionary<string, string>();
        foreach (var answer in options.GetAll("--answer"))
        {
            var equals = answer.IndexOf('=');
            if (equals <= 0)
                return Usage($"Error: --answer expects question=value (got '{Plain(answer)}').");
            answers[answer[..equals].Trim()] = answer[(equals + 1)..];
        }
        if (await ReadTemplateAsync(client, templateId, file, language) is not { } read)
            return 1;

        var template = read.Template;
        var problems = new List<string>();
        if (Prop(template, "refusal") is { } refusal)
            problems.Add(Plain(refusal));
        var questions = Items(template, "questions");
        problems.AddRange(answers.Keys.Where(k => questions.All(q => Prop(q, "name") != k)).Select(k => $"'{Plain(k)}' is not a question of this template."));
        problems.AddRange(questions
            .Where(q => Prop(q, "required") == "true" && Blank(Prop(q, "default")) is null && Blank(answers.GetValueOrDefault(Prop(q, "name") ?? "")) is null)
            .Select(q => $"--answer {Prop(q, "name")}=... is required: {Plain(Prop(q, "label"))}. {Plain(Prop(q, "description"))}".TrimEnd()));
        var automations = Items(template, "automations");
        var agentId = options.Get("--agent") ?? client.DefaultAgentId;
        if (automations.Count > 0 && agentId is null)
            problems.Add("--agent <id> is required: its automations run on an agent.");
        // Read in UTC without a word, a morning schedule would run at the wrong hour
        if (options.Get("--tz") is null && automations.Any(a => Prop(a, "schedule") is not null))
            problems.Add("--tz <IANA zone> is required: its automations run on a schedule, read in the user's time zone (Europe/Paris, UTC...).");
        if (problems.Count > 0)
        {
            Console.Error.WriteLine("Nothing was created. What is missing:");
            foreach (var problem in problems)
                Console.Error.WriteLine($"  - {problem}");
            return 1;
        }

        var summary = template.GetProperty("summary");
        var campaign = await client.CreateCampaignFromTemplateAsync(new
        {
            template = read.Reference,
            language,
            name = Blank(options.Get("--name")) ?? Prop(summary, "name"),
            target,
            endsOn = endsOn ?? DateTime.Today.AddDays(Math.Max(1, Int(summary, "durationDays"))).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            answers,
            agentId = automations.Count > 0 ? agentId : null,
            provider = options.Get("--provider"),
            timeZone = options.Get("--tz"),
        });
        return Created(campaign, template, json);
    }

    public static async Task<int> UpdateAsync(SideHubApiClient client, string[] args, bool json)
    {
        const string usage = "Usage: sidehub-cli campaign update --campaign <id> [--name \"...\"] [--description \"...\"] [--measure meetings|replies|contacted] "
            + "[--target <n>] [--ends-on yyyy-MM-dd] [--daily-cap <n>]";
        if (CommandArgs.Parse(args, ["--campaign", "--name", "--description", "--measure", "--target", "--ends-on", "--daily-cap"]) is not { } options
            || !TryTarget(options, out var target) || !TryDay(options, "--ends-on", out var endsOn) || !TryMeasure(options, out var measure)
            || !TryNumber(options, "--daily-cap", out var dailySendCap) || !TryCampaign(options, options.Positional, out var campaignId))
            return Usage(usage);
        if (options.Options.All(o => o.Flag == "--campaign"))
            return Usage($"{usage}\nNothing to change.");

        object? goal = null;
        if (measure is not null || target is not null)
        {
            // The API takes the aim whole: what is not given stays as it is
            var current = (await client.GetCampaignAsync(campaignId)).GetProperty("goal");
            goal = new { measure = measure ?? Prop(current, "measure"), target = target ?? Int(current, "target") };
        }
        var campaign = await client.UpdateCampaignAsync(campaignId, new
        {
            name = options.Get("--name"), description = options.Get("--description"), goal, endsOn, dailySendCap,
        });
        return Changed(campaign, "Updated", json);
    }

    /// <param name="action">start, pause or resume.</param>
    public static async Task<int> ChangeAsync(SideHubApiClient client, string[] args, bool json, string action)
    {
        if (CommandArgs.Parse(args, ["--campaign"]) is not { } options || !TryCampaign(options, options.Positional, out var campaignId))
            return Usage($"Usage: sidehub-cli campaign {action} --campaign <id>");
        return Changed(await client.ChangeCampaignAsync(campaignId, action),
            action switch { "start" => "Started", "pause" => "Paused", _ => "Resumed" }, json);
    }

    public static async Task<int> AttachAsync(SideHubApiClient client, string[] args, bool json, bool attach)
    {
        if (CommandArgs.Parse(args, ["--campaign"]) is not { } options || !Guid.TryParse(options.Positional, out var automationId)
            || !TryCampaign(options, null, out var campaignId))
            return Usage($"Usage: sidehub-cli campaign {(attach ? "attach" : "detach")} <automationId> --campaign <id>");
        return Changed(attach
                ? await client.AttachCampaignAutomationAsync(campaignId, automationId.ToString())
                : await client.DetachCampaignAutomationAsync(campaignId, automationId.ToString()),
            attach ? "Attached to" : "Detached from", json);
    }

    /// <summary>A template and how the API names it: an id that is a GUID is one the workspace saved, any other is SideHub's.</summary>
    private static async Task<(JsonElement Template, object Reference)?> ReadTemplateAsync(
        SideHubApiClient client, string? id, string? file, string language)
    {
        if (file is not null)
        {
            if (!File.Exists(file))
            {
                Console.Error.WriteLine($"Error: file not found: {file}");
                return null;
            }
            var document = await File.ReadAllTextAsync(file);
            return (await client.ReadCampaignTemplateFileAsync(document), new { source = "document", document });
        }
        var source = Guid.TryParse(id, out _) ? "workspace" : "sidehub";
        return (await client.ReadCampaignTemplateAsync(source, id!, language), new { source, id });
    }

    private static int Created(JsonElement campaign, JsonElement? template, bool json)
    {
        if (json)
            return Json(campaign);
        Console.WriteLine("Created:");
        Print(campaign);
        var id = Prop(campaign, "id");
        if (Prop(campaign, "status") == "preparing")
        {
            if (template is { } read)
                PrintRequirements(read);
            Console.WriteLine("It stays in preparation: nothing launches. The user provides what is missing on the page of each automation in SideHub "
                + $"(a secret is never granted from here), then: sidehub-cli campaign start --campaign {id}");
        }
        else
        {
            Console.WriteLine("Nothing is missing: it runs from now on, no campaign start needed.");
        }
        Console.WriteLine($"Add companies: sidehub-cli contact add <siren> --company \"...\" --campaign {id}");
        return 0;
    }

    private static int Changed(JsonElement campaign, string what, bool json)
    {
        if (json)
            return Json(campaign);
        Console.WriteLine($"{what}:");
        Print(campaign);
        return 0;
    }

    private static void PrintRequirements(JsonElement template)
    {
        foreach (var secret in Items(template, "secrets"))
            Console.WriteLine($"Needs the secret {Plain(Prop(secret, "name"))}: {(Prop(secret, "exists") == "true"
                ? "the workspace has it, the user grants it in SideHub" : "the workspace does not have it, the user adds it in SideHub")}");
        foreach (var server in Items(template, "mcpServers"))
            Console.WriteLine($"Needs the MCP server {Plain(Prop(server, "name"))}: {(Prop(server, "exists") == "true"
                ? "the workspace has it" : "the workspace does not have it")}");
    }

    private static string Aim(JsonElement summary) =>
        summary.TryGetProperty("goal", out var goal) ? $"{Int(goal, "target")} {Prop(goal, "measure")}" : "-";

    private static string LaunchOf(JsonElement automation) =>
        automation.TryGetProperty("schedule", out var schedule) && schedule.ValueKind == JsonValueKind.Object
            ? Plain(Prop(schedule, "label") ?? Prop(schedule, "cron"))
            : Prop(automation, "afterName") is { } after ? $"after {Plain(after)}" : "by hand";

    private static bool TryCampaign(CommandArgs options, string? positional, out string campaignId)
    {
        var found = Guid.TryParse(options.Get("--campaign") ?? positional, out var id);
        campaignId = id.ToString();
        return found;
    }

    private static bool TryLanguage(CommandArgs options, out string language)
    {
        language = options.Get("--lang")?.ToLowerInvariant() ?? "en";
        return Languages.Contains(language);
    }

    private static bool TryMeasure(CommandArgs options, out string? measure)
    {
        measure = options.Get("--measure")?.ToLowerInvariant();
        return measure is null || Measures.Contains(measure);
    }

    private static bool TryTarget(CommandArgs options, out int? target) => TryNumber(options, "--target", out target);

    private static bool TryNumber(CommandArgs options, string flag, out int? number)
    {
        number = int.TryParse(options.Get(flag), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
        return number is not null || options.Get(flag) is null;
    }

    /// <summary>A day written yyyy-MM-dd, kept as given; null when the option is absent.</summary>
    internal static bool TryDay(CommandArgs options, string flag, out string? day)
    {
        day = options.Get(flag);
        return day is null || DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    internal static int Usage(string text)
    {
        Console.Error.WriteLine(text);
        return 1;
    }

    internal static int Json(JsonElement value)
    {
        Console.WriteLine(SideHubApiClient.Serialize(value));
        return 0;
    }
}

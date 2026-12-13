namespace SideHub.Cli.Commands;

/// <summary>
/// The arguments of one command, read once from left to right. What follows an option that takes a value is that value,
/// whatever it starts with: a page that opens on a front matter (<c>---</c>) or a SQL comment (<c>--</c>) is never read
/// as an option, nor a title as the id of the item. <c>--option=value</c> is accepted too.
/// </summary>
public sealed class CommandArgs
{
    private readonly List<(string Flag, string Value)> _options = [];
    private readonly HashSet<string> _switches = [];

    /// <summary>The options that carry a value, in the order they were written.</summary>
    public IReadOnlyList<(string Flag, string Value)> Options => _options;

    /// <summary>First argument that is neither an option nor the value of one.</summary>
    public string? Positional { get; private set; }

    public string? Get(string flag) => GetAll(flag).FirstOrDefault();

    public IEnumerable<string> GetAll(string flag) => _options.Where(o => o.Flag == flag).Select(o => o.Value);

    public bool Has(string flag) => _switches.Contains(flag);

    /// <summary>Null when an option is neither in <paramref name="valued"/> nor in <paramref name="switches"/>
    /// (<c>--json</c> is always known): the error is then written on stderr.</summary>
    public static CommandArgs? Parse(string[] args, string[] valued, params string[] switches)
    {
        var parsed = new CommandArgs();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                parsed.Positional ??= arg;
                continue;
            }
            if (valued.Contains(arg))
            {
                if (i + 1 < args.Length) parsed._options.Add((arg, args[++i]));
                continue;
            }
            if (arg == "--json" || switches.Contains(arg))
            {
                parsed._switches.Add(arg);
                continue;
            }

            var equals = arg.IndexOf('=');
            var flag = equals < 0 ? arg : arg[..equals];
            if (equals < 0 || !valued.Contains(flag))
            {
                Console.Error.WriteLine($"Error: unknown flag '{flag}'");
                return null;
            }
            parsed._options.Add((flag, arg[(equals + 1)..]));
        }
        return parsed;
    }
}

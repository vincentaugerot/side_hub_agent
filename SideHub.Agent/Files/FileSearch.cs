using System.Text;
using System.Text.RegularExpressions;

namespace SideHub.Agent.Files;

/// <summary>A place found by a search of the explorer.</summary>
/// <param name="Path">From the repository's top folder, with <c>/</c>.</param>
/// <param name="Line">From 1; null for « Aller au fichier », which finds files.</param>
/// <param name="Column">From 1, in characters (not bytes), where the match starts.</param>
/// <param name="Preview">The line, trimmed and cut around the match, the workspace's secrets masked.</param>
public sealed record SearchResult(string Path, int? Line, int? Column, string? Preview);

/// <summary>What a search found, or why it could not run (<see cref="Error"/>).</summary>
public sealed record SearchListing(IReadOnlyList<SearchResult>? Results, bool Truncated, string? Error);

/// <summary>
/// The navigation of the code explorer by search (side_hub docs/plans/2026-12-10-explorateur-de-code-design.md, lot 3),
/// in every language and with nothing to install, as GitHub navigates code: « Aller au fichier » over the files git
/// knows (<c>git ls-files</c>, tracked and untracked but not ignored), a text over their content (<c>git grep</c>), the
/// references of a symbol (<c>git grep -w</c>), and its probable definitions: those references whose line declares it,
/// by patterns per family of languages. Read only, plain .NET and git, no shell: the same code on Linux, macOS and
/// Windows. Never inside <c>.git</c> (git reads its objects, never shows them as files); a line of a file that may hold
/// secrets (<see cref="FileExplorer.IsSensitive"/>) is never shown, the file itself is found by its name.
/// </summary>
public static class FileSearch
{
    public const string Files = "files";
    public const string Text = "text";
    public const string Definition = "definition";
    public const string References = "references";

    public const int MaxResults = 200;
    public const int MaxQueryLength = 200;
    /// <summary>The lines read for the definitions of a common symbol, past which the search stops (cut).</summary>
    public const int MaxScannedLines = 20_000;
    public const int MaxPreviewChars = 200;

    /// <summary>The kind is unknown, the query empty or too long, or not a symbol for a definition or references.</summary>
    public const string InvalidQuery = "invalid-query";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>A name as code declares it: letters, digits, <c>_</c>, <c>$</c> (PHP, JS), <c>-</c> inside (CSS).</summary>
    private static readonly Regex Symbol = new(@"^[\p{L}_$][\p{L}\p{N}_$-]*$", RegexOptions.CultureInvariant);

    public static bool IsKind(string? kind) => kind is Files or Text or Definition or References;

    /// <summary>
    /// Searches the repository whose top folder is <paramref name="root"/>. <paramref name="fromPath"/>: the file the
    /// search starts from, whose language puts its own definitions first. <paramref name="mask"/> masks the workspace's
    /// secrets in the lines shown.
    /// </summary>
    public static async Task<SearchListing> SearchAsync(
        string root, string kind, string? query, string? fromPath, Func<string, string>? mask, CancellationToken ct)
    {
        var text = query?.Trim() ?? string.Empty;
        if (!IsKind(kind) || text.Length == 0 || text.Length > MaxQueryLength || text.Contains('\0') || text.Contains('\n'))
            return new(null, false, InvalidQuery);
        if (kind is Definition or References && !Symbol.IsMatch(text))
            return new(null, false, InvalidQuery);
        return kind switch
        {
            Files => await FindFilesAsync(root, text, ct),
            Text => await GrepAsync(root, text, word: false, mask, keep: null, ct),
            References => await GrepAsync(root, text, word: true, mask, keep: null, ct),
            _ => await FindDefinitionsAsync(root, text, fromPath, mask, ct),
        };
    }

    // --- « Aller au fichier » ---

    private static async Task<SearchListing> FindFilesAsync(string root, string query, CancellationToken ct)
    {
        var result = await GitCommand.RunAsync(root, Timeout,
            ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--deduplicate"], ct: ct);
        if (result is not { Succeeded: true })
            return new(null, false, FileChanges.GitFailed);
        var scored = new List<(string Path, int Score)>();
        foreach (var path in result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (FuzzyScore(path, query) is { } score)
                scored.Add((path, score));
        var results = scored
            .OrderByDescending(s => s.Score).ThenBy(s => s.Path.Length).ThenBy(s => s.Path, StringComparer.Ordinal)
            .Take(MaxResults)
            .Select(s => new SearchResult(s.Path, null, null, null))
            .ToList();
        return new(results, scored.Count > MaxResults, null);
    }

    /// <summary>
    /// How well <paramref name="path"/> answers <paramref name="query"/> as « Aller au fichier » reads it, case
    /// ignored, spaces left out; null when it does not. The file's name counts first (a query with a <c>/</c> reads the
    /// whole path), then whole words, then letters in order (« cfe » finds cmux-file-explorer).
    /// </summary>
    public static int? FuzzyScore(string path, string query)
    {
        var q = string.Concat(query.Where(c => !char.IsWhiteSpace(c))).Replace('\\', '/').ToLowerInvariant();
        if (q.Length == 0)
            return null;
        var slash = path.LastIndexOf('/');
        if (!q.Contains('/') && Match(path[(slash + 1)..], q) is { } inName)
            return 100_000 + inName;
        return Match(path, q);
    }

    /// <summary>The score of <paramref name="q"/> (lower case) in <paramref name="text"/>; null when its letters are not all there in order.</summary>
    private static int? Match(string text, string q)
    {
        var lower = text.ToLowerInvariant();
        var at = lower.IndexOf(q, StringComparison.Ordinal);
        if (at >= 0)
        {
            // « app.ts » for « app », before « app-shell.ts »
            var whole = at == 0 && (lower.Length == q.Length || lower[q.Length] == '.') ? 3_000 : 0;
            return 10_000 + whole + (at == 0 ? 2_000 : IsWordStart(text, at) ? 1_000 : 0) + q.Length * 10;
        }
        var score = 0;
        var previous = -2;
        var from = 0;
        foreach (var c in q)
        {
            // The letter right after the previous one, else one that starts a word (« cfe »: cmux-file-explorer), else the next
            var i = from < lower.Length && lower[from] == c && previous >= 0 ? from : NextWordStart(text, lower, c, from);
            if (i < 0)
                i = lower.IndexOf(c, from);
            if (i < 0)
                return null;
            score += 1 + (i == previous + 1 ? 5 : 0) + (IsWordStart(text, i) ? 8 : 0);
            previous = i;
            from = i + 1;
        }
        return score;
    }

    private static int NextWordStart(string text, string lower, char c, int from)
    {
        for (var i = lower.IndexOf(c, from); i >= 0; i = lower.IndexOf(c, i + 1))
            if (IsWordStart(text, i))
                return i;
        return -1;
    }

    private static bool IsWordStart(string text, int i) =>
        i == 0 || text[i - 1] is '/' or '.' or '_' or '-' or ' ' || (char.IsUpper(text[i]) && char.IsLower(text[i - 1]));

    // --- Text, references, definitions ---

    /// <summary>
    /// <c>git grep</c> over the tracked files and the untracked ones git does not ignore, read as it comes and stopped
    /// past what is kept: a text case ignored when it has no capital (as ripgrep does), a symbol as a whole word with
    /// its case. <paramref name="keep"/>: which lines count (the declarations of a symbol), all when null.
    /// </summary>
    private static async Task<SearchListing> GrepAsync(
        string root, string query, bool word, Func<string, string>? mask, Func<string, string, bool>? keep, CancellationToken ct,
        int limit = MaxResults)
    {
        List<string> args = ["grep", "-z", "-n", "--column", "-I", "--no-color", "--full-name", "--untracked", "-F"];
        if (word)
            args.Add("-w");
        else if (!query.Any(char.IsUpper))
            args.Add("-i");
        args.AddRange(["-e", query, "--"]);

        var results = new List<SearchResult>();
        var truncated = false;
        var scanned = 0;
        var exit = await GitCommand.ReadLinesAsync(root, Timeout, args, line =>
        {
            if (keep is not null && ++scanned > MaxScannedLines)
            {
                truncated = true;
                return false;
            }
            if (Parse(line) is not { } hit || FileExplorer.IsSensitive(hit.Path[(hit.Path.LastIndexOf('/') + 1)..]))
                return true;
            if (keep is not null && !keep(hit.Path, hit.Text))
                return true;
            if (results.Count == limit)
            {
                truncated = true;
                return false;
            }
            results.Add(new SearchResult(hit.Path, hit.Line, hit.Column, Preview(hit.Text, hit.Column, mask)));
            return true;
        }, ct);
        // 1: nothing found; -1: stopped once enough was found
        return exit is 0 or 1 or -1 ? new(results, truncated, null) : new(null, false, FileChanges.GitFailed);
    }

    private sealed record Hit(string Path, int Line, int Column, string Text);

    /// <summary>A line of <c>git grep -z -n --column</c>: <c>path\0line\0column\0text</c>, the column in bytes.</summary>
    private static Hit? Parse(string line)
    {
        var parts = line.Split('\0', 4);
        if (parts.Length < 4 || parts[0].Length == 0 || !int.TryParse(parts[1], out var number) || !int.TryParse(parts[2], out var bytes))
            return null;
        var text = parts[3].TrimEnd('\r');
        return new Hit(parts[0], number, CharColumn(text, bytes), text);
    }

    /// <summary>The column in characters of the byte at <paramref name="byteColumn"/> (both from 1) of a UTF-8 line.</summary>
    public static int CharColumn(string text, int byteColumn)
    {
        var bytes = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (bytes >= byteColumn - 1)
                return i + 1;
            var pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length;
            bytes += Encoding.UTF8.GetByteCount(text.AsSpan(i, pair ? 2 : 1));
            if (pair)
                i++;
        }
        return text.Length + 1;
    }

    /// <summary>The line as the results show it: masked first (a secret is never cut in half), trimmed, cut around the match.</summary>
    public static string Preview(string text, int column, Func<string, string>? mask)
    {
        var masked = mask is null ? text : mask(text);
        var start = masked.Length - masked.TrimStart().Length;
        var line = masked.Trim();
        if (line.Length <= MaxPreviewChars)
            return line;
        var from = Math.Clamp(column - 1 - start - 60, 0, line.Length - MaxPreviewChars);
        return (from > 0 ? "…" : "") + line.Substring(from, MaxPreviewChars) + (from + MaxPreviewChars < line.Length ? "…" : "");
    }

    private static async Task<SearchListing> FindDefinitionsAsync(
        string root, string symbol, string? fromPath, Func<string, string>? mask, CancellationToken ct)
    {
        var patterns = new Dictionary<LanguageFamily, Regex>();
        bool Declares(string path, string text)
        {
            if (FamilyOf(path) is not { } family)
                return false;
            if (!patterns.TryGetValue(family, out var regex))
                patterns[family] = regex = DeclarationPattern(family, symbol);
            try
            {
                return !IsComment(text, family) && regex.IsMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
        // All the definitions are read, so that those of the file's own language come first
        var listing = await GrepAsync(root, symbol, word: true, mask, Declares, ct, limit: MaxResults * 5);
        if (listing.Results is not { } results)
            return listing;
        var own = fromPath is null ? null : FamilyOf(fromPath);
        var sorted = results
            .OrderBy(r => own is not null && FamilyOf(r.Path) == own ? 0 : 1)
            .ToList();
        return new(sorted.Take(MaxResults).ToList(), listing.Truncated || sorted.Count > MaxResults, null);
    }

    // --- Declarations, by family of languages ---

    public enum LanguageFamily { CLike, Script, Python, Ruby, Style, Shell }

    private static readonly Dictionary<string, LanguageFamily> Families = new(StringComparer.OrdinalIgnoreCase)
    {
        // A type, then the name: C#, Java, Kotlin, Dart, Swift, C, C++, Go, Rust, PHP...
        [".cs"] = LanguageFamily.CLike, [".java"] = LanguageFamily.CLike, [".kt"] = LanguageFamily.CLike, [".kts"] = LanguageFamily.CLike,
        [".scala"] = LanguageFamily.CLike, [".groovy"] = LanguageFamily.CLike, [".dart"] = LanguageFamily.CLike, [".swift"] = LanguageFamily.CLike,
        [".c"] = LanguageFamily.CLike, [".h"] = LanguageFamily.CLike, [".cc"] = LanguageFamily.CLike, [".cpp"] = LanguageFamily.CLike,
        [".cxx"] = LanguageFamily.CLike, [".hpp"] = LanguageFamily.CLike, [".hh"] = LanguageFamily.CLike, [".m"] = LanguageFamily.CLike,
        [".mm"] = LanguageFamily.CLike, [".go"] = LanguageFamily.CLike, [".rs"] = LanguageFamily.CLike, [".php"] = LanguageFamily.CLike,
        // The name, then its type: TypeScript, JavaScript
        [".ts"] = LanguageFamily.Script, [".tsx"] = LanguageFamily.Script, [".mts"] = LanguageFamily.Script, [".cts"] = LanguageFamily.Script,
        [".js"] = LanguageFamily.Script, [".jsx"] = LanguageFamily.Script, [".mjs"] = LanguageFamily.Script, [".cjs"] = LanguageFamily.Script,
        [".vue"] = LanguageFamily.Script, [".svelte"] = LanguageFamily.Script,
        [".py"] = LanguageFamily.Python, [".pyi"] = LanguageFamily.Python,
        [".rb"] = LanguageFamily.Ruby,
        [".css"] = LanguageFamily.Style, [".scss"] = LanguageFamily.Style, [".sass"] = LanguageFamily.Style, [".less"] = LanguageFamily.Style,
        [".sh"] = LanguageFamily.Shell, [".bash"] = LanguageFamily.Shell, [".zsh"] = LanguageFamily.Shell,
    };

    /// <summary>The family of a file's language, by its extension; null for a file that declares nothing (text, data).</summary>
    public static LanguageFamily? FamilyOf(string path) =>
        Families.TryGetValue(Path.GetExtension(path), out var family) ? family : null;

    /// <summary>A comment line, which declares nothing.</summary>
    public static bool IsComment(string text, LanguageFamily family)
    {
        var line = text.TrimStart();
        if (line.StartsWith('#'))
            return family is LanguageFamily.Python or LanguageFamily.Ruby or LanguageFamily.Shell;
        return line.StartsWith("//") || line.StartsWith("/*") || line.StartsWith("* ") || line == "*" || line.StartsWith("<!--");
    }

    // Words after which a name is used, not declared: « return Foo(», « new Foo(», « await foo(»...
    private const string NotADeclaration =
        @"(?<!\b(?:return|new|await|throw|else|yield|case|in|of|typeof|sizeof|nameof|is|as|delete|echo|print|go|defer|not|and|or|using|import|from|goto)\s+)";
    // Words that declare the name after them, in every family that has code
    private const string Keywords =
        @"\b(?:class|interface|struct|enum|record|trait|type|typealias|typedef|namespace|module|object|protocol|extension|mixin|"
        + @"def|fn|func|function\*?|fun|sub|let|const|var|val|final|static|mod|macro|union|delegate)\s+(?:self\.)?";
    // A type before the name (with generics, arrays, pointers, nullables) and modifiers
    private const string TypedMember = @"^\s*(?:[\w<>\[\],.?*&:@]+\s+)+";
    // Decorators before a member: @Input() name, @HostListener('click') onClick(
    private const string ScriptStart = @"^\s*(?:@[\w.]+(?:\([^)]*\))?\s+)*";
    private const string ScriptModifiers =
        @"(?:(?:public|private|protected|static|readonly|async|override|abstract|declare|export|default|get|set|accessor)\s+)";

    /// <summary>The lines that declare <paramref name="symbol"/> in a family of languages: a type, a function, a
    /// method, a field or a variable of that name. A probable definition, as GitHub finds one without a compiler.</summary>
    public static Regex DeclarationPattern(LanguageFamily family, string symbol)
    {
        var s = Regex.Escape(symbol);
        // \b fails before $ or after -: the name is bounded by what is not part of a name
        var name = $@"(?<![\w$-]){s}(?![\w$-])";
        // After a sigil ($name, @name, --name): only its end is bounded
        var afterSigil = $@"{s}(?![\w$-])";
        var keyword = Keywords + name;
        string[] patterns = family switch
        {
            LanguageFamily.CLike =>
            [
                keyword,
                $@"\bfunc\s*\([^)]*\)\s*{name}",                                    // Go: a method
                $@"\bmacro_rules!\s*{name}",
                $@"#define\s+{name}",
                $@"{TypedMember}{NotADeclaration}{name}\s*(?:<[^>()]*>)?\s*\(",     // a method: Type Name(
                $@"{TypedMember}{NotADeclaration}{name}\s*(?:[;={{]|=>|$)",         // a field, a property: Type Name {{ / ; / =
                $@"\b(?:public|private|protected|var)\s+(?:static\s+)?\${s}(?![\w$])", // PHP: a property
            ],
            LanguageFamily.Script =>
            [
                keyword,
                $@"{ScriptStart}{ScriptModifiers}+{name}\s*[?!]?\s*[:=(<]",           // a member with a modifier
                $@"{ScriptStart}{name}\s*[?!]?\s*:",                                   // a field or a key with its type
                $@"{ScriptStart}{name}\s*=(?![=>])",                                   // a field
                $@"{ScriptStart}(?:async\s+)?\*?{name}\s*(?:<[^>]*>)?\s*\([^;]*\)\s*(?::\s*[^;{{]+)?\{{\s*$", // a method
            ],
            LanguageFamily.Python =>
            [
                keyword,
                $@"^{name}\s*(?::[^=]*)?=(?!=)",                                     // a variable of the module
                $@"^\s+self\.{name}\s*(?::[^=]*)?=(?!=)",                            // an attribute set in __init__
            ],
            LanguageFamily.Ruby =>
            [
                keyword,
                $@"\battr_(?:reader|writer|accessor)\b.*:{name}",
                $@"^\s*{name}\s*=(?!=)",
            ],
            LanguageFamily.Style =>
            [
                $@"^\s*[.#]{name}[^;]*$",                                            // a class or an id: .name {{
                $@"^\s*[$@]{afterSigil}\s*:",                                              // a variable: $name: / @name:
                $@"^\s*--{afterSigil}\s*:",                                                // a custom property
                $@"@(?:mixin|function)\s+{name}",
            ],
            _ =>
            [
                $@"^\s*(?:function\s+)?{name}\s*\(\s*\)",                            // a shell function
                $@"^\s*(?:export\s+|local\s+|readonly\s+)?{name}=",
            ],
        };
        return new Regex(string.Join('|', patterns.Select(p => $"(?:{p})")), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    }
}

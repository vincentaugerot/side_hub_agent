namespace SideHub.Agent.Files;

/// <summary>
/// What git says of the paths below a folder, for the badges of the explorer's tree: one
/// <c>git status --porcelain=v1 -z --ignored=traditional --untracked-files=normal</c> bounded to the folder being
/// listed, so that opening a folder of a large repository stays quick. An untracked or ignored folder comes as a whole
/// (<c>?? new/</c>, <c>!! node_modules/</c>): everything below it is so too, without git walking it.
/// Paths are relative to the repository's top folder, which is the root of a place.
/// </summary>
public sealed class GitStatus
{
    public const string Modified = "modified";
    public const string Added = "added";
    public const string Deleted = "deleted";
    public const string Renamed = "renamed";
    public const string Untracked = "untracked";
    public const string Conflict = "conflict";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly HashSet<string> ConflictCodes = ["DD", "AU", "UD", "UA", "DU", "AA", "UU"];

    /// <param name="Status">One of the constants above; for a folder, <see cref="Modified"/> when it holds a change.</param>
    public sealed record State(string? Status, bool Ignored);

    // Files by path; folders that git reports as a whole (untracked or ignored), without their trailing slash
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _wholeFolders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ignored = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changedFolders = new(StringComparer.Ordinal);

    private GitStatus() { }

    /// <summary>Reads the status below <paramref name="folder"/> ("" for the root); null when git did not answer.</summary>
    public static async Task<GitStatus?> ReadAsync(string root, string folder, CancellationToken ct)
    {
        // :(literal): a folder named with * or ? is not a pattern
        var pathspec = folder.Length == 0 ? "." : ":(literal)" + folder;
        var result = await GitCommand.RunAsync(root, Timeout,
            ["--no-optional-locks", "status", "--porcelain=v1", "-z", "--ignored=traditional", "--untracked-files=normal", "--", pathspec], ct: ct);
        return result is { Succeeded: true } ? Parse(result.Output) : null;
    }

    /// <summary>The output of <c>git status --porcelain=v1 -z</c>, with <c>--ignored</c>.</summary>
    public static GitStatus Parse(string output)
    {
        var status = new GitStatus();
        var records = output.Split('\0');
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 4 || record[2] != ' ')
                continue;
            var code = record[..2];
            var path = record[3..];
            // A rename or a copy names where it came from in the next record
            if (code[0] is 'R' or 'C')
                i++;
            status.Add(code, path);
        }
        return status;
    }

    private void Add(string code, string path)
    {
        var folder = path.EndsWith('/');
        var trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0)
            return;
        if (code == "!!")
        {
            if (folder)
                _wholeFolders[trimmed] = code;
            else
                _ignored.Add(trimmed);
            return;
        }
        var meaning = Meaning(code);
        if (folder)
            _wholeFolders[trimmed] = code;
        else
            _files[trimmed] = meaning;
        // Every folder above a change holds it
        for (var slash = trimmed.LastIndexOf('/'); slash > 0; slash = trimmed.LastIndexOf('/', slash - 1))
            _changedFolders.Add(trimmed[..slash]);
    }

    /// <summary>What a porcelain code (<c>XY</c>) means for the explorer, ignored aside.</summary>
    internal static string Meaning(string code)
    {
        if (code == "??")
            return Untracked;
        if (ConflictCodes.Contains(code))
            return Conflict;
        if (code[0] == 'R' || code[1] == 'R')
            return Renamed;
        if (code[0] == 'D' || code[1] == 'D')
            return Deleted;
        if (code[0] == 'A')
            return Added;
        return Modified;
    }

    /// <summary>What the entry at <paramref name="path"/> (relative to the root) is for git.</summary>
    public State Of(string path, bool isFolder)
    {
        // Inside (or equal to) a folder git reports as a whole: untracked or ignored, like it
        for (var prefix = path; prefix.Length > 0; prefix = prefix[..Math.Max(prefix.LastIndexOf('/'), 0)])
        {
            if (_wholeFolders.TryGetValue(prefix, out var whole))
                return whole == "!!" ? new State(null, true) : new State(Untracked, false);
        }
        if (isFolder)
            return new State(_changedFolders.Contains(path) ? Modified : null, false);
        if (_ignored.Contains(path))
            return new State(null, true);
        return new State(_files.GetValueOrDefault(path), false);
    }
}

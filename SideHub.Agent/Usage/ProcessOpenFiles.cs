namespace SideHub.Agent.Usage;

/// <summary>
/// Files a process and its descendants hold open for writing, read from <c>/proc</c> (Linux only). The CLI wrappers
/// <c>exec</c> the npm launcher, which runs the real binary as a child: the file is usually held by a descendant.
/// Only writers count: at startup codex 0.172 reads the rollouts of earlier sessions of the machine (other
/// directories, other agents) read-only, while it holds its own open with <c>O_RDWR|O_APPEND</c>.
/// </summary>
public static class ProcessOpenFiles
{
    public static bool IsSupported(string procRoot = "/proc") => Directory.Exists(Path.Combine(procRoot, "self"));

    /// <summary>
    /// Targets of the file descriptors <paramref name="pid"/> and its descendants hold open for writing that match
    /// <paramref name="filter"/>; null when the process is gone. A descriptor whose mode cannot be read is kept.
    /// </summary>
    public static IReadOnlyList<string>? Find(int pid, Func<string, bool> filter, string procRoot = "/proc")
    {
        if (!Directory.Exists(Path.Combine(procRoot, pid.ToString())))
            return null;

        var files = new List<string>();
        foreach (var process in SelfAndDescendants(pid, procRoot))
        {
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(procRoot, process.ToString(), "fd")))
                {
                    if (new FileInfo(fd).LinkTarget is { } target && filter(target) && !files.Contains(target)
                        && !IsReadOnly(Path.Combine(procRoot, process.ToString(), "fdinfo", Path.GetFileName(fd))))
                        files.Add(target);
                }
            }
            catch (IOException) { /* exited meanwhile */ }
            catch (UnauthorizedAccessException) { /* another user's process */ }
        }
        return files;
    }

    /// <summary>
    /// <c>/proc/&lt;pid&gt;/fdinfo/&lt;fd&gt;</c> has a <c>flags:</c> line, in octal: its access mode (the two lowest bits)
    /// is 0 for <c>O_RDONLY</c>, 1 for <c>O_WRONLY</c>, 2 for <c>O_RDWR</c>. False when it cannot be read.
    /// </summary>
    private static bool IsReadOnly(string fdInfo)
    {
        try
        {
            foreach (var line in File.ReadLines(fdInfo))
            {
                if (!line.StartsWith("flags:", StringComparison.Ordinal))
                    continue;
                var octal = line["flags:".Length..].Trim();
                return octal.Length > 0 && octal.All(c => c is >= '0' and <= '7')
                    && (octal[^1] - '0' & 3) == 0;
            }
            return false;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static List<int> SelfAndDescendants(int root, string procRoot)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var dir in Directory.EnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid) || ParentOf(dir) is not { } ppid)
                continue;
            if (!children.TryGetValue(ppid, out var list))
                children[ppid] = list = [];
            list.Add(pid);
        }

        var result = new List<int> { root };
        for (var i = 0; i < result.Count; i++)
        {
            if (children.TryGetValue(result[i], out var list))
                result.AddRange(list.Where(c => !result.Contains(c)));
        }
        return result;
    }

    /// <summary><c>/proc/&lt;pid&gt;/stat</c>: <c>pid (comm) state ppid …</c>; comm may contain spaces and ')'.</summary>
    private static int? ParentOf(string processDir)
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine(processDir, "stat"));
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 1 && int.TryParse(fields[1], out var ppid) ? ppid : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}

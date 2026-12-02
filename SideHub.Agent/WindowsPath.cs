namespace SideHub.Agent;

/// <summary>
/// Windows keeps PATH in the registry (machine and user) and gives each process the copy of its start: a tool installed
/// after the daemon started (<c>irm … | iex</c>, <c>npm install -g</c>, a winget package) is not on its PATH, and a
/// terminal it opens would not find it until the agent restarts. A new console window reads the registry again; the
/// agent does the same for its terminals and its checks.
/// </summary>
public static class WindowsPath
{
    /// <summary>
    /// <paramref name="processPath"/> followed by the folders of the registry PATH it lacks, in their order (machine,
    /// then user): the daemon's own folders keep their place and their priority. Off Windows, unchanged.
    /// </summary>
    public static string WithRegistry(string processPath)
    {
        if (!OperatingSystem.IsWindows())
            return processPath;
        string? Read(EnvironmentVariableTarget target)
        {
            try { return Environment.GetEnvironmentVariable("PATH", target); }
            catch (Exception) { return null; }
        }
        return Merge(processPath, Read(EnvironmentVariableTarget.Machine), Read(EnvironmentVariableTarget.User),
            Environment.ExpandEnvironmentVariables, ';');
    }

    /// <summary>The merge itself, testable on any system.</summary>
    public static string Merge(string processPath, string? machinePath, string? userPath, Func<string, string> expand, char separator)
    {
        static string Key(string folder) => folder.Trim().TrimEnd('\\', '/').ToLowerInvariant();
        var folders = processPath.Split(separator, StringSplitOptions.RemoveEmptyEntries).ToList();
        var known = folders.Select(Key).ToHashSet();
        foreach (var folder in $"{machinePath}{separator}{userPath}".Split(separator, StringSplitOptions.RemoveEmptyEntries)
                     .Select(f => expand(f.Trim())))
        {
            if (folder.Length > 0 && known.Add(Key(folder)))
                folders.Add(folder);
        }
        return string.Join(separator, folders);
    }
}

using System.Text;

namespace SideHub.Agent.Sandbox;

/// <summary>
/// The files of the sandboxes on this machine: <c>~/.sidehub/sandboxes/&lt;agentId&gt;/</c> holds the home of each CLI
/// (<c>claude/</c>: its settings and its conversations) and one folder per terminal (<c>sessions/&lt;ptySessionId&gt;/</c>);
/// <c>~/.sidehub/sandboxes/logins/</c> holds the login of each CLI, shared by the agents of this machine.
/// What is in a home or a clone was written by a session that is not trusted, and the agent often runs as root: it is only
/// opened through <see cref="OpenRead"/>, which follows no link and never waits on a FIFO.
/// </summary>
public static class SandboxFiles
{
    public static string BaseDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sidehub", "sandboxes");

    /// <summary>Whether <paramref name="path"/> is in a folder a sandbox writes to.</summary>
    public static bool Contains(string path) => PathConfinement.IsWithin(BaseDirectory, path);

    /// <summary>
    /// Opens a transcript (or a file beside it) for reading while its CLI may still write, rename or delete it. One of a
    /// sandbox must be a plain file reached without any link: a link would make the agent read what the session cannot.
    /// </summary>
    /// <exception cref="IOException">Missing, or not a plain file.</exception>
    public static FileStream OpenRead(string path) => OpenRead(path, BaseDirectory);

    public static FileStream OpenRead(string path, string baseDirectory)
    {
        if (!PathConfinement.IsWithin(baseDirectory, path))
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var file = ConfinedFile.Open(baseDirectory, Path.GetRelativePath(baseDirectory, path), FileMode.Open, FileAccess.Read);
        if (file.CanSeek)
            return file;
        file.Dispose();
        throw new IOException($"'{Path.GetFileName(path)}' is not a plain file");
    }

    /// <summary>The whole of a small file, read by the same rule; one longer than <paramref name="maxBytes"/> throws.</summary>
    public static byte[] ReadAllBytes(string path, int maxBytes)
    {
        using var file = OpenRead(path);
        if (file.Length > maxBytes)
            throw new IOException($"'{Path.GetFileName(path)}' is longer than {maxBytes} bytes");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}

using System.Text;

namespace SideHub.Agent.Usage;

/// <summary>
/// The environment a process started with, read from <c>/proc/&lt;pid&gt;/environ</c> (Linux only). A pid announced
/// through a PTY's notification FIFO is only trusted if the process carries that PTY's <c>SIDEHUB_PTY_SESSION_ID</c>:
/// otherwise anything in the terminal could point the agent at another PTY's CLI.
/// </summary>
public static class ProcessEnvironment
{
    // Linux caps argv + envp of an exec at a few MB; an honest environment is far below this.
    private const int MaxEnvironBytes = 1 << 20;

    public enum Match
    {
        /// <summary>The process carries <c>key=value</c>.</summary>
        Expected,

        /// <summary>Its environment has another value, or not the key at all.</summary>
        Other,

        /// <summary>
        /// Nothing to judge from: the environment is empty (read while the process is in <c>execve</c>, the kernel gives
        /// none), or it cannot be read (process gone, another user's, no <c>/proc</c>).
        /// </summary>
        Unknown,
    }

    /// <summary>
    /// <see cref="Check"/>, read again while it gives <see cref="Match.Unknown"/>, up to <paramref name="reads"/> times: a
    /// pid announced right after its start may be read during its <c>execve</c>, when the environment is still empty.
    /// </summary>
    public static async Task<(Match Match, int BytesRead)> CheckAsync(
        int pid, string key, string value, int reads, TimeSpan interval, string procRoot = "/proc")
    {
        var match = Check(pid, key, value, out var bytesRead, procRoot);
        for (var read = 1; match == Match.Unknown && read < reads; read++)
        {
            await Task.Delay(interval);
            match = Check(pid, key, value, out bytesRead, procRoot);
        }
        return (match, bytesRead);
    }

    /// <summary>Whether <paramref name="pid"/> started with <c>key=value</c> in its environment.</summary>
    /// <param name="bytesRead">Size of the environment read; -1 when it could not be read.</param>
    public static Match Check(int pid, string key, string value, out int bytesRead, string procRoot = "/proc")
    {
        bytesRead = -1;
        if (pid <= 0)
            return Match.Unknown;
        try
        {
            using var stream = File.OpenRead(Path.Combine(procRoot, pid.ToString(), "environ"));
            var buffer = new byte[MaxEnvironBytes];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0)
                read += n;
            bytesRead = read;
            if (read == 0)
                return Match.Unknown;

            var expected = Encoding.UTF8.GetBytes(key + "=" + value);
            foreach (var entry in buffer.AsSpan(0, read).Split((byte)0))
            {
                if (buffer.AsSpan(0, read)[entry].SequenceEqual(expected))
                    return Match.Expected;
            }
            return Match.Other;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Match.Unknown;
        }
    }
}

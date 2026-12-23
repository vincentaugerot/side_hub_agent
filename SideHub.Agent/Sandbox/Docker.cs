using System.Diagnostics;
using System.Text;

namespace SideHub.Agent.Sandbox;

public sealed record DockerResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>What to tell of a failure: the last line docker wrote.</summary>
    public string Problem =>
        Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
        ?? $"docker exited with code {ExitCode}";
}

/// <summary>Runs one docker command. Never throws but for <paramref name="ct"/>: a docker missing, stopped or too slow is
/// a failed result.</summary>
public delegate Task<DockerResult> DockerRunner(IReadOnlyList<string> args, TimeSpan timeout, byte[]? stdin, CancellationToken ct);

/// <summary>The docker CLI of this machine, resolved on the PATH (never in the working directory, a repository).</summary>
public static class Docker
{
    /// <summary>Which daemon the CLI talks to: the terminal's docker client needs them as the agent's own commands do.</summary>
    public static readonly IReadOnlyList<string> ClientVariables =
        ["DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG", "DOCKER_CERT_PATH", "DOCKER_TLS_VERIFY"];

    public static string? Executable => ExecutableResolver.Resolve("docker");

    public static async Task<DockerResult> RunAsync(IReadOnlyList<string> args, TimeSpan timeout, byte[]? stdin, CancellationToken ct)
    {
        if (Executable is not { } docker)
            return new DockerResult(127, "", "docker is not installed");
        var psi = new ProcessStartInfo(docker)
        {
            WorkingDirectory = "/",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        Process? process = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            process = Process.Start(psi);
            if (process is null)
                return new DockerResult(-1, "", "docker did not start");
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                if (stdin is not null)
                    await process.StandardInput.BaseStream.WriteAsync(stdin, limit.Token);
                process.StandardInput.Close();
            }
            catch (IOException) { /* docker already gave up: its error says why */ }
            await process.WaitForExitAsync(limit.Token);
            return new DockerResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Kill(process);
            return new DockerResult(-1, "", $"docker {args.FirstOrDefault()} did not answer within {timeout.TotalSeconds:0} s");
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new DockerResult(-1, "", ex.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Runs docker until it is disposed, or until this process is gone: its input closes then.</summary>
    public static IDisposable? Hold(IReadOnlyList<string> args)
    {
        if (Executable is not { } docker)
            return null;
        // Its output is not read: what it runs writes nothing.
        var psi = new ProcessStartInfo(docker) { WorkingDirectory = "/", UseShellExecute = false, RedirectStandardInput = true };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        try { return Process.Start(psi) is { } process ? new Held(process) : null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private sealed class Held(Process process) : IDisposable
    {
        public void Dispose()
        {
            Kill(process);
            process.Dispose();
        }
    }

    private static void Kill(Process? process)
    {
        try { process?.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }
}

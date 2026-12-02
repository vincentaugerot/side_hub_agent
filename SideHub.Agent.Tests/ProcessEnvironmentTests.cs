using SideHub.Agent.Usage;

namespace SideHub.Agent.Tests;

/// <summary>A pid announced through the FIFO is only watched if the process carries the PTY's session id.</summary>
public class ProcessEnvironmentTests : IDisposable
{
    private readonly string _proc = Directory.CreateTempSubdirectory("sidehub-environ-").FullName;

    public ProcessEnvironmentTests()
    {
        AddProcess(100, "PATH=/usr/bin", "SIDEHUB_PTY_SESSION_ID=run-abc", "HOME=/root");
        AddProcess(200, "SIDEHUB_PTY_SESSION_ID=run-abcd");
    }

    public void Dispose() => Directory.Delete(_proc, recursive: true);

    private void AddProcess(int pid, params string[] environment)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_proc, pid.ToString())).FullName;
        File.WriteAllText(Path.Combine(dir, "environ"), string.Join('\0', environment) + "\0");
    }

    private ProcessEnvironment.Match Check(int pid) =>
        ProcessEnvironment.Check(pid, "SIDEHUB_PTY_SESSION_ID", "run-abc", out _, _proc);

    [Fact]
    public void The_exact_variable_is_found() =>
        Assert.Equal(ProcessEnvironment.Match.Expected, Check(100));

    [Fact]
    public void Another_ptys_process_is_not_one_of_this_pty() =>
        Assert.Equal(ProcessEnvironment.Match.Other, Check(200));

    [Theory]
    [InlineData(300)]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_missing_process_proves_nothing(int pid) =>
        Assert.Equal(ProcessEnvironment.Match.Unknown, Check(pid));

    [Fact]
    public void An_empty_environment_proves_nothing()
    {
        // What the kernel gives while the process is in execve.
        Directory.CreateDirectory(Path.Combine(_proc, "400"));
        File.WriteAllBytes(Path.Combine(_proc, "400", "environ"), []);

        Assert.Equal(ProcessEnvironment.Match.Unknown,
            ProcessEnvironment.Check(400, "SIDEHUB_PTY_SESSION_ID", "run-abc", out var bytesRead, _proc));
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public async Task A_process_read_during_its_execve_is_accepted_once_its_environment_is_there()
    {
        Directory.CreateDirectory(Path.Combine(_proc, "400"));
        var environ = Path.Combine(_proc, "400", "environ");
        File.WriteAllBytes(environ, []);

        var check = ProcessEnvironment.CheckAsync(400, "SIDEHUB_PTY_SESSION_ID", "run-abc",
            reads: 50, TimeSpan.FromMilliseconds(20), _proc);
        await Task.Delay(100);
        File.WriteAllText(environ, "PATH=/usr/bin\0SIDEHUB_PTY_SESSION_ID=run-abc\0");

        Assert.Equal(ProcessEnvironment.Match.Expected, (await check).Match);
    }

    [Fact]
    public async Task Another_ptys_process_is_refused_at_the_first_read()
    {
        var (match, bytesRead) = await ProcessEnvironment.CheckAsync(200, "SIDEHUB_PTY_SESSION_ID", "run-abc",
            reads: 5, TimeSpan.FromSeconds(10), _proc);

        Assert.Equal(ProcessEnvironment.Match.Other, match);
        Assert.True(bytesRead > 0);
    }

    [Fact]
    public async Task An_environment_still_empty_after_the_reads_proves_nothing()
    {
        Directory.CreateDirectory(Path.Combine(_proc, "400"));
        File.WriteAllBytes(Path.Combine(_proc, "400", "environ"), []);

        var (match, bytesRead) = await ProcessEnvironment.CheckAsync(400, "SIDEHUB_PTY_SESSION_ID", "run-abc",
            reads: 3, TimeSpan.Zero, _proc);

        Assert.Equal(ProcessEnvironment.Match.Unknown, match);
        Assert.Equal(0, bytesRead);
    }
}

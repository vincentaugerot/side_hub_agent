using System.Diagnostics;
using System.Text.Json;

namespace SideHub.Agent.Tests;

/// <summary>
/// install.ps1 restarts after an update the agents that ran before it. Under Windows PowerShell 5.1 (the one of a stock
/// Windows) <c>ConvertFrom-Json</c> outputs an array as one object: read carelessly, the registry is a single entry
/// holding every directory, and one project whose .sidehub was deleted stops the whole install.
/// Needs pwsh, which is made to behave like 5.1; nothing is checked on a machine without it.
/// </summary>
public class InstallScriptRestartTests
{
    private const string Harness = """
        $ErrorActionPreference = "Stop"
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($env:TEST_SCRIPT, [ref]$null, [ref]$null)
        $function = $ast.Find({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $args[0].Name -eq "Get-RunningAgentDirs" }, $true)
        Invoke-Expression $function.Extent.Text
        function ConvertFrom-Json { process { $_ | Microsoft.PowerShell.Utility\ConvertFrom-Json -NoEnumerate } }
        function Get-Process { param($Id, $ErrorAction) if ($Id -ne 999) { [pscustomobject]@{ ProcessName = "sidehub-agent" } } }
        foreach ($dir in @(Get-RunningAgentDirs)) { "dir=$dir" }
        """;

    [Fact]
    public void Only_the_projects_whose_agent_runs_are_restarted()
    {
        if (ExecutableOnPath("pwsh") is not { } pwsh) return;

        var root = Directory.CreateTempSubdirectory("install-ps1-").FullName;
        try
        {
            string Project(string name, string? pid)
            {
                var directory = Path.Combine(root, name);
                Directory.CreateDirectory(directory);
                if (pid is null) return directory;
                var run = Directory.CreateDirectory(Path.Combine(directory, ".sidehub", "run")).FullName;
                File.WriteAllText(Path.Combine(run, "sidehub-agent.pid"), pid);
                return directory;
            }

            var first = Project("first", "111");
            var removed = Project("removed", null); // .sidehub deleted by hand, still registered
            var empty = Project("empty", "");
            var dead = Project("dead", "999");
            var last = Project("last", "222");
            Directory.CreateDirectory(Path.Combine(root, ".sidehub"));
            File.WriteAllText(Path.Combine(root, ".sidehub", "instances.json"),
                JsonSerializer.Serialize(new[] { first, removed, empty, dead, last }.Select(directory => new { directory })));

            Assert.Equal([$"dir={first}", $"dir={last}"], Run(pwsh, root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string[] Run(string pwsh, string userProfile)
    {
        var harness = Path.Combine(userProfile, "harness.ps1");
        File.WriteAllText(harness, Harness);
        var start = new ProcessStartInfo(pwsh)
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", harness },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["USERPROFILE"] = userProfile;
        start.Environment["TEST_SCRIPT"] = FindInstallScript();
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string? ExecutableOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(directory => directory.Length > 0)
            .Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name))
            .FirstOrDefault(File.Exists);

    private static string FindInstallScript()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var script = Path.Combine(dir.FullName, "scripts", "install.ps1");
            if (File.Exists(script)) return script;
        }
        throw new FileNotFoundException("scripts/install.ps1 not found above the test output directory");
    }
}

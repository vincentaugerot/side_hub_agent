using System.Diagnostics;

namespace SideHub.Agent.Tests;

/// <summary>What a workflow needs, checked for its launch dialog (side_hub doc 78).</summary>
public sealed class PrerequisitesCheckTests : IDisposable
{
    private static bool GitAvailable => !OperatingSystem.IsWindows() && ExecutableResolver.Resolve("git") is not null;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sidehub-prerequisites-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Remote => Path.Combine(_root.FullName, "remote.git");
    private string Seed => Path.Combine(_root.FullName, "seed");
    private string Work => Path.Combine(_root.FullName, "work");

    private static Task<bool> Found(string command, CancellationToken _) => Task.FromResult(command == "git");

    [Fact]
    public async Task A_file_is_looked_up_on_the_default_branch_where_the_worktree_of_a_task_starts()
    {
        if (!GitAvailable)
            return;
        Git(_root.FullName, "init", "-q", "--bare", "-b", "main", Remote);
        Git(_root.FullName, "clone", "-q", Remote, Seed);
        Git(Seed, "checkout", "-q", "-b", "main");
        Directory.CreateDirectory(Path.Combine(Seed, "openspec"));
        Commit(Seed, "openspec/config.yaml", "schema: spec-driven");
        Git(Seed, "push", "-q", "-u", "origin", "main");
        Git(_root.FullName, "clone", "-q", Remote, Work);
        // The folder of the agent is on a branch without the file: the default branch is what counts.
        Git(Work, "checkout", "-q", "-b", "old");
        Git(Work, "rm", "-q", "-r", "openspec");
        Git(Work, "commit", "-q", "-m", "without openspec");
        File.WriteAllText(Path.Combine(Work, "local-only.txt"), "not committed");

        var (commands, files) = await PrerequisitesCheck.CheckAsync(Work,
            ["git", "openspec", "rm -rf"], ["openspec/config.yaml", "local-only.txt", "../remote.git/HEAD"], Found, CancellationToken.None);

        Assert.Equal(new Dictionary<string, bool> { ["git"] = true, ["openspec"] = false, ["rm -rf"] = false }, commands);
        Assert.Equal(new Dictionary<string, bool>
        {
            ["openspec/config.yaml"] = true,
            ["local-only.txt"] = false,
            ["../remote.git/HEAD"] = false,
        }, files);
    }

    [Fact]
    public async Task Without_a_remote_the_file_is_looked_up_in_the_folder_and_never_above_it()
    {
        Directory.CreateDirectory(Path.Combine(Work, "openspec"));
        File.WriteAllText(Path.Combine(Work, "openspec", "config.yaml"), "schema: spec-driven");
        File.WriteAllText(Path.Combine(_root.FullName, "outside.txt"), "secret");

        var (_, files) = await PrerequisitesCheck.CheckAsync(Work, [], ["openspec/config.yaml", "../outside.txt", "missing.yaml"],
            Found, CancellationToken.None);

        Assert.Equal(new Dictionary<string, bool>
        {
            ["openspec/config.yaml"] = true,
            ["../outside.txt"] = false,
            ["missing.yaml"] = false,
        }, files);
    }

    [Theory]
    [InlineData("openspec/config.yaml", true)]
    [InlineData(".github/skills", true)]
    [InlineData("/etc/passwd", false)]
    [InlineData("a/../b", false)]
    [InlineData("C:/Windows", false)]
    [InlineData("a//b", false)]
    public void A_file_is_a_path_inside_the_repository(string path, bool relative) =>
        Assert.Equal(relative, PrerequisitesCheck.IsRelative(path));

    [Fact]
    public void On_Windows_the_terminals_see_the_folders_added_to_the_registry_after_the_daemon_started()
    {
        var merged = WindowsPath.Merge(
            @"C:\sidehub\cli-wrappers;C:\Windows\system32",
            @"C:\Windows\System32\;C:\Program Files\nodejs",
            @"%USERPROFILE%\.openspec\bin;C:\Program Files\nodejs",
            folder => folder.Replace("%USERPROFILE%", @"C:\Users\dev"),
            ';');

        Assert.Equal(@"C:\sidehub\cli-wrappers;C:\Windows\system32;C:\Program Files\nodejs;C:\Users\dev\.openspec\bin", merged);
    }

    private static void Commit(string repository, string file, string message)
    {
        File.WriteAllText(Path.Combine(repository, file), message);
        Git(repository, "add", file);
        Git(repository, "commit", "-q", "-m", message);
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(ExecutableResolver.Resolve("git")!)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "Test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)}: {process.StandardError.ReadToEnd()}");
        return output.Trim();
    }
}

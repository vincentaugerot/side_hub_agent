using System.Diagnostics;
using SideHub.Agent.Files;

namespace SideHub.Agent.Tests;

/// <summary>The code explorer of the Agents page: one folder listed at a time, a file read, read only, nothing followed.</summary>
public sealed class FileExplorerTests : IDisposable
{
    private static bool GitAvailable => !OperatingSystem.IsWindows() && ExecutableResolver.Resolve("git") is not null;

    private readonly string _root = Directory.CreateTempSubdirectory("sidehub-files-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void Git(params string[] args) => GitIn("", args);

    private void GitIn(string folder, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = Path.Combine(_root, folder), RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {process.StandardError.ReadToEnd()}");
    }

    [Fact]
    public void A_folder_lists_its_folders_first_then_its_files_by_name_without_dot_git()
    {
        Write("src/app.ts", "x");
        Write("README.md", "# readme");
        Write("b.txt", "bb");
        Write(".github/ci.yml", "on: push");
        Directory.CreateDirectory(Path.Combine(_root, ".git"));

        var listing = FileExplorer.List(_root, "", git: null);

        Assert.Null(listing.Error);
        Assert.False(listing.Truncated);
        Assert.Equal([".github", "src", "b.txt", "README.md"], listing.Entries!.Select(e => e.Name));
        Assert.Equal([FileExplorer.Folder, FileExplorer.Folder, FileExplorer.File, FileExplorer.File], listing.Entries!.Select(e => e.Kind));
        Assert.Equal(2, listing.Entries!.Single(e => e.Name == "b.txt").Size);
        Assert.Null(listing.Entries!.Single(e => e.Name == "src").Size);
        Assert.Equal(["app.ts"], FileExplorer.List(_root, "src", null).Entries!.Select(e => e.Name));
        Assert.Equal(["app.ts"], FileExplorer.List(_root, "src/", null).Entries!.Select(e => e.Name));
    }

    [Fact]
    public void A_large_folder_is_cut()
    {
        for (var i = 0; i <= FileExplorer.MaxEntries; i++)
            File.WriteAllText(Path.Combine(_root, $"f{i:D5}"), "");

        var listing = FileExplorer.List(_root, "", null);

        Assert.True(listing.Truncated);
        Assert.Equal(FileExplorer.MaxEntries, listing.Entries!.Count);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("src/../..")]
    [InlineData("/etc")]
    [InlineData(".git")]
    [InlineData(".git/config")]
    [InlineData("sub/.GIT/config")]
    [InlineData("./src")]
    public void A_path_leaving_the_root_or_into_dot_git_is_refused(string path)
    {
        Write("src/a.ts", "a");

        Assert.Equal(FileExplorer.InvalidPath, FileExplorer.List(_root, path, null).Error);
        Assert.Equal(FileExplorer.InvalidPath, FileExplorer.Read(_root, path, reveal: true, null).Error);
    }

    [Fact]
    public void A_link_is_listed_but_never_followed()
    {
        if (OperatingSystem.IsWindows())
            return;
        var outside = Directory.CreateTempSubdirectory("sidehub-files-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
            Directory.CreateSymbolicLink(Path.Combine(_root, "out"), outside);
            File.CreateSymbolicLink(Path.Combine(_root, "secret.txt"), Path.Combine(outside, "secret.txt"));

            var entries = FileExplorer.List(_root, "", null).Entries!;

            Assert.All(entries, e => Assert.Equal(FileExplorer.Link, e.Kind));
            Assert.Equal(FileExplorer.IsLink, FileExplorer.List(_root, "out", null).Error);
            Assert.Equal(FileExplorer.IsLink, FileExplorer.Read(_root, "out/secret.txt", true, null).Error);
            Assert.Equal(FileExplorer.IsLink, FileExplorer.Read(_root, "secret.txt", true, null).Error);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_text_file_is_read_as_it_is_with_its_size_and_time()
    {
        Write("src/app.ts", "﻿export const a = 1;\n");

        var file = FileExplorer.Read(_root, "src\\app.ts", reveal: false, null);

        Assert.Null(file.Error);
        Assert.Equal("export const a = 1;\n", file.Content);
        Assert.Equal("text", file.Encoding);
        Assert.Equal(new FileInfo(Path.Combine(_root, "src/app.ts")).Length, file.Size);
        Assert.NotNull(file.ModifiedAt);
    }

    [Fact]
    public void What_is_not_a_readable_text_says_why()
    {
        Write("src/app.ts", "a");
        File.WriteAllBytes(Path.Combine(_root, "tool.bin"), [1, 2, 0, 3]);
        File.WriteAllBytes(Path.Combine(_root, "big.txt"), new byte[FileExplorer.MaxFileBytes + 1]);

        Assert.Equal(FileExplorer.NotFound, FileExplorer.Read(_root, "missing.ts", false, null).Error);
        Assert.Equal(FileExplorer.NotFound, FileExplorer.Read(_root, "nope/app.ts", false, null).Error);
        Assert.Equal(FileExplorer.NotFound, FileExplorer.Read(_root, "src/app.ts/x", false, null).Error);
        Assert.Equal(FileExplorer.NotAFile, FileExplorer.Read(_root, "src", false, null).Error);
        Assert.Equal(FileExplorer.NotAFolder, FileExplorer.List(_root, "src/app.ts", null).Error);
        Assert.Equal(FileExplorer.InvalidPath, FileExplorer.Read(_root, "", false, null).Error);

        var binary = FileExplorer.Read(_root, "tool.bin", false, null);
        Assert.Equal((FileExplorer.Binary, 4L, (string?)null), (binary.Error, binary.Size, binary.Content));
        var big = FileExplorer.Read(_root, "big.txt", false, null);
        Assert.Equal((FileExplorer.TooLarge, FileExplorer.MaxFileBytes + 1L, (string?)null), (big.Error, big.Size, big.Content));
    }

    [Fact]
    public void An_image_is_sent_for_a_preview()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 1];
        File.WriteAllBytes(Path.Combine(_root, "logo.PNG"), png);

        var file = FileExplorer.Read(_root, "logo.PNG", false, null);

        Assert.Equal(("base64", "image/png", Convert.ToBase64String(png)), (file.Encoding, file.MimeType, file.Content));
    }

    [Fact]
    public void A_file_that_may_hold_secrets_is_read_only_when_asked_and_secrets_stay_masked()
    {
        Write(".env", "API_URL=http://localhost\nSTRIPE_KEY=sk_live_123456\n");
        Write("src/config.ts", "const key = 'sk_live_123456';");
        Func<string, string> mask = text => text.Replace("sk_live_123456", "***");

        var hidden = FileExplorer.Read(_root, ".env", reveal: false, mask);
        Assert.Equal((FileExplorer.Sensitive, (string?)null), (hidden.Error, hidden.Content));
        Assert.NotNull(hidden.Size);

        Assert.Equal("API_URL=http://localhost\nSTRIPE_KEY=***\n", FileExplorer.Read(_root, ".env", reveal: true, mask).Content);
        Assert.Equal("const key = '***';", FileExplorer.Read(_root, "src/config.ts", reveal: false, mask).Content);
    }

    [Theory]
    [InlineData(".env", true)]
    [InlineData(".env.local", true)]
    [InlineData(".env.production", true)]
    [InlineData("prod.env", true)]
    [InlineData(".env.example", false)]
    [InlineData(".env.sample", false)]
    [InlineData("server.pem", true)]
    [InlineData("id_ed25519", true)]
    [InlineData(".npmrc", true)]
    [InlineData("credentials.json", true)]
    [InlineData("secrets.yaml", true)]
    [InlineData("prod.tfvars", true)]
    [InlineData("environment.ts", false)]
    [InlineData("keys.ts", false)]
    [InlineData("README.md", false)]
    public void Files_that_may_hold_secrets_are_known_by_their_name(string name, bool sensitive)
    {
        Assert.Equal(sensitive, FileExplorer.IsSensitive(name));
    }

    [Fact]
    public void Git_status_gives_each_entry_its_badge()
    {
        var status = GitStatus.Parse(string.Join('\0',
            " M src/app.ts", "A  src/new.ts", "?? notes.md", "?? draft/", "!! node_modules/", "!! src/app.js.map",
            "R  src/renamed.ts", "src/old.ts", "UU src/conflict.ts", " D src/gone.ts") + "\0");

        Assert.Equal(new GitStatus.State(GitStatus.Modified, false), status.Of("src/app.ts", false));
        Assert.Equal(new GitStatus.State(GitStatus.Added, false), status.Of("src/new.ts", false));
        Assert.Equal(new GitStatus.State(GitStatus.Renamed, false), status.Of("src/renamed.ts", false));
        Assert.Equal(new GitStatus.State(null, false), status.Of("src/old.ts", false));
        Assert.Equal(new GitStatus.State(GitStatus.Conflict, false), status.Of("src/conflict.ts", false));
        Assert.Equal(new GitStatus.State(GitStatus.Deleted, false), status.Of("src/gone.ts", false));
        Assert.Equal(new GitStatus.State(GitStatus.Untracked, false), status.Of("notes.md", false));
        Assert.Equal(new GitStatus.State(null, true), status.Of("src/app.js.map", false));
        // A folder holding a change; a folder git reports as a whole, and what is in it
        Assert.Equal(new GitStatus.State(GitStatus.Modified, false), status.Of("src", true));
        Assert.Equal(new GitStatus.State(null, false), status.Of("docs", true));
        Assert.Equal(new GitStatus.State(GitStatus.Untracked, false), status.Of("draft", true));
        Assert.Equal(new GitStatus.State(GitStatus.Untracked, false), status.Of("draft/a/b.md", false));
        Assert.Equal(new GitStatus.State(null, true), status.Of("node_modules", true));
        Assert.Equal(new GitStatus.State(null, true), status.Of("node_modules/left-pad/index.js", false));
        Assert.Equal(new GitStatus.State(null, false), status.Of("node_modules_backup", true));
    }

    [Fact]
    public async Task A_repository_lists_its_changes_and_ignored_files_folder_by_folder()
    {
        if (!GitAvailable)
            return;
        Git("init", "-q", "-b", "main");
        Write(".gitignore", "node_modules/\n*.log\n");
        Write("src/app.ts", "a");
        Write("src/keep.ts", "k");
        Git("add", ".");
        Git("commit", "-q", "-m", "initial");
        Write("src/app.ts", "changed");
        Write("src/debug.log", "log");
        Write("notes.md", "n");
        Write("node_modules/left-pad/index.js", "module.exports = 1;");

        async Task<IReadOnlyList<FileEntry>> List(string folder) =>
            FileExplorer.List(_root, folder, await GitStatus.ReadAsync(_root, folder, CancellationToken.None)).Entries!;

        var root = await List("");
        Assert.Equal(new FileEntry("node_modules", FileExplorer.Folder, null, null, true), root.Single(e => e.Name == "node_modules"));
        Assert.Equal(GitStatus.Modified, root.Single(e => e.Name == "src").Git);
        Assert.Equal(GitStatus.Untracked, root.Single(e => e.Name == "notes.md").Git);
        Assert.Null(root.Single(e => e.Name == ".gitignore").Git);

        var src = await List("src");
        Assert.Equal(GitStatus.Modified, src.Single(e => e.Name == "app.ts").Git);
        Assert.Null(src.Single(e => e.Name == "keep.ts").Git);
        Assert.True(src.Single(e => e.Name == "debug.log").Ignored);

        var inside = await List("node_modules/left-pad");
        Assert.True(inside.Single().Ignored);
    }

    [Fact]
    public void The_changes_come_one_file_at_a_time_with_where_a_rename_came_from_and_never_an_ignored_file()
    {
        var output = string.Join('\0', " M src/app.ts", "R  src/new.ts", "src/old.ts", "?? draft/a.md", "!! node_modules/", "?? empty/", "UU conflict.txt", " D gone.ts", "A  added.ts", "");

        var listing = FileChanges.Parse(output);

        Assert.Null(listing.Error);
        Assert.False(listing.Truncated);
        Assert.Equal(
            [
                new FileChange("added.ts", GitStatus.Added, null) { Staged = true },
                new FileChange("conflict.txt", GitStatus.Conflict, null) { Staged = true, Unstaged = true },
                new FileChange("draft/a.md", GitStatus.Untracked, null) { Unstaged = true },
                new FileChange("gone.ts", GitStatus.Deleted, null) { Unstaged = true },
                new FileChange("src/app.ts", GitStatus.Modified, null) { Unstaged = true },
                new FileChange("src/new.ts", GitStatus.Renamed, "src/old.ts") { Staged = true },
            ],
            listing.Changes);
    }

    [Fact]
    public void A_file_changed_in_the_index_and_on_the_disk_is_both_staged_and_unstaged()
    {
        var change = FileChanges.Parse("MM src/app.ts\0").Changes!.Single();

        Assert.True(change.Staged);
        Assert.True(change.Unstaged);
    }

    [Fact]
    public void The_lines_of_each_file_come_from_numstat_a_rename_by_its_new_path_a_binary_without_numbers()
    {
        var output = string.Join('\0', "3\t1\tsrc/app.ts", "0\t0\t", "src/old.ts", "src/new.ts", "-\t-\tlogo.png", "");

        var lines = FileChanges.ParseNumstat(output);

        Assert.Equal((3, 1), lines["src/app.ts"]);
        Assert.Equal((0, 0), lines["src/new.ts"]);
        Assert.Equal((null, null), lines["logo.png"]);
        Assert.False(lines.ContainsKey("src/old.ts"));
    }

    [Fact]
    public void A_long_list_of_changes_is_cut()
    {
        var output = string.Concat(Enumerable.Range(0, FileChanges.MaxChanges + 1).Select(i => $"?? f{i:D5}\0"));

        var listing = FileChanges.Parse(output);

        Assert.True(listing.Truncated);
        Assert.Equal(FileChanges.MaxChanges, listing.Changes!.Count);
    }

    [Fact]
    public async Task A_repository_lists_its_changed_files_and_gives_the_last_commit_s_version_masked()
    {
        if (!GitAvailable)
            return;
        Git("init", "-q", "-b", "main");
        Write(".gitignore", "*.log\n");
        Write("src/app.ts", "const token = 'tok-123';\n");
        Write("src/old.ts", "old");
        Write("gone.ts", "bye");
        Write("bin.dat", "a\0b");
        Git("add", ".");
        Git("commit", "-q", "-m", "initial");
        Write("src/app.ts", "const token = 'tok-123'; // changed\n");
        Git("mv", "src/old.ts", "src/new.ts");
        File.Delete(Path.Combine(_root, "gone.ts"));
        Write("draft/notes.md", "n");
        Write("debug.log", "log");

        var listing = await FileChanges.ListAsync(_root, CancellationToken.None);

        Assert.Null(listing.Error);
        Assert.Equal(["draft/notes.md", "gone.ts", "src/app.ts", "src/new.ts"], listing.Changes!.Select(c => c.Path));
        Assert.Equal("src/old.ts", listing.Changes!.Single(c => c.Path == "src/new.ts").OriginalPath);

        var original = await FileChanges.ReadOriginalAsync(_root, "src/app.ts", text => text.Replace("tok-123", "***"), CancellationToken.None);
        Assert.Equal(new OriginalContent("const token = '***';\n", null), original);
        Assert.Equal("bye", (await FileChanges.ReadOriginalAsync(_root, "gone.ts", null, CancellationToken.None)).Content);
        Assert.Equal("old", (await FileChanges.ReadOriginalAsync(_root, "src/old.ts", null, CancellationToken.None)).Content);
        Assert.Equal(FileChanges.NotInHead, (await FileChanges.ReadOriginalAsync(_root, "draft/notes.md", null, CancellationToken.None)).Error);
        Assert.Equal(FileExplorer.Binary, (await FileChanges.ReadOriginalAsync(_root, "bin.dat", null, CancellationToken.None)).Error);
        Assert.Equal(FileExplorer.InvalidPath, (await FileChanges.ReadOriginalAsync(_root, ".git/config", null, CancellationToken.None)).Error);
        Assert.Equal(FileExplorer.InvalidPath, (await FileChanges.ReadOriginalAsync(_root, "../x", null, CancellationToken.None)).Error);
    }

    [Fact]
    public async Task The_changes_carry_their_lines_their_time_and_a_fingerprint_that_moves_with_an_edit()
    {
        if (!GitAvailable)
            return;
        Git("init", "-q", "-b", "main");
        Write("src/app.ts", "a\nb\nc\n");
        Write("gone.ts", "bye\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "initial");
        Write("src/app.ts", "a\nB\nc\nd\n");
        Write("draft/notes.md", "one\ntwo");
        Git("rm", "-q", "gone.ts");

        var first = await FileChanges.ListAsync(_root, CancellationToken.None);

        Assert.NotNull(first.Fingerprint);
        var app = first.Changes!.Single(c => c.Path == "src/app.ts");
        Assert.Equal((2, 1), (app.Added, app.Removed));
        Assert.NotNull(app.ModifiedAt);
        Assert.Equal(2, first.Changes!.Single(c => c.Path == "draft/notes.md").Added);
        var gone = first.Changes!.Single(c => c.Path == "gone.ts");
        Assert.True(gone.Staged);
        Assert.Null(gone.ModifiedAt);

        // Nothing moved: no list, the page keeps its own
        var again = await FileChanges.ListAsync(_root, CancellationToken.None, first.Fingerprint);
        Assert.True(again.Unchanged);
        Assert.Null(again.Changes);
        Assert.Equal(first.Fingerprint, again.Fingerprint);

        // Another edit of a file already listed: git status says the same, the fingerprint does not
        Write("src/app.ts", "a\nB\nc\nd\ne\n");
        File.SetLastWriteTimeUtc(Path.Combine(_root, "src/app.ts"), DateTime.UtcNow.AddSeconds(5));
        var moved = await FileChanges.ListAsync(_root, CancellationToken.None, first.Fingerprint);
        Assert.False(moved.Unchanged);
        Assert.NotEqual(first.Fingerprint, moved.Fingerprint);
        Assert.Equal(3, moved.Changes!.Single(c => c.Path == "src/app.ts").Added);
    }

    [Fact]
    public async Task A_folder_above_repositories_lists_their_changes_together_from_its_own_root()
    {
        if (!GitAvailable)
            return;
        foreach (var name in new[] { "api", "web" })
        {
            Directory.CreateDirectory(Path.Combine(_root, name));
            GitIn(name, "init", "-q", "-b", "main");
            Write($"{name}/main.ts", "v1\n");
            GitIn(name, "add", ".");
            GitIn(name, "commit", "-q", "-m", "initial");
            Write($"{name}/main.ts", "v2\n");
        }
        Write("notes/todo.md", "not a repository");

        var listing = await FileChanges.ListBelowAsync(_root, CancellationToken.None);

        Assert.Null(listing.Error);
        Assert.Equal(["api", "web"], listing.Repositories);
        Assert.Equal(["api/main.ts", "web/main.ts"], listing.Changes!.Select(c => c.Path));
        Assert.Equal("v1\n", (await FileChanges.ReadOriginalBelowAsync(_root, "web/main.ts", null, CancellationToken.None)).Content);
        Assert.Equal(FileChanges.NoRepository, (await FileChanges.ReadOriginalBelowAsync(_root, "notes/todo.md", null, CancellationToken.None)).Error);
        Assert.Equal(FileChanges.NoRepository, (await FileChanges.ListBelowAsync(Path.Combine(_root, "notes"), CancellationToken.None)).Error);
    }

    [Fact]
    public async Task A_repository_without_a_commit_has_no_last_version()
    {
        if (!GitAvailable)
            return;
        Git("init", "-q", "-b", "main");
        Write("a.ts", "a");

        Assert.Equal(FileChanges.NotInHead, (await FileChanges.ReadOriginalAsync(_root, "a.ts", null, CancellationToken.None)).Error);
        Assert.Equal(["a.ts"], (await FileChanges.ListAsync(_root, CancellationToken.None)).Changes!.Select(c => c.Path));
    }
}

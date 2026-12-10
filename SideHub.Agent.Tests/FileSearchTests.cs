using System.Diagnostics;
using SideHub.Agent.Files;

namespace SideHub.Agent.Tests;

/// <summary>The navigation of the code explorer by search: « Aller au fichier », a text, definitions and references.</summary>
public sealed class FileSearchTests : IDisposable
{
    private static bool GitAvailable => !OperatingSystem.IsWindows() && ExecutableResolver.Resolve("git") is not null;

    private readonly string _root = Directory.CreateTempSubdirectory("sidehub-search-").FullName;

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

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {process.StandardError.ReadToEnd()}");
    }

    private void Repository()
    {
        Git("init", "-q", "-b", "main");
        Write(".gitignore", "node_modules/\n*.log\n");
        Write("src/app.ts", "export class AppComponent {\n  title = 'app';\n  start(): void {\n    this.title = 'Démarré';\n  }\n}\n");
        Write("src/app-shell.ts", "import { AppComponent } from './app';\nconst shell = new AppComponent();\nshell.start();\n");
        Write("Api/AgentService.cs", "namespace Api;\n\npublic class AgentService\n{\n    public Task<int> Start(int id) => Task.FromResult(id);\n}\n");
        Write("Api/Program.cs", "var service = new AgentService();\nawait service.Start(1);\n");
        Write("tools/start.py", "def start():\n    pass\n\nstart()\n");
        Write("README.md", "Call start to begin. The class AgentService starts agents.\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "init");
        // Untracked, ignored, and a file that may hold secrets
        Write("src/new-feature.ts", "export function startFeature() { return 'start'; }\n");
        Write("node_modules/lib/index.js", "function start() {}\n");
        Write("debug.log", "start\n");
        Write(".env", "API_KEY=start-secret\n");
    }

    private Task<SearchListing> Search(string kind, string query, string? from = null, Func<string, string>? mask = null) =>
        FileSearch.SearchAsync(_root, kind, query, from, mask, CancellationToken.None);

    // --- « Aller au fichier » ---

    [Fact]
    public void A_file_whose_name_holds_the_query_comes_before_one_whose_folder_does()
    {
        var name = FileSearch.FuzzyScore("src/app.ts", "app")!.Value;
        var longer = FileSearch.FuzzyScore("src/app-shell.ts", "app")!.Value;
        var inFolder = FileSearch.FuzzyScore("app/main.ts", "app")!.Value;
        Assert.True(name > longer, "app.ts before app-shell.ts");
        Assert.True(longer > inFolder, "a name before a folder");
        // Letters that start words count more than letters next to each other
        Assert.True(FileSearch.FuzzyScore("src/cmux-file-explorer.component.ts", "cfe") > FileSearch.FuzzyScore("src/CreateFeedback.cs", "cfe"));
        Assert.NotNull(FileSearch.FuzzyScore("src/cmux-file-explorer.component.ts", "file explorer"));
        Assert.Null(FileSearch.FuzzyScore("src/app.ts", "xyz"));
        // A query with a slash reads the whole path
        Assert.NotNull(FileSearch.FuzzyScore("backend/src/Agent.cs", "src/agent"));
        Assert.Null(FileSearch.FuzzyScore("backend/src/Agent.cs", "tools/agent"));
    }

    [Fact]
    public async Task Go_to_file_finds_tracked_and_untracked_files_never_ignored_ones()
    {
        if (!GitAvailable)
            return;
        Repository();

        var listing = await Search(FileSearch.Files, "ts");

        Assert.Null(listing.Error);
        var paths = listing.Results!.Select(r => r.Path).ToList();
        Assert.Contains("src/app.ts", paths);
        Assert.Contains("src/new-feature.ts", paths);
        Assert.DoesNotContain(paths, p => p.StartsWith("node_modules/") || p.StartsWith(".git/"));
        Assert.All(listing.Results!, r => Assert.Null(r.Line));
        Assert.Equal("Api/AgentService.cs", (await Search(FileSearch.Files, "agentserv")).Results![0].Path);
        // A file that may hold secrets is found by its name: reading it still waits for « Afficher le contenu »
        Assert.Contains(".env", (await Search(FileSearch.Files, "env")).Results!.Select(r => r.Path));
    }

    // --- Text ---

    [Fact]
    public async Task A_text_is_found_with_its_line_and_column_never_in_ignored_or_sensitive_files()
    {
        if (!GitAvailable)
            return;
        Repository();

        var listing = await Search(FileSearch.Text, "démarré");

        Assert.Null(listing.Error);
        var hit = Assert.Single(listing.Results!);
        Assert.Equal("src/app.ts", hit.Path);
        Assert.Equal(4, hit.Line);
        // In characters: the accent of « Démarré » counts once
        Assert.Equal(19, hit.Column);
        Assert.Equal("this.title = 'Démarré';", hit.Preview);

        var start = (await Search(FileSearch.Text, "start")).Results!.Select(r => r.Path).ToList();
        Assert.Contains("src/new-feature.ts", start);
        Assert.Contains("README.md", start);
        Assert.DoesNotContain(start, p => p.StartsWith("node_modules/") || p == "debug.log" || p == ".env");
    }

    [Fact]
    public async Task A_text_with_a_capital_keeps_its_case_and_the_secrets_stay_masked()
    {
        if (!GitAvailable)
            return;
        Repository();

        Assert.Empty((await Search(FileSearch.Text, "AGENTSERVICE")).Results!);
        Assert.NotEmpty((await Search(FileSearch.Text, "agentservice")).Results!);

        var masked = await Search(FileSearch.Text, "Démarré", mask: text => text.Replace("Démarré", "***"));
        Assert.Equal("this.title = '***';", Assert.Single(masked.Results!).Preview);
    }

    [Fact]
    public async Task Many_matches_are_cut_at_the_limit()
    {
        if (!GitAvailable)
            return;
        Git("init", "-q", "-b", "main");
        Write("many.txt", string.Concat(Enumerable.Repeat("needle\n", FileSearch.MaxResults + 50)));

        var listing = await Search(FileSearch.Text, "needle");

        Assert.True(listing.Truncated);
        Assert.Equal(FileSearch.MaxResults, listing.Results!.Count);
    }

    // --- References and definitions ---

    [Fact]
    public async Task References_are_the_whole_word_only()
    {
        if (!GitAvailable)
            return;
        Repository();

        var listing = await Search(FileSearch.References, "start");

        var places = listing.Results!.Select(r => $"{r.Path}:{r.Line}").ToList();
        Assert.Contains("src/app.ts:3", places);
        Assert.Contains("src/app-shell.ts:3", places);
        Assert.Contains("tools/start.py:1", places);
        // startFeature is another name; the 'start' string of new-feature.ts is the word
        Assert.Contains("src/new-feature.ts:1", places);
        Assert.Equal(1, places.Count(p => p.StartsWith("src/new-feature.ts")));
        Assert.DoesNotContain(places, p => p.StartsWith("Api/"));
    }

    [Fact]
    public async Task Definitions_are_the_lines_that_declare_the_symbol_those_of_the_same_language_first()
    {
        if (!GitAvailable)
            return;
        Repository();

        var fromTs = await Search(FileSearch.Definition, "start", from: "src/app-shell.ts");
        Assert.Null(fromTs.Error);
        Assert.Equal(["src/app.ts:3", "tools/start.py:1"], fromTs.Results!.Select(r => $"{r.Path}:{r.Line}"));

        var fromPy = await Search(FileSearch.Definition, "start", from: "tools/start.py");
        Assert.Equal("tools/start.py", fromPy.Results![0].Path);

        // The class, not where it is used nor the README that names it
        var service = await Search(FileSearch.Definition, "AgentService", from: "Api/Program.cs");
        var hit = Assert.Single(service.Results!);
        Assert.Equal(("Api/AgentService.cs", 3, 14), (hit.Path, hit.Line, hit.Column));
        var method = Assert.Single((await Search(FileSearch.Definition, "Start")).Results!);
        Assert.Equal(("Api/AgentService.cs", 5), (method.Path, method.Line));
    }

    [Theory]
    [InlineData("", "x")]
    [InlineData("text", "")]
    [InlineData("text", "   ")]
    [InlineData("definition", "two words")]
    [InlineData("references", "a.b")]
    [InlineData("unknown", "x")]
    public async Task A_query_the_search_does_not_take_is_refused(string kind, string query)
    {
        var listing = await Search(kind, query);
        Assert.Equal(FileSearch.InvalidQuery, listing.Error);
        Assert.Equal(FileSearch.InvalidQuery, (await Search(FileSearch.Text, new string('a', FileSearch.MaxQueryLength + 1))).Error);
    }

    [Theory]
    // C#, Java, Dart...: a type before the name
    [InlineData(".cs", "Start", "    public async Task<int> Start(int id)", true)]
    [InlineData(".cs", "Name", "    public string Name { get; init; }", true)]
    [InlineData(".cs", "Count", "    private readonly int Count = 3;", true)]
    [InlineData(".cs", "AgentService", "public sealed class AgentService : IAgentService", true)]
    [InlineData(".cs", "Status", "public enum Status { Ok, Failed }", true)]
    [InlineData(".cs", "Start", "        return Start(id);", false)]
    [InlineData(".cs", "Start", "        await service.Start(1);", false)]
    [InlineData(".cs", "AgentService", "        var service = new AgentService(repo);", false)]
    [InlineData(".cs", "Count", "        if (x == Count) return;", false)]
    [InlineData(".java", "run", "  public void run() {", true)]
    [InlineData(".go", "Serve", "func (s *Server) Serve(addr string) error {", true)]
    [InlineData(".go", "Server", "type Server struct {", true)]
    [InlineData(".rs", "parse", "pub fn parse(input: &str) -> Result<Ast> {", true)]
    [InlineData(".c", "MAX_SIZE", "#define MAX_SIZE 1024", true)]
    [InlineData(".php", "name", "    private $name;", true)]
    // TypeScript, JavaScript: the name, then its type
    [InlineData(".ts", "agentId", "  agentId = input.required<string>();", true)]
    [InlineData(".ts", "files", "  protected files = inject(CmuxFilesService);", true)]
    [InlineData(".ts", "label", "  @Input() label: string = '';", true)]
    [InlineData(".ts", "refresh", "  protected refresh(): void {", true)]
    [InlineData(".ts", "load", "  async load(agentId: string, path: string, force = false): Promise<void> {", true)]
    [InlineData(".ts", "fileMention", "export function fileMention(cli: string): string | null {", true)]
    [InlineData(".ts", "GIT_STATE", "export const GIT_STATE: Record<string, string> = {", true)]
    [InlineData(".ts", "AgentFile", "export interface AgentFile {", true)]
    [InlineData(".ts", "refresh", "    this.refresh();", false)]
    [InlineData(".ts", "refresh", "    refresh();", false)]
    [InlineData(".ts", "load", "    if (load(x)) return;", false)]
    [InlineData(".ts", "load", "    // load the folder", false)]
    // Python, Ruby, CSS, shell
    [InlineData(".py", "start", "async def start(self):", true)]
    [InlineData(".py", "TIMEOUT", "TIMEOUT = 10", true)]
    [InlineData(".py", "start", "    start()", false)]
    [InlineData(".py", "start", "# def start(): old", false)]
    [InlineData(".rb", "name", "  attr_reader :id, :name", true)]
    [InlineData(".scss", "file-head", ".file-head {", true)]
    [InlineData(".scss", "accent", "$accent: #c80;", true)]
    [InlineData(".scss", "file-head", "  @extend .file-head;", false)]
    [InlineData(".sh", "deploy", "deploy() {", true)]
    public void A_line_declares_a_symbol_by_the_patterns_of_its_language(string extension, string symbol, string line, bool declares)
    {
        var family = FileSearch.FamilyOf("file" + extension)!.Value;
        Assert.Equal(declares, !FileSearch.IsComment(line, family) && FileSearch.DeclarationPattern(family, symbol).IsMatch(line));
    }

    [Fact]
    public void A_file_that_declares_nothing_has_no_family()
    {
        Assert.Null(FileSearch.FamilyOf("README.md"));
        Assert.Null(FileSearch.FamilyOf("data.json"));
        Assert.Equal(FileSearch.LanguageFamily.Script, FileSearch.FamilyOf("src/app.component.ts"));
    }

    [Fact]
    public void A_long_line_is_cut_around_the_match_and_the_column_counts_characters()
    {
        var line = new string('x', 300) + "needle" + new string('y', 300);
        var preview = FileSearch.Preview(line, 301, null);
        Assert.Contains("needle", preview);
        Assert.StartsWith("…", preview);
        Assert.EndsWith("…", preview);
        Assert.Equal(FileSearch.MaxPreviewChars + 2, preview.Length);

        Assert.Equal(4, FileSearch.CharColumn("éé needle", 6));
        Assert.Equal(1, FileSearch.CharColumn("needle", 1));
    }
}

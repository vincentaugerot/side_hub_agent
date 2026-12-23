using System.Diagnostics;
using System.Text.Json.Nodes;

namespace SideHub.Agent.Lsp;

/// <summary>A language server the code explorer can start (side_hub explorer design, lot 4).</summary>
/// <param name="Id">What SideHub asks for in <c>lsp.open</c>.</param>
/// <param name="Command">The program looked up on the PATH: SideHub's « Langages » view checks it with
/// <c>prerequisites.check</c> and offers to install it.</param>
public sealed record LspServerSpec(string Id, string Command);

/// <summary>
/// The language servers of the code explorer, in the order of the design: TypeScript and JavaScript, Angular templates,
/// C#, Dart and Flutter. Each runs in the folder of the place, read only: SideHub relays only the requests that navigate.
/// </summary>
public static class LspCatalog
{
    public const string TypeScript = "typescript";
    public const string Angular = "angular";
    public const string CSharp = "csharp";
    public const string Dart = "dart";

    public static readonly IReadOnlyList<LspServerSpec> Servers =
    [
        new(TypeScript, "typescript-language-server"),
        new(Angular, "ngserver"),
        new(CSharp, "csharp-ls"),
        new(Dart, "dart"),
    ];

    public static LspServerSpec? Find(string? id) => Servers.FirstOrDefault(s => s.Id == id);

    /// <summary>The arguments of a server found at <paramref name="program"/>, started in <paramref name="directory"/>.</summary>
    public static IReadOnlyList<string> Arguments(LspServerSpec server, string program, string directory) => server.Id switch
    {
        TypeScript => ["--stdio"],
        // The project's own TypeScript and Angular language service first, then the ones installed with the server
        Angular => AngularArguments(program, directory),
        CSharp => FindSolution(directory) is { } solution ? ["--solution", solution] : [],
        Dart => ["language-server", "--protocol=lsp", "--client-id=sidehub.explorer", "--client-version=1"],
        _ => [],
    };

    private static IReadOnlyList<string> AngularArguments(string program, string directory)
    {
        var probes = string.Join(',', new[] { directory }.Concat(GlobalNodeModules(program)).Distinct());
        return ["--stdio", "--tsProbeLocations", probes, "--ngProbeLocations", probes];
    }

    /// <summary>
    /// What a server is told in <c>initialize</c> besides the folder. typescript-language-server: no syntax-only server
    /// (it answers a definition before the project is loaded, with the import line instead of the declaration), and the
    /// TypeScript installed with it (<c>npm install -g typescript-language-server typescript@6</c>, the last release
    /// with <c>tsserver.js</c>) when the project has none.
    /// </summary>
    public static JsonObject? InitializationOptions(LspServerSpec server, string? program)
    {
        if (server.Id != TypeScript)
            return null;
        var tsserver = new JsonObject { ["useSyntaxServer"] = "never" };
        if (program is not null && GlobalNodeModules(program).Select(dir => Path.Combine(dir, "typescript", "lib", "tsserver.js")).FirstOrDefault(File.Exists) is { } fallback)
            tsserver["fallbackPath"] = fallback;
        return new JsonObject { ["tsserver"] = tsserver };
    }

    /// <summary>
    /// Where npm put the packages installed with a program it installed globally: the <c>node_modules</c> folder its link
    /// points into (<c>/usr/lib/node_modules/@angular/language-server/bin/ngserver</c>), else the ones next to it
    /// (<c>%APPDATA%\npm\node_modules</c>, <c>~/.local/lib/node_modules</c>).
    /// </summary>
    public static IEnumerable<string> GlobalNodeModules(string program)
    {
        var found = new List<string>();
        try
        {
            var target = File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program;
            for (var dir = Path.GetDirectoryName(target); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                if (Path.GetFileName(dir) == "node_modules")
                {
                    found.Add(dir);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (Path.GetDirectoryName(program) is { } bin)
        {
            found.Add(Path.Combine(bin, "node_modules"));
            found.Add(Path.GetFullPath(Path.Combine(bin, "..", "lib", "node_modules")));
        }
        return found.Where(Directory.Exists).Distinct();
    }

    /// <summary>
    /// The solution csharp-ls loads, relative to <paramref name="directory"/>: the only one at its top, else the only
    /// one a folder below (<c>backend/SideHub.sln</c>); null lets csharp-ls look for itself.
    /// </summary>
    public static string? FindSolution(string directory)
    {
        static string[] Solutions(string dir)
        {
            try
            {
                return Directory.EnumerateFiles(dir)
                    .Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }
        // A folder holding both a .sln and a .slnx of the same solution counts it once (the .sln)
        static string[] Distinct(string[] files) => files
            .GroupBy(f => Path.ChangeExtension(f, null), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(f => f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)).First())
            .ToArray();

        var top = Distinct(Solutions(directory));
        if (top.Length > 0)
            return top.Length == 1 ? Path.GetFileName(top[0]) : null;
        string[] subfolders;
        try
        {
            subfolders = Directory.EnumerateDirectories(directory)
                .Where(d => Path.GetFileName(d) is var name && !name.StartsWith('.') && name is not ("node_modules" or "bin" or "obj"))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var below = subfolders.SelectMany(d => Distinct(Solutions(d))).ToArray();
        return below.Length == 1 ? Path.GetRelativePath(directory, below[0]).Replace('\\', '/') : null;
    }

    /// <summary>
    /// How to start <paramref name="server"/> in <paramref name="directory"/>, or null when its program is not found. On
    /// Unix, a program the daemon's PATH lacks is started by a login shell, whose profile may add its folder (nvm,
    /// ~/.dotnet/tools), as <c>prerequisites.check</c> finds it. On Windows, the registry PATH counts too, and an npm
    /// shim (<c>.cmd</c>) runs through cmd.exe.
    /// </summary>
    public static ProcessStartInfo? StartInfo(LspServerSpec server, string directory)
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            var path = WindowsPath.WithRegistry(Environment.GetEnvironmentVariable("PATH") ?? "");
            if (Resolve(server) is not { } program)
                return null;
            var arguments = Arguments(server, program, directory);
            if (Path.GetExtension(program).ToLowerInvariant() is ".cmd" or ".bat")
            {
                if (ExecutableResolver.Resolve("cmd.exe") is not { } cmd)
                    return null;
                // /s: cmd.exe takes the line between the outer quotes as it is
                psi = new ProcessStartInfo(cmd)
                {
                    Arguments = "/d /s /c \"" + string.Join(' ', new[] { program }.Concat(arguments).Select(QuoteForCmd)) + "\"",
                };
            }
            else
            {
                psi = new ProcessStartInfo(program);
                foreach (var argument in arguments)
                    psi.ArgumentList.Add(argument);
            }
            psi.Environment["PATH"] = path;
        }
        else if (Resolve(server) is { } program)
        {
            psi = new ProcessStartInfo(program);
            foreach (var argument in Arguments(server, program, directory))
                psi.ArgumentList.Add(argument);
        }
        else
        {
            var shell = Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } s && File.Exists(s) ? s
                : File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
            // The program and its arguments as positional parameters: nothing is read by the shell
            psi = new ProcessStartInfo(shell) { ArgumentList = { "-lc", "exec \"$0\" \"$@\"", server.Command } };
            foreach (var argument in Arguments(server, server.Command, directory))
                psi.ArgumentList.Add(argument);
        }
        if (server.Id == CSharp && !OperatingSystem.IsWindows())
            AddDotnetRoot(psi.Environment, ExecutableResolver.Resolve("dotnet"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        psi.WorkingDirectory = directory;
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        return psi;
    }

    /// <summary>
    /// csharp-ls is a .NET global tool: with .NET in a folder of its own (<c>~/.dotnet</c>, dotnet-install.sh), it only
    /// finds the runtime through <c>DOTNET_ROOT</c>, which <c>.bashrc</c> exports but a daemon started by systemd lacks.
    /// The folder is the one of <paramref name="dotnet"/> (the program found on the PATH, its link followed), else
    /// <c>~/.dotnet</c>; a value already set is kept, and nothing is set when neither holds a runtime.
    /// </summary>
    public static void AddDotnetRoot(IDictionary<string, string?> environment, string? dotnet, string home)
    {
        if (environment.TryGetValue("DOTNET_ROOT", out var known) && !string.IsNullOrEmpty(known))
            return;
        string? target = null;
        try
        {
            if (dotnet is not null)
                target = File.ResolveLinkTarget(dotnet, returnFinalTarget: true)?.FullName ?? dotnet;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var root = new[] { Path.GetDirectoryName(target), Path.Combine(home, ".dotnet") }
            .FirstOrDefault(dir => dir is not null && Directory.Exists(Path.Combine(dir, "host", "fxr")));
        if (root is not null)
            environment["DOTNET_ROOT"] = root;
    }

    /// <summary>Where the server's program is, from the daemon's PATH (and on Windows the registry's); null when it is not there.</summary>
    public static string? Resolve(LspServerSpec server) => OperatingSystem.IsWindows()
        ? ResolveOnWindows(server.Command, WindowsPath.WithRegistry(Environment.GetEnvironmentVariable("PATH") ?? ""))
        : ExecutableResolver.Resolve(server.Command);

    private static string? ResolveOnWindows(string command, string path)
    {
        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") is { Length: > 0 } pathExt ? pathExt : ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var extension in extensions)
        {
            if (ExecutableResolver.ResolveWindows(command + extension.ToLowerInvariant(), path, [], File.Exists) is { } found)
                return found;
        }
        return null;
    }

    private static string QuoteForCmd(string value) =>
        value.Length > 0 && value.IndexOfAny([' ', '\t', '&', '(', ')', '^', ',', ';']) < 0 ? value : "\"" + value + "\"";
}

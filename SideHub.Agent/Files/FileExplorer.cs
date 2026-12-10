using System.Text;

namespace SideHub.Agent.Files;

/// <summary>An entry of a folder as the explorer lists it (<see cref="FileExplorer.List"/>).</summary>
/// <param name="Kind"><see cref="FileExplorer.File"/>, <see cref="FileExplorer.Folder"/> or <see cref="FileExplorer.Link"/> (listed, never followed).</param>
/// <param name="Size">Bytes, for a file only.</param>
/// <param name="Git">What git says of it (<see cref="GitStatus"/>), null when unchanged or unknown.</param>
/// <param name="Ignored">Ignored by git: shown greyed.</param>
public sealed record FileEntry(string Name, string Kind, long? Size, string? Git, bool Ignored);

/// <summary>The entries of a folder, or why it could not be listed (<see cref="Error"/>).</summary>
public sealed record FolderListing(IReadOnlyList<FileEntry>? Entries, bool Truncated, string? Error);

/// <summary>A file read for the explorer: its text, an image as base64, or why its content is not sent (<see cref="Error"/>).</summary>
/// <param name="Encoding">"text" or "base64" (an image, <see cref="MimeType"/> says which).</param>
/// <param name="Size">Bytes on disk; known even when the content is not sent (too large, binary, sensitive).</param>
public sealed record FileContent(string? Content, string? Encoding, string? MimeType, long? Size, DateTime? ModifiedAt, string? Error);

/// <summary>
/// The code explorer of the Agents page (side_hub docs/plans/2026-12-10-explorateur-de-code-design.md): lists a folder
/// and reads a file below the root of a place (a terminal's repository, or the agent's folder), read only. Everything
/// is visible, as in a local editor, ignored files included, except <c>.git</c>, whose config can hold a token in a
/// remote's URL. No link is ever followed, a folder is listed only when it is opened (one level), and a file that may
/// hold secrets is read only when the person asked for it (<c>reveal</c>). Who asks may already open a terminal on this
/// agent: the rules keep the explorer to what it is for, they are not a security boundary of their own.
/// Plain .NET and git, no shell: the same code on Linux, macOS and Windows.
/// </summary>
public static class FileExplorer
{
    public const int MaxEntries = 5000;
    public const int MaxFileBytes = 1024 * 1024;

    public const string File = "file";
    public const string Folder = "folder";
    public const string Link = "link";

    // Why a folder or a file is not sent
    /// <summary>The terminal named as the place is gone: the panel offers the agent's folder.</summary>
    public const string NoPlace = "no-place";
    public const string InvalidPath = "invalid-path";
    public const string NotFound = "not-found";
    public const string NotAFolder = "not-a-folder";
    public const string NotAFile = "not-a-file";
    public const string IsLink = "link";
    public const string TooLarge = "too-large";
    public const string Binary = "binary";
    public const string Sensitive = "sensitive";
    public const string Unreadable = "unreadable";

    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
        [".ico"] = "image/x-icon",
    };

    /// <summary>
    /// <paramref name="path"/> as segments below the root ("" is the root itself), or null when it is not a path
    /// the explorer takes: absolute, leaving the root, through <c>.git</c>, or with a character a name cannot have.
    /// </summary>
    public static string[]? Segments(string? path)
    {
        if (path is null)
            return null;
        var text = path.Trim().Replace('\\', '/');
        if (text.Contains('\0') || text.StartsWith('/') || System.IO.Path.IsPathRooted(text))
            return null;
        var segments = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or ".." || string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase))
                return null;
            // A drive or an alternate data stream on Windows; a name of the folder elsewhere
            if (OperatingSystem.IsWindows() && segment.Contains(':'))
                return null;
        }
        return segments;
    }

    /// <summary>
    /// A file that may hold secrets, by its name: read only when the person asks for it. <c>.env</c> and its variants
    /// (not the examples a repository commits), keys and certificates, credentials of package managers and clouds.
    /// </summary>
    public static bool IsSensitive(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower == ".env" || lower.StartsWith(".env.") || lower.EndsWith(".env"))
            return !(lower.EndsWith(".example") || lower.EndsWith(".sample") || lower.EndsWith(".template") || lower.EndsWith(".dist"));
        return lower is "id_rsa" or "id_dsa" or "id_ecdsa" or "id_ed25519" or ".npmrc" or ".netrc" or "_netrc" or ".pypirc"
                   or ".git-credentials" or ".htpasswd"
               || lower.StartsWith("credentials") || lower.StartsWith("secrets.") || lower.StartsWith("secret.")
               || System.IO.Path.GetExtension(lower) is ".pem" or ".key" or ".p12" or ".pfx" or ".jks" or ".keystore" or ".tfvars"
                   or ".ppk" or ".kdbx";
    }

    /// <summary>
    /// Walks <paramref name="segments"/> below <paramref name="realRoot"/> without following a link: the full path, or
    /// why it cannot be reached (<see cref="NotFound"/>, <see cref="IsLink"/>).
    /// </summary>
    private static (string? Path, FileSystemInfo? Info, string? Error) Walk(string realRoot, string[] segments)
    {
        var current = realRoot;
        FileSystemInfo? info = null;
        for (var i = 0; i < segments.Length; i++)
        {
            current = System.IO.Path.Combine(current, segments[i]);
            info = new FileInfo(current);
            if (info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                return (null, null, IsLink);
            if (info.Exists)
            {
                // A file on the way: nothing below it
                if (i < segments.Length - 1)
                    return (null, null, NotFound);
                continue;
            }
            info = new DirectoryInfo(current);
            if (!info.Exists)
                return (null, null, NotFound);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return (null, null, IsLink);
        }
        return (current, info, null);
    }

    /// <summary>The entries of <paramref name="path"/> below <paramref name="root"/>, folders first, then by name.</summary>
    /// <param name="git">What git says below the root (<see cref="GitStatus"/>), null outside a repository or when git did not answer.</param>
    public static FolderListing List(string root, string? path, GitStatus? git)
    {
        if (Segments(path) is not { } segments)
            return new(null, false, InvalidPath);
        try
        {
            var realRoot = PathConfinement.RealPath(root);
            if (!Directory.Exists(realRoot))
                return new(null, false, NotFound);
            var (_, info, error) = segments.Length == 0 ? (realRoot, new DirectoryInfo(realRoot), (string?)null) : Walk(realRoot, segments);
            if (error is not null)
                return new(null, false, error);
            if (info is not DirectoryInfo directory)
                return new(null, false, NotAFolder);

            var relative = string.Join('/', segments);
            var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
            var entries = new List<FileEntry>();
            var truncated = false;
            foreach (var item in directory.EnumerateFileSystemInfos("*", options))
            {
                if (string.Equals(item.Name, ".git", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (entries.Count == MaxEntries)
                {
                    truncated = true;
                    break;
                }
                var link = item.LinkTarget is not null || item.Attributes.HasFlag(FileAttributes.ReparsePoint);
                var kind = link ? Link : item is DirectoryInfo ? Folder : File;
                var childPath = relative.Length == 0 ? item.Name : relative + "/" + item.Name;
                var state = git?.Of(childPath, kind == Folder);
                entries.Add(new FileEntry(item.Name, kind, kind == File ? SafeLength(item) : null, state?.Status, state?.Ignored ?? false));
            }
            entries.Sort((a, b) =>
            {
                var folders = (b.Kind == Folder).CompareTo(a.Kind == Folder);
                if (folders != 0)
                    return folders;
                var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                return byName != 0 ? byName : string.CompareOrdinal(a.Name, b.Name);
            });
            return new(entries, truncated, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(null, false, Unreadable);
        }
    }

    private static long? SafeLength(FileSystemInfo item)
    {
        try { return ((FileInfo)item).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// <paramref name="path"/> below <paramref name="root"/>: its text (UTF-8, masked by <paramref name="mask"/>), an
    /// image as base64, or why its content is not sent. Size and modification time come with every answer about a file
    /// that exists.
    /// </summary>
    /// <param name="reveal">The person asked to see a file that may hold secrets (<see cref="IsSensitive"/>).</param>
    /// <param name="mask">Masks the workspace's secrets in the text; null when there are none.</param>
    public static FileContent Read(string root, string? path, bool reveal, Func<string, string>? mask)
    {
        if (Segments(path) is not { Length: > 0 } segments)
            return Failure(InvalidPath);
        try
        {
            var realRoot = PathConfinement.RealPath(root);
            var (_, info, error) = Walk(realRoot, segments);
            if (error is not null)
                return Failure(error);
            if (info is not FileInfo file)
                return Failure(NotAFile);
            var name = segments[^1];
            var relative = string.Join('/', segments);

            // Opened without following a link at any step: a link put in place since the walk is refused too
            using var stream = ConfinedFile.Open(realRoot, relative, FileMode.Open, FileAccess.Read);
            var size = stream.Length;
            var modifiedAt = file.LastWriteTimeUtc;
            FileContent Refused(string why) => new(null, null, null, size, modifiedAt, why);

            if (IsSensitive(name) && !reveal)
                return Refused(Sensitive);
            if (size > MaxFileBytes)
                return Refused(TooLarge);
            var bytes = new byte[size];
            stream.ReadExactly(bytes);

            if (ImageTypes.TryGetValue(System.IO.Path.GetExtension(name), out var mimeType))
                return new(Convert.ToBase64String(bytes), "base64", mimeType, size, modifiedAt, null);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
                return Refused(Binary);
            var text = new UTF8Encoding(false).GetString(bytes);
            if (text.StartsWith('﻿'))
                text = text[1..];
            return new(mask is null ? text : mask(text), "text", null, size, modifiedAt, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Failure(NotFound);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return Failure(Unreadable);
        }
    }

    private static FileContent Failure(string error) => new(null, null, null, null, null, error);
}

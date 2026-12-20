namespace MudMaps.Server.Tests.Components;

using MudMaps.Server.Components;

/// <summary>
/// Reads a clone on the read-only mount (design 1.6): the branch commit from <c>.git</c> as plain file reads, with no
/// git binary and no writes, and the library files of the working tree. Symbolic links are never followed, and
/// nothing outside the clone's directory is opened. Every path comes from the manifest, never from a request.
/// </summary>
public static class WorkingTree
{
    public sealed record Head(string Branch, string Commit);

    /// <summary>The checked-out branch and its commit, or null when the clone's <c>.git</c> cannot be read as expected.</summary>
    public static Head? ReadHead(string repoDir)
    {
        var git = Path.Combine(repoDir, ".git");
        if (!Directory.Exists(git) || IsLink(git)) return null;
        var head = ReadSmall(Path.Combine(git, "HEAD"));
        if (head is null) return null;
        head = head.Trim();
        if (UpstreamText.Sha(head) is { } detached) return new Head("HEAD", detached);
        const string prefix = "ref: refs/heads/";
        if (!head.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var branch = head[prefix.Length..];
        if (!SafeRef(branch)) return null;
        var loose = ReadSmall(Path.Combine(git, "refs", "heads", branch));
        if (loose is not null && UpstreamText.Sha(loose.Trim()) is { } sha) return new Head(branch, sha);
        var packed = ReadSmall(Path.Combine(git, "packed-refs"), 64 * 1024 * 1024);
        if (packed is null) return null;
        foreach (var line in packed.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            if (l.EndsWith(" refs/heads/" + branch, StringComparison.Ordinal) && UpstreamText.Sha(l[..40]) is { } p) return new Head(branch, p);
        }
        return null;
    }

    // A branch name made of safe path segments: no "..", no absolute path, no odd characters.
    private static bool SafeRef(string name)
    {
        if (name.Length is 0 or > 200) return false;
        foreach (var seg in name.Split('/'))
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.StartsWith('.')) return false;
            if (!seg.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
        }
        return true;
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;

    private static string? ReadSmall(string path, int max = 4096)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.LinkTarget is not null || fi.Length > max) return null;
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The library files of the working tree: <c>.cs</c>, <c>.razor</c>, <c>.csproj</c> and <c>.props</c> under the
    /// library paths, the <c>.props</c> files in the directories above them, and the root licence files. A file over
    /// <paramref name="maxFileBytes"/> is reported in <paramref name="failures"/> instead of read. With
    /// <paramref name="projectFilesOnly"/>, only the <c>.csproj</c> and <c>.props</c> files are read: what
    /// <see cref="ProjectFacts"/> needs, without reading the sources (cross-review finding 8).
    /// <para>
    /// Nothing that could hold an input is skipped silently (cross-review F4, the inputs rule in <see cref="Certainty"/>):
    /// a library path that is missing, a directory that cannot be listed, a link (never followed) and a directory deeper
    /// than <see cref="MaxFolderDepth"/> are each reported in <paramref name="failures"/>. The generated folders
    /// (<c>bin</c>, <c>obj</c>, <c>node_modules</c>, <c>.git</c>, <c>graphify-out</c>) are not inputs and are not entered.
    /// </para>
    /// </summary>
    public static IEnumerable<SourceFile> Files(string repoDir, IReadOnlyList<string> libraryPaths, int maxFileBytes, ICollection<FileFailure>? failures,
        bool projectFilesOnly = false)
    {
        var root = Path.GetFullPath(repoDir);
        // Root licence files.
        foreach (var f in projectFilesOnly ? [] : Entries(root, root, recurse: false, failures, LicenseDetector.IsLicenseFile))
        {
            if (Read(f, maxFileBytes, f.Name, failures) is { } lic) yield return lic;
        }
        // .props in the directories from the root down to each library path.
        var dirs = new HashSet<string>(StringComparer.Ordinal) { "" };
        foreach (var lib in libraryPaths)
        {
            var parts = lib.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 1; i < parts.Length; i++) dirs.Add(string.Join('/', parts[..i]));
        }
        foreach (var dir in dirs.Order(StringComparer.Ordinal))
        {
            var abs = dir.Length == 0 ? root : Path.Combine(root, dir);
            // A directory above a library path that is missing holds no input; a link to one is not followed.
            if (!Directory.Exists(abs)) continue;
            if (IsLink(abs))
            {
                failures?.Add(new FileFailure(dir, "is a link, not read"));
                continue;
            }
            foreach (var f in Entries(root, abs, recurse: false, failures, n => n.EndsWith(".props", StringComparison.OrdinalIgnoreCase)))
            {
                var rel = dir.Length == 0 ? f.Name : dir + "/" + f.Name;
                if (Read(f, maxFileBytes, rel, failures) is { } sf) yield return sf;
            }
        }
        foreach (var lib in libraryPaths)
        {
            var abs = Path.GetFullPath(Path.Combine(root, lib));
            if (!abs.StartsWith(root + "/", StringComparison.Ordinal) && abs != root) continue;
            var relLib = lib.Trim('/');
            if (!Directory.Exists(abs))
            {
                failures?.Add(new FileFailure(relLib, "library path is missing"));
                continue;
            }
            if (IsLink(abs))
            {
                failures?.Add(new FileFailure(relLib, "is a link, not read"));
                continue;
            }
            foreach (var f in Entries(root, abs, recurse: true, failures, n => Kept(n) && (!projectFilesOnly || IsProjectFile(n))))
            {
                var rel = Path.GetRelativePath(root, f.FullName).Replace('\\', '/');
                if (Read(f, maxFileBytes, rel, failures) is { } sf) yield return sf;
            }
        }
    }

    /// <summary>The deepest folder below a library path that is read; one deeper is reported, not read.</summary>
    public const int MaxFolderDepth = 32;

    /// <summary>The file kinds the table builder reads.</summary>
    public static bool Kept(string name) => SourceKinds.Kept(name);

    private static bool IsProjectFile(string name) =>
        name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".props", StringComparison.OrdinalIgnoreCase);

    private static bool Generated(string name) => name is "bin" or "obj" or "node_modules" or ".git" or "graphify-out";

    /// <summary>
    /// The files <paramref name="wanted"/> keeps in <paramref name="dir"/> (and below it with <paramref name="recurse"/>),
    /// with an explicit work list. Links are never followed: a link that a wanted name or a folder could be read through is
    /// reported, as are folders that cannot be listed or are too deep.
    /// </summary>
    private static List<FileInfo> Entries(string root, string dir, bool recurse, ICollection<FileFailure>? failures, Func<string, bool> wanted)
    {
        string Rel(string full) => Path.GetRelativePath(root, full).Replace('\\', '/');
        var result = new List<FileInfo>();
        var work = new Stack<(DirectoryInfo Dir, int Depth)>();
        work.Push((new DirectoryInfo(dir), 0));
        while (work.Count > 0)
        {
            var (d, depth) = work.Pop();
            FileSystemInfo[] items;
            try
            {
                items = d.GetFileSystemInfos();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                failures?.Add(new FileFailure(Rel(d.FullName), "directory could not be listed"));
                continue;
            }
            foreach (var i in items)
            {
                var link = i.LinkTarget is not null || (i.Attributes & FileAttributes.ReparsePoint) != 0;
                if (i is DirectoryInfo sub)
                {
                    if (!recurse || Generated(sub.Name)) continue;
                    if (link) failures?.Add(new FileFailure(Rel(sub.FullName), "is a link, not read"));
                    else if (depth + 1 > MaxFolderDepth) failures?.Add(new FileFailure(Rel(sub.FullName), "nested too deep in folders"));
                    else work.Push((sub, depth + 1));
                }
                else if (i is FileInfo f && wanted(f.Name))
                {
                    if (link) failures?.Add(new FileFailure(Rel(f.FullName), "is a link, not read"));
                    else result.Add(f);
                }
            }
        }
        result.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
        return result;
    }

    private static SourceFile? Read(FileInfo f, int max, string rel, ICollection<FileFailure>? failures)
    {
        try
        {
            if (f.LinkTarget is not null) return null;
            if (f.Length > max)
            {
                failures?.Add(new FileFailure(rel, "over the per-file size cap"));
                return null;
            }
            return new SourceFile(rel, File.ReadAllText(f.FullName));
        }
        catch (IOException)
        {
            failures?.Add(new FileFailure(rel, "could not be read"));
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            failures?.Add(new FileFailure(rel, "could not be read"));
            return null;
        }
    }
}

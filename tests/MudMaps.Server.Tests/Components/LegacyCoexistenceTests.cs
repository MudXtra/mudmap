using System.Security.Cryptography;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Coexistence, the generator half (design r2 §4 must 3, §8 item 5, §12.2): every 28981e2 generator path that touches the
/// table directory, run against a root that holds the new <c>t1-v2/</c>, leaves every byte, mode and mtime under it
/// unchanged. The driver half runs 28981e2's own driver.py (tools/tablegen/test_coexistence.py).
/// <para>The paths, as 28981e2 has them:</para>
/// <list type="bullet">
/// <item><c>TableFileIo.TryLockDirectory</c>, <c>DeleteLeftoverTemporaryFiles</c>, <c>WriteAtomic</c> (its size sum and
/// rename), <c>Delete</c> and <c>ReadBounded</c>: these string-path members are unchanged on this branch (only the identity
/// members of TableFileIo changed), so the test calls them as they are;</item>
/// <item><c>TableDirectory.LoadAll</c>'s directory access (28981e2 TableDirectory.cs 41, 45, 50) and the index clean-up of
/// <c>TableGenCommand.Index</c> (28981e2 Program.cs 336-344), which this branch replaced with handle calls: kept below as a
/// frozen copy of those lines.</item>
/// </list>
/// </summary>
public sealed class LegacyCoexistenceTests
{
    /// <summary>Frozen copies of the 28981e2 lines that enumerate or probe the directory (file names only; parsing elided).</summary>
    private static class Legacy28981e2
    {
        // TableDirectory.LoadAll, 28981e2 TableDirectory.cs 37-55 (the directory access, verbatim).
        public static List<string> LoadAll(string dir, IReadOnlyList<ManifestEntry> manifest)
        {
            var read = new List<string>();
            foreach (var e in manifest)
            {
                var name = TableFile.RepoFileName(e.Repo);
                if (!File.Exists(Path.Combine(dir, name))) continue;
                TableFileIo.ReadBounded(dir, name, TableFile.MaxTableBytes);
                read.Add(name);
            }
            var present = Directory.EnumerateFiles(dir, "*.api.json").Select(Path.GetFileName).OfType<string>().ToList();
            foreach (var n in present.Where(n => TableFile.ParseVersionFileName(manifest, n) is not null))
            {
                if (!File.Exists(Path.Combine(dir, n))) continue;
                TableFileIo.ReadBounded(dir, n, TableFile.MaxTableBytes);
                read.Add(n);
            }
            return read;
        }

        // TableGenCommand.Index's clean-up, 28981e2 Program.cs 334-345 (verbatim but for the elided parse state: every
        // loaded version file not kept is deleted, and every retained copy of a manifest name not kept).
        public static void IndexCleanup(string dir, IReadOnlyList<ManifestEntry> manifest, HashSet<string> keep, List<string> loaded)
        {
            string? RepoOf(string name) =>
                manifest.FirstOrDefault(e => TableFile.RepoFileName(e.Repo) == name)?.Repo ?? TableFile.ParseVersionFileName(manifest, name)?.Entry.Repo;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.api.json"))
            {
                if (!keep.Contains(f.Name) && TableFile.ParseVersionFileName(manifest, f.Name) is not null && loaded.Any(x => x == f.Name))
                    TableFileIo.Delete(dir, f.Name);
            }
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.api.json.*"))
            {
                if (TableFile.RetainedOf(f.Name) is { } of && RepoOf(of) is not null) TableFileIo.Delete(dir, f.Name);
            }
        }
    }

    private static Dictionary<string, (bool Dir, UnixFileMode Mode, DateTime MTime, string? Sha)> Snapshot(string top)
    {
        var all = new Dictionary<string, (bool, UnixFileMode, DateTime, string?)>(StringComparer.Ordinal);
        var di = new DirectoryInfo(top);
        all["."] = (true, File.GetUnixFileMode(top), di.LastWriteTimeUtc, null);
        foreach (var e in di.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(top, e.FullName);
            all[rel] = e is FileInfo f
                ? (false, File.GetUnixFileMode(f.FullName), f.LastWriteTimeUtc, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f.FullName))))
                : (true, File.GetUnixFileMode(e.FullName), e.LastWriteTimeUtc, null);
        }
        return all;
    }

    [Fact]
    public void The_28981e2_generator_paths_on_the_root_leave_t1_v2_unchanged()
    {
        var manifest = ComponentManifest.Default;
        var core = manifest[0];
        var repoName = TableFile.RepoFileName(core.Repo);
        var versionName = TableFile.VersionFileName(core.Repo, "1.0.0")!;
        var retained = TableFile.RetainedName(repoName, new string('a', 64));
        var temp = repoName + ".tmp-1-" + new string('0', 32);

        var root = Directory.CreateTempSubdirectory("mm-legacy-").FullName;
        var t = Path.Combine(root, "t1-v2");
        Directory.CreateDirectory(t);
        File.SetUnixFileMode(t, (UnixFileMode)Convert.ToInt32("755", 8));
        // The same names at the root (so every legacy path really acts) and inside t1-v2/ (which it must never touch).
        foreach (var dir in new[] { root, t })
        {
            foreach (var (name, text) in new[]
                     {
                         (repoName, "{\"repo\":1}"), (versionName, "{\"version\":1}"), (retained, "retained"), (temp, "{\"half"),
                         (TableFile.IndexName, "{}"), ("tablegen.state", "build 1\nsequence 1\n"), (TableFileIo.LockName, ""),
                     })
            {
                File.WriteAllText(Path.Combine(dir, name), text);
            }
        }
        Directory.CreateDirectory(Path.Combine(t, "nested"));
        File.WriteAllText(Path.Combine(t, "nested", versionName), "nested");
        var old = new DateTime(2020, 9, 13, 12, 26, 40, DateTimeKind.Utc);
        foreach (var e in new DirectoryInfo(t).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)) e.LastWriteTimeUtc = old;
        Directory.SetLastWriteTimeUtc(Path.Combine(t, "nested"), old);
        Directory.SetLastWriteTimeUtc(t, old);
        var before = Snapshot(t);

        // A table run's order, then an index run's (28981e2 Program.cs 56-80, 106-150, 286-345), all on the root.
        using (var held = TableFileIo.TryLockDirectory(root))
        {
            Assert.NotNull(held);
            Assert.Equal(1, TableFileIo.DeleteLeftoverTemporaryFiles(root));
            var loaded = Legacy28981e2.LoadAll(root, manifest);
            Assert.Contains(versionName, loaded);
            TableFileIo.WriteAtomic(root, "tablegen.state", "build 2\nsequence 2\n"u8.ToArray(), TableFile.MaxDirectoryBytes);
            TableFileIo.WriteAtomic(root, repoName, "{\"repo\":2}"u8.ToArray(), TableFile.MaxDirectoryBytes);
            TableFileIo.WriteAtomic(root, TableFile.IndexName, "{\"index\":2}"u8.ToArray(), TableFile.MaxDirectoryBytes);
            Legacy28981e2.IndexCleanup(root, manifest, [repoName], loaded);
        }
        // The legacy work happened at the root: the leftover, the version file and the retained copy are gone there.
        Assert.False(File.Exists(Path.Combine(root, temp)));
        Assert.False(File.Exists(Path.Combine(root, versionName)));
        Assert.False(File.Exists(Path.Combine(root, retained)));
        Assert.Equal("{\"repo\":2}", File.ReadAllText(Path.Combine(root, repoName)));

        Assert.Equal(before, Snapshot(t));
    }

    [Fact]
    public void The_28981e2_size_sum_counts_only_top_level_files()
    {
        // WriteAtomic's cap sums the root's own files; a large t1-v2/ does not push a legacy write over its cap.
        var root = Directory.CreateTempSubdirectory("mm-legacy-cap-").FullName;
        var t = Path.Combine(root, "t1-v2");
        Directory.CreateDirectory(t);
        File.WriteAllBytes(Path.Combine(t, "big.api.json"), new byte[4096]);
        TableFileIo.WriteAtomic(root, "a.api.json", new byte[100], 100);
        Assert.Equal(100, new FileInfo(Path.Combine(root, "a.api.json")).Length);
    }
}

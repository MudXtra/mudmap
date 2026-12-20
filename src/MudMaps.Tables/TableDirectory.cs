namespace MudMaps.Server.Components;

/// <summary>
/// Reads a table directory into a <see cref="TableStore"/> through the one TableFile reader (merrick:02399). The generator
/// reads the newest files this way before it builds a slot (an extension reads core's table, G8 (i)); the server reads the
/// files an index lists, each checked against its hash.
/// <para>The names a reader may open (sentinel:02395 F2, as sentinel:02403 section 2 records it), and no other:</para>
/// <list type="bullet">
/// <item><c>index.json</c>;</item>
/// <item>the names computed from the manifest: a repository file per manifest entry, and a version file per tag that
/// repository's own checked release record lists;</item>
/// <item>each computed name the index lists, followed by <c>.</c> and that index entry's own 64-hex hash: the kept copy of
/// the bytes the index lists (<see cref="TableFile.RetainedName"/>), read under the same cap and checked against the same
/// hash.</item>
/// </list>
/// Every one is opened through the folder's <see cref="TableDirectoryHandle"/> (fd-relative, no link followed, design r2
/// §12.2); none is taken from a file's content and no path string is resolved.
/// </summary>
public static class TableDirectory
{
    /// <summary>A file that was read and checked: its name, the hash of the bytes read and their length.</summary>
    public sealed record Read(string Name, string Sha256, long Bytes, ManifestEntry Entry, string? Tag);

    /// <summary>
    /// The result of reading a directory: the store, the files it came from, the names refused with a fixed reason, and the
    /// highest build number recorded by any file that parsed, refused at link or not: its own tables' and every dependency
    /// build they record (sentinel:02403 M9). The generator numbers new builds above it.
    /// </summary>
    public sealed record Result(TableStore Store, IReadOnlyList<Read> Files, IReadOnlyList<(string Name, string Reason)> Refused, long MaxBuildId = 0);

    /// <summary>
    /// Every computed file present in <paramref name="dir"/> (the generator): repository files first, then each read
    /// repository's version files present under a computed name.
    /// </summary>
    public static Result LoadAll(TableDirectoryHandle dir, IReadOnlyList<ManifestEntry> manifest)
    {
        var loaded = new List<(Read Read, TableFile.Loaded File)>();
        var refused = new List<(string, string)>();
        foreach (var e in manifest)
        {
            var name = TableFile.RepoFileName(e.Repo);
            if (!dir.FileExists(name)) continue;
            if (Try(dir, name, TableFile.MaxTableBytes, null, b => TableFile.ReadRepo(b, e), refused) is { } r)
                loaded.Add((new Read(name, r.Sha, r.Length, e, null), r.File));
        }
        var present = dir.RegularFiles().Select(f => f.Name).Where(n => n.EndsWith(".api.json", StringComparison.Ordinal)).ToList();
        foreach (var (read, file) in loaded.ToList())
        {
            foreach (var tag in Versions(present, manifest, read.Entry))
            {
                if (TableFile.VersionFileName(read.Entry.Repo, tag) is not { } vn || !dir.FileExists(vn)) continue;
                if (Try(dir, vn, TableFile.MaxTableBytes, null, b => TableFile.ReadVersion(b, read.Entry, tag), refused) is { } v)
                    loaded.Add((new Read(vn, v.Sha, v.Length, read.Entry, tag), v.File));
            }
        }
        return Finish(loaded, refused);
    }

    /// <summary>
    /// The files <paramref name="index"/> lists (the server). An entry whose name is not one computed from the manifest
    /// (a repository file, or a version file of a plain stable version of a manifest repository) is ignored; a file whose
    /// bytes do not hash to the entry, or that fails any check, is refused.
    /// </summary>
    public static Result LoadIndexed(TableDirectoryHandle dir, IReadOnlyList<ManifestEntry> manifest, TableFile.Index index, CancellationToken ct = default,
        long maxLoadBytes = TableFile.MaxLoadBytes)
    {
        var loaded = new List<(Read Read, TableFile.Loaded File)>();
        var refused = new List<(string, string)>();
        var entries = index.Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        // The bytes one load reads in total: past the directory's own cap the load is refused as a whole (sentinel:02400 M2).
        long total = 0;
        (TableFile.Loaded File, string Sha, long Length)? One(string name, TableFile.IndexEntry entry, Func<byte[], TableFile.Loaded> read)
        {
            // The load stops at the next file once its time limit passes (M1).
            ct.ThrowIfCancellationRequested();
            BeforeRead.Value?.Invoke(name, ct);
            var r = Try(dir, name, Math.Min(entry.Bytes, TableFile.MaxTableBytes), entry.Sha256, read, refused);
            if (r is { } x && (total += x.Length) > maxLoadBytes) throw new TableFileIo.RefusedException("load over its total size cap");
            return r;
        }
        foreach (var e in manifest)
        {
            var name = TableFile.RepoFileName(e.Repo);
            if (!entries.TryGetValue(name, out var entry)) continue;
            used.Add(name);
            if (One(name, entry, b => TableFile.ReadRepo(b, e)) is { } r)
                loaded.Add((new Read(name, r.Sha, r.Length, e, null), r.File));
        }
        foreach (var (read, file) in loaded.ToList())
        {
            foreach (var tag in Versions(entries.Keys, manifest, read.Entry))
            {
                if (TableFile.VersionFileName(read.Entry.Repo, tag) is not { } vn || !entries.TryGetValue(vn, out var entry)) continue;
                used.Add(vn);
                if (One(vn, entry, b => TableFile.ReadVersion(b, read.Entry, tag)) is { } v)
                    loaded.Add((new Read(vn, v.Sha, v.Length, read.Entry, tag), v.File));
            }
        }
        foreach (var other in index.Files.Where(f => !used.Contains(f.Name))) refused.Add((other.Name, "not a name computed from the manifest"));
        return Finish(loaded, refused, ct);
    }

    /// <summary>Called inside the read of each file, before it is parsed; tests fail one file there.</summary>
    internal static readonly AsyncLocal<Action<string>?> DuringRead = new();

    /// <summary>Called before each file a server load reads; tests hold a load there.</summary>
    internal static readonly AsyncLocal<Action<string, CancellationToken>?> BeforeRead = new();

    /// <summary>
    /// The versions of <paramref name="e"/> that have a file among <paramref name="names"/> (the directory for the generator,
    /// the index for the server): only names computed from the manifest with a plain stable version (sentinel:02407 N-6),
    /// never a path, in ordinal order and at most <see cref="TableFile.MaxList"/> of them. There are no GitHub tags to list
    /// them any more (merrick:02408); which of them the index keeps is <see cref="Used"/>'s rule.
    /// </summary>
    private static IEnumerable<string> Versions(IEnumerable<string> names, IReadOnlyList<ManifestEntry> manifest, ManifestEntry e) =>
        names.Select(n => TableFile.ParseVersionFileName(manifest, n)).Where(v => v is { } x && x.Entry.Repo == e.Repo).Select(v => v!.Value.Tag)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(TableFile.MaxList);

    internal static (TableFile.Loaded File, string Sha, long Length)? Try(TableDirectoryHandle dir, string name, long max, string? sha,
        Func<byte[], TableFile.Loaded> read, List<(string, string)> refused)
    {
        try
        {
            byte[]? bytes = null;
            string? hash = null;
            TableFileIo.RefusedException? first = null;
            try
            {
                bytes = dir.ReadBounded(name, max);
                hash = TableFile.Sha256(bytes);
            }
            catch (TableFileIo.RefusedException r)
            {
                first = r;
            }
            if (sha is not null && hash != sha)
            {
                // Replaced by a table run since this index was written (other bytes, or more than the entry's size): the
                // generator keeps the bytes the index lists under the retained name until its next index is in place, so
                // the last indexed set still loads (item 5). Read under the same cap and checked against the same hash.
                var kept = TableFile.RetainedName(name, sha);
                if (!dir.FileExists(kept)) throw first ?? new TableFileIo.RefusedException("hash does not match the index");
                bytes = dir.ReadBounded(kept, max);
                hash = TableFile.Sha256(bytes);
                if (hash != sha) throw new TableFileIo.RefusedException("hash does not match the index");
            }
            if (bytes is null || hash is null) throw first ?? new TableFileIo.RefusedException("could not be read");
            DuringRead.Value?.Invoke(name);
            return (read(bytes), hash, bytes.LongLength);
        }
        catch (TableFileIo.RefusedException r)
        {
            refused.Add((name, r.Message));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // An I/O or access failure, or any exception a check did not expect: that file only (sentinel:02400 R2).
            refused.Add((name, "could not be read"));
        }
        return null;
    }

    private static Result Finish(List<(Read Read, TableFile.Loaded File)> loaded, List<(string, string)> refused, CancellationToken ct = default)
    {
        var bad = new List<(ManifestEntry Entry, string? Tag)>();
        TableStore store;
        try
        {
            store = TableFile.Link(loaded.Select(x => x.File).ToList(), bad, ct);
        }
        catch (TableFileIo.RefusedException)
        {
            // A value Link checks (a pin twice) refuses the read as a whole: the caller keeps what it had.
            throw;
        }
        var files = new List<Read>();
        foreach (var (read, _) in loaded)
        {
            if (bad.Any(b => b.Entry.Repo == read.Entry.Repo && b.Tag == read.Tag)) refused.Add((read.Name, "tables it was built on are not loaded"));
            else files.Add(read);
        }
        return new Result(store, files, refused, loaded.SelectMany(x => BuildIds(x.File)).DefaultIfEmpty(0).Max());
    }

    /// <summary>Every build number a parsed file records: each table's own and each dependency's.</summary>
    private static IEnumerable<long> BuildIds(TableFile.Loaded f)
    {
        foreach (var t in new[] { f.Version?.Slot.Table })
        {
            if (t is null) continue;
            yield return t.BuildId;
            foreach (var d in t.Sources) yield return d.BuildId;
        }
    }

    /// <summary>
    /// The files an index lists (the generator's index command): every repository file, and the version files a
    /// repository's current release, its last published release and every loaded table's dependencies use.
    /// </summary>
    public static IReadOnlyList<Read> Used(Result r)
    {
        var s = r.Store;
        var keep = new HashSet<(string Repo, string? Tag)>();
        foreach (var f in r.Files.Where(f => f.Tag is null)) keep.Add((f.Entry.Repo, null));
        foreach (var (repo, info) in s.Releases)
        {
            if (info.Tag is { } t) keep.Add((repo, t));
        }
        foreach (var (repo, t) in s.LastRelease)
        {
            keep.Add((repo, t.Version));
        }
        var seen = new HashSet<ComponentTable>(ReferenceEqualityComparer.Instance);
        void Walk(ComponentTable t)
        {
            if (!seen.Add(t)) return;
            keep.Add((t.Repo, t.Version));
            foreach (var d in t.Dependencies) Walk(d);
        }
        // From the tables a repository publishes: its current release and its last release, then what they pin.
        var roots = s.Releases.Where(x => x.Value.Tag is not null).Select(x => s.Versions.GetValueOrDefault((x.Key, x.Value.Tag!)))
            .Concat(s.LastRelease.Values);
        foreach (var t in roots)
        {
            if (t is not null) Walk(t);
        }
        return r.Files.Where(f => keep.Contains((f.Entry.Repo, f.Tag))).ToList();
    }
}

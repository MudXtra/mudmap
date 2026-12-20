using Microsoft.Extensions.Options;
using MudMaps.Server.Components;

// The table generator's one-shot commands (merrick:02399). Each run does one thing and exits:
//   table --out DIR --repo OWNER/NAME --slot release|version [--version VERSION] [settings]
//   index --out DIR
// Every value comes from the arguments; nothing is read from the environment or taken from a file's content to decide
// what to run. A driver (any language) only starts these two commands and never writes the TableFile contract itself.
// There is no clone root and no branch slot (Ray 2026-11-29): every table comes from the commit a NuGet release names.

namespace MudMaps.Server.Components
{
    /// <summary>The entry point (no top-level statements, so no global <c>Program</c> type beside the server's).</summary>
    public static class TableGenMain
    {
        public static Task<int> Main(string[] args) => TableGenCommand.RunAsync(args, Console.Out, Console.Error, CancellationToken.None);
    }

    /// <summary>The one-shot commands; exit codes: 0 done, 1 usage, 2 unknown repository or version, 3 a write refused, 4 off.</summary>
    public static class TableGenCommand
    {
        public const int Ok = 0;
        public const int Usage = 1;
        public const int Unknown = 2;
        public const int Refused = 3;

        /// <summary>The most lines of "needs" output one run prints (bounded output, G6).</summary>
        public const int MaxNeedLines = 64;

        public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct,
            IReadOnlyList<ManifestEntry>? manifest = null)
        {
            manifest ??= ComponentManifest.Default;
            if (args.Length == 0) return Fail(stderr, "usage: table|index|lookup|--check-identity|--check-out ...");
            // The generator's own runtime identity (what it would stamp), read the same way the writer reads it. publish.sh
            // compares it with the pin's final record before anything is published (Codebringer cross-review bug 1).
            if (args[0] == "--check-identity")
            {
                if (args.Length != 1) return Fail(stderr, "usage: --check-identity takes no arguments");
                if (TableFileIo.BuildIdentity is not { } identity || TableFileIo.IdentityDir is not { } folder)
                    return Fail(stderr, "no build identity: this build carries no single valid table format version", Refused);
                stdout.WriteLine($"identity {identity}");
                stdout.WriteLine($"folder {folder}");
                return Ok;
            }
            // The --out walk alone, for the Q6 preflight (DESIGN-B r2 §4.5): the ancestor rule on every component, then the
            // folder's identity printed. It never reaches the lock, a create or a write: Open, fstat (inside Open), print,
            // dispose. Exit 0 when the walk passes, 3 when it is refused.
            if (args[0] == "--check-out")
            {
                if (args.Length != 2 || !args[1].StartsWith('/')) return Fail(stderr, "usage: --check-out <absolute path>");
                try
                {
                    using var walked = TableDirectoryHandle.Open(args[1], ownerRule: true);
                    stdout.WriteLine($"out walk passed: {walked.Identity.Dev}:{walked.Identity.Ino}");
                    return Ok;
                }
                catch (TableFileIo.RefusedException r)
                {
                    return Fail(stderr, $"--out refused: {r.Message}", Refused);
                }
            }
            // The lookup door has its own lock and its own directory. It must not take the table lock.
            if (args[0] == "lookup") return LookupBuilder.Command(args, stdout, stderr, ct);
            var opts = new Dictionary<string, string>(StringComparer.Ordinal);
            var flags = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 1; i < args.Length; i++)
            {
                var a = args[i];
                if (a is "--no-nuget-checks" or "--no-archive-fetch")
                {
                    flags.Add(a);
                    continue;
                }
                if (a is not ("--out" or "--repo" or "--slot" or "--version" or "--file-timeout-seconds") || i + 1 >= args.Length || opts.ContainsKey(a))
                    return Fail(stderr, "usage: unknown or repeated argument");
                opts[a] = args[++i];
            }
            if (!opts.TryGetValue("--out", out var outPath)) return Fail(stderr, "usage: --out must be an existing directory");
            // No identity in this build: nothing to stamp, so nothing is written (sentinel:02400 R1).
            if (TableFileIo.BuildIdentity is null || TableFileIo.IdentityDir is not { } identityDir)
                return Fail(stderr, "no build identity: this build carries no table format version; nothing written", Refused);
            if (args[0] is not ("table" or "index")) return Fail(stderr, "usage: table|index ...");
            // The --out rule (design r2 §4 must 3, §12.2): an absolute path whose final name is this build's own identity
            // folder, opened component by component from / with the ancestor rule (§13.0 as amended: a group-writable
            // component only in this process's own private group), the folder owned by this user and not writable by
            // group or other. Anything else exits 3 with nothing written.
            var trimmed = outPath.Length > 1 ? outPath.TrimEnd('/') : outPath;
            if (!trimmed.StartsWith('/') || Path.GetFileName(trimmed) != identityDir)
                return Fail(stderr, $"--out is not this build's own table folder {identityDir}; nothing written", Refused);
            TableDirectoryHandle dir;
            try
            {
                dir = TableDirectoryHandle.Open(trimmed, ownerRule: true);
            }
            catch (TableFileIo.RefusedException r)
            {
                return Fail(stderr, $"--out refused: {r.Message}; nothing written", Refused);
            }
            using (dir)
            {
                IDisposable? dirLock;
                try
                {
                    dir.RequireOwnedBySelf();
                    // One run at a time on a folder, for the whole run (sentinel:02400 R4): a second run exits 3 at once.
                    dirLock = dir.TryLock();
                }
                catch (TableFileIo.RefusedException r)
                {
                    return Fail(stderr, $"table directory not locked: {r.Message}; nothing written", Refused);
                }
                if (dirLock is null) return Fail(stderr, "another run holds the table directory; nothing written", Refused);
                using (dirLock)
                {
                    // Under the lock, before anything is written or any size cap computed: the temporary files of a run
                    // killed before its rename (no live run can own one now) go (sentinel:02400 R3).
                    try
                    {
                        var leftovers = dir.DeleteLeftoverTemporaryFiles();
                        if (leftovers > 0) stderr.WriteLine($"removed {leftovers} temporary files a stopped run left");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or TableFileIo.RefusedException)
                    {
                        return Fail(stderr, "temporary files a stopped run left could not be removed; nothing written", Refused);
                    }
                    return args[0] == "table" ? await TableAsync(opts, flags, dir, manifest, stdout, stderr, ct) : Index(dir, manifest, stderr);
                }
            }
        }

        private static int Fail(TextWriter stderr, string message, int code = Usage)
        {
            stderr.WriteLine(message);
            return code;
        }

        private static async Task<int> TableAsync(Dictionary<string, string> opts, HashSet<string> flags, TableDirectoryHandle dir,
            IReadOnlyList<ManifestEntry> manifest, TextWriter stdout, TextWriter stderr, CancellationToken ct)
        {
            if (!opts.TryGetValue("--repo", out var repo) || manifest.FirstOrDefault(m => m.Repo == repo) is not { } entry) return Fail(stderr, "unknown repository", Unknown);
            if (!opts.TryGetValue("--slot", out var slotText) || !Enum.TryParse<TableSlot>(slotText, ignoreCase: true, out var slot)
                || !string.Equals(slot.ToString(), slotText, StringComparison.OrdinalIgnoreCase))
                return Fail(stderr, "usage: --slot release|version");
            opts.TryGetValue("--version", out var tag);
            if (slot == TableSlot.Version != tag is not null) return Fail(stderr, "usage: --version goes with --slot version only");
            var options = new TableGenOptions
            {
                Enabled = true,
                NuGetChecksEnabled = !flags.Contains("--no-nuget-checks"),
                ArchiveFetchEnabled = !flags.Contains("--no-archive-fetch"),
            };
            if (opts.TryGetValue("--file-timeout-seconds", out var fts))
            {
                if (!int.TryParse(fts, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var secs) || secs is < 1 or > 600)
                    return Fail(stderr, "usage: --file-timeout-seconds 1..600");
                options.FileTimeoutSeconds = secs;
            }

            // The state of every repository as its files hold it, read through the one TableFile reader (G8 (i)).
            var loaded = TableDirectory.LoadAll(dir, manifest);
            foreach (var (name, reason) in loaded.Refused) stderr.WriteLine($"table file {name} not read: {reason}");
            // Build numbers above every number any parsed file records (its tables' own and their dependencies', a file refused
            // at link included, sentinel:02403 M9) and above the generator's own high-water mark, which survives a lost or
            // refused highest file (codebringer:02401 Medium 2): a lost mark and a lost highest file never reissue a number.
            var state = ReadState(dir, stderr);
            if (Math.Max(loaded.MaxBuildId, state.BuildId) >= MaxNumber) return Fail(stderr, "build numbers out of range; nothing written", Refused);
            TableBuilder.SeedBuildIds(Math.Max(loaded.MaxBuildId, state.BuildId) + 1);

            using var nugetClient = NuGetClient();
            using var codeload = CodeloadClient();
            // The frozen NuGet map is selectable by tests only (sentinel:02407 N-9): no argument, setting or file names one.
            INuGetSource nuget = NuGetSourceForTests.Value ?? new NuGetReader(nugetClient);
            var service = new ComponentTableService(Options.Create(options), nuget,
                new ArchiveFetcher(CodeloadForTests.Value ?? codeload, new ArchiveLimits { Timeout = TimeSpan.FromSeconds(options.ArchiveTimeoutSeconds) }),
                TimeProvider.System, new StderrLogger<ComponentTableService>(stderr))
            {
                Manifest = manifest,
                Store = loaded.Store,
            };
            if (!await service.RunSlotAsync(entry, slot, tag, ct)) return Fail(stderr, $"unknown version: {service.LastProblem}", Unknown);

            // This repository's files only: its versions first, then its repository file. A file the current index lists
            // keeps its indexed bytes under the retained name until the next index is in place (item 5).
            var s = service.Store;
            var resolver = new TableFile.TableResolver(s);
            var indexed = IndexedFiles(dir);
            var written = 0;
            try
            {
                // The high-water mark first: no file carries a number the mark does not cover.
                WriteState(dir, state with { BuildId = Math.Max(state.BuildId, TableBuilder.LastBuildId) });
                // Every file read back through the reader before it is written: the writer never writes a file the reader
                // refuses (codebringer:02401 section 5); a refusal writes nothing more and exits 3.
                foreach (var t in Tags(s, entry.Repo))
                {
                    if (TableFile.VersionFileName(entry.Repo, t) is { } vn)
                        Write(dir, vn, Checked(TableFile.WriteVersion(s, entry, t, resolver), b => TableFile.ReadVersion(b, entry, t)), indexed, ref written);
                }
                Write(dir, TableFile.RepoFileName(entry.Repo), Checked(TableFile.WriteRepo(s, entry, resolver), b => TableFile.ReadRepo(b, entry)), indexed, ref written);
            }
            catch (TableFileIo.RefusedException r)
            {
                // Files this run already wrote stay written (codebringer:02404 section 5); what the current index lists stays
                // readable, under its own name or the retained one, until the next index (item 5).
                return Fail(stderr, written == 0
                    ? $"table files not written: {r.Message}; no table file of this run was written"
                    : $"table files not all written: {r.Message}; {written} table files of this run were written before it, and the files the current index lists stay readable until the next index", Refused);
            }
            foreach (var (needRepo, needTag) in service.Needs.Take(MaxNeedLines)) stdout.WriteLine($"needs {needRepo} {needTag}");
            return Ok;
        }

        /// <summary>The bytes, when the reader accepts them as they are (size cap, strict JSON, every check); otherwise refused.</summary>
        internal static byte[] Checked(byte[] bytes, Func<byte[], TableFile.Loaded> read)
        {
            if (bytes.LongLength > TableFile.MaxTableBytes) throw new TableFileIo.RefusedException("over the size cap");
            read(bytes);
            return bytes;
        }

        /// <summary>Called after each file a table run renames into place; tests stop a run there.</summary>
        internal static readonly AsyncLocal<Action<string>?> AfterWrite = new();

        /// <summary>Tests only: the NuGet source a table run uses instead of api.nuget.org (a frozen <see cref="NuGetMap"/>).</summary>
        internal static readonly AsyncLocal<INuGetSource?> NuGetSourceForTests = new();

        /// <summary>Tests only: the codeload client a table run uses instead of codeload.github.com (a fake on 127.0.0.1).</summary>
        internal static readonly AsyncLocal<HttpClient?> CodeloadForTests = new();

        private static void Write(TableDirectoryHandle dir, string name, byte[] bytes, IReadOnlyDictionary<string, string> indexed, ref int written)
        {
            if (indexed.TryGetValue(name, out var sha) && TableFile.Sha256(bytes) != sha)
            {
                var kept = TableFile.RetainedName(name, sha);
                if (!dir.FileExists(kept) && dir.FileExists(name))
                {
                    var current = dir.ReadBounded(name, TableFile.MaxTableBytes);
                    if (TableFile.Sha256(current) == sha) dir.WriteAtomic(kept, current, TableFile.MaxDirectoryBytes);
                }
            }
            dir.WriteAtomic(name, bytes, TableFile.MaxDirectoryBytes);
            written++;
            AfterWrite.Value?.Invoke(name);
        }

        /// <summary>The current index's files (name to hash), or none when there is no index this build can read.</summary>
        private static Dictionary<string, string> IndexedFiles(TableDirectoryHandle dir)
        {
            if (ReadPreviousIndex(dir, TextWriter.Null) is not { } index) return new(StringComparer.Ordinal);
            return index.Files.ToDictionary(f => f.Name, f => f.Sha256, StringComparer.Ordinal);
        }

        private static TableFile.Index? ReadPreviousIndex(TableDirectoryHandle dir, TextWriter stderr)
        {
            if (!dir.FileExists(TableFile.IndexName)) return null;
            try
            {
                return TableFile.ReadIndex(dir.ReadBounded(TableFile.IndexName, TableFile.MaxIndexBytes));
            }
            catch (TableFileIo.RefusedException r)
            {
                stderr.WriteLine($"previous index not read: {r.Message}");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                stderr.WriteLine("previous index not read: could not be read");
            }
            return null;
        }

        private static IEnumerable<string> Tags(TableStore s, string repo) =>
            s.Versions.Keys.Concat(s.VersionProblems.Keys).Concat(s.VersionDeps.Keys).Concat(s.VersionInputsOutdated).Concat(s.VersionPins.Keys)
                .Where(k => k.Repo == repo).Select(k => k.Tag)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

        /// <summary>
        /// The generator's own high-water marks (generator-only; the server never opens it): the last build number and index
        /// sequence it issued, as two fixed lines. Unreadable or absent: zero, and the files and the clock decide as before.
        /// </summary>
        internal const string StateName = "tablegen.state";

        internal sealed record State(long BuildId, long Sequence);

        /// <summary>
        /// The largest build number or sequence the generator holds (2^53, exact as a JSON number anywhere; sentinel:02403,
        /// recommended): a state value above it is not read, and a number to issue at or past it refuses the run, so a
        /// <c>+ 1</c> never overflows.
        /// </summary>
        internal const long MaxNumber = 1L << 53;

        internal static State ReadState(TableDirectoryHandle dir, TextWriter stderr)
        {
            if (!dir.FileExists(StateName)) return new State(0, 0);
            try
            {
                var lines = System.Text.Encoding.ASCII.GetString(dir.ReadBounded(StateName, 256)).Split('\n');
                if (lines.Length == 3 && lines[2] == "" && lines[0].StartsWith("build ", StringComparison.Ordinal) && lines[1].StartsWith("sequence ", StringComparison.Ordinal)
                    && long.TryParse(lines[0]["build ".Length..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var b)
                    && long.TryParse(lines[1]["sequence ".Length..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var q)
                    && b <= MaxNumber && q <= MaxNumber)
                    return new State(b, q);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
            }
            stderr.WriteLine("generator state not read; numbering from the files and the clock");
            return new State(0, 0);
        }

        private static void WriteState(TableDirectoryHandle dir, State s) =>
            dir.WriteAtomic(StateName, System.Text.Encoding.ASCII.GetBytes(
                string.Create(System.Globalization.CultureInfo.InvariantCulture, $"build {s.BuildId}\nsequence {s.Sequence}\n")), TableFile.MaxDirectoryBytes);

        /// <summary>The pinned api.nuget.org client of the NuGet checks (N-1): its own handler, redirects off, no auth, no token.</summary>
        internal static HttpClient NuGetClient()
        {
            var c = new HttpClient(NuGetReader.CreateHandler());
            NuGetReader.Configure(c, NuGetReader.NuGetBase);
            return c;
        }

        /// <summary>The codeload client of the archive fetches, as the server configured it at c509d47: its own handler, redirects off, no auth.</summary>
        internal static HttpClient CodeloadClient()
        {
            var c = new HttpClient(ArchiveFetcher.CreateHandler());
            ArchiveFetcher.Configure(c, ArchiveFetcher.CodeloadBase);
            return c;
        }

        /// <summary>
        /// Writes <c>index.json</c> from the files in the directory, through the same reader and writer: each file the
        /// repositories use, with its hash and size, a sequence above the previous index's, and the build identity. A
        /// repository with a file that does not read back keeps the previous index's entries for all its files when their
        /// bytes are still there (under their own name or retained), and is left out otherwise (the server then keeps what it
        /// had, F7). Files the new index drops, and every retained copy it does not list, are deleted only after it is in place (G10).
        /// </summary>
        private static int Index(TableDirectoryHandle dir, IReadOnlyList<ManifestEntry> manifest, TextWriter stderr)
        {
            var loaded = TableDirectory.LoadAll(dir, manifest);
            foreach (var (name, reason) in loaded.Refused) stderr.WriteLine($"table file {name} not read: {reason}");
            var previousIndex = ReadPreviousIndex(dir, stderr);
            string? RepoOf(string name) =>
                manifest.FirstOrDefault(e => TableFile.RepoFileName(e.Repo) == name)?.Repo ?? TableFile.ParseVersionFileName(manifest, name)?.Entry.Repo;
            var refusedRepos = loaded.Refused.Select(x => RepoOf(x.Name)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            // A repository read back whole is listed as of now; a carried repository keeps its entries' own times (below).
            var entries = TableDirectory.Used(loaded).Where(f => !refusedRepos.Contains(f.Entry.Repo))
                .Select(f => new TableFile.IndexEntry(f.Name, f.Sha256, f.Bytes, now)).ToList();
            var retainedKept = new HashSet<string>(StringComparer.Ordinal);
            foreach (var repo in refusedRepos)
            {
                var previous = previousIndex?.Files.Where(f => RepoOf(f.Name) == repo).ToList() ?? [];
                var available = previous.Select(f => Available(dir, f)).ToList();
                if (previous.Any(f => f.Name == TableFile.RepoFileName(repo)) && available.All(a => a.Ok))
                {
                    // Never later than this index (a clock that stepped back): the reader refuses an entry newer than its index.
                    entries.AddRange(previous.Select(f => f.ListedAt > now ? f with { ListedAt = now } : f));
                    retainedKept.UnionWith(available.Select(a => a.Retained).OfType<string>());
                    stderr.WriteLine($"repository {repo}: a file did not read back; the previous index's entries are kept, with their own times");
                }
                else
                {
                    stderr.WriteLine($"repository {repo}: a file did not read back and the previous files are not all there; left out");
                }
            }
            // Above the previous index, the high-water mark (a lost or unreadable index, a clock that stepped back) and the time.
            var state = ReadState(dir, stderr);
            if ((previousIndex?.Sequence ?? 0) >= MaxNumber) return Fail(stderr, "index sequence out of range; the previous index stays", Refused);
            var sequence = Math.Max(Math.Max(previousIndex?.Sequence ?? 0, state.Sequence) + 1, now.ToUnixTimeMilliseconds());
            var index = new TableFile.Index(TableFile.Schema, TableFileIo.RequireBuildIdentity(), sequence, now,
                entries.OrderBy(f => f.Name, StringComparer.Ordinal).ToList());
            try
            {
                WriteState(dir, state with { Sequence = sequence });
                dir.WriteAtomic(TableFile.IndexName, TableFile.WriteIndex(index), TableFile.MaxDirectoryBytes);
            }
            catch (TableFileIo.RefusedException r)
            {
                return Fail(stderr, $"index not written: {r.Message}; the previous index stays", Refused);
            }
            // Version files no repository uses any more: only names computed from the manifest, never anything else, and never
            // a file of a repository whose files did not all read back. Then the retained copies the new index does not need.
            var keep = entries.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, _) in dir.RegularFiles().Where(f => f.Name.EndsWith(".api.json", StringComparison.Ordinal)))
            {
                if (!keep.Contains(name) && TableFile.ParseVersionFileName(manifest, name) is { } v && !refusedRepos.Contains(v.Entry.Repo)
                    && loaded.Files.Any(x => x.Name == name))
                    dir.Delete(name);
            }
            foreach (var (name, _) in dir.RegularFiles().Where(f => f.Name.Contains(".api.json.", StringComparison.Ordinal)))
            {
                if (TableFile.RetainedOf(name) is { } of && RepoOf(of) is not null && !retainedKept.Contains(name)) dir.Delete(name);
            }
            return Ok;
        }

        /// <summary>Whether the bytes an index entry lists are in the directory: under its name, or retained (then which name).</summary>
        private static (bool Ok, string? Retained) Available(TableDirectoryHandle dir, TableFile.IndexEntry f)
        {
            foreach (var name in new[] { f.Name, TableFile.RetainedName(f.Name, f.Sha256) })
            {
                try
                {
                    if (dir.FileExists(name) && TableFile.Sha256(dir.ReadBounded(name, TableFile.MaxTableBytes)) == f.Sha256)
                        return (true, name == f.Name ? null : name);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                }
            }
            return (false, null);
        }
    }

    /// <summary>The cycle's fixed log messages, to standard error (bounded by the driver that reads it).</summary>
    internal sealed class StderrLogger<T>(TextWriter stderr) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Information;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) stderr.WriteLine($"{logLevel}: {formatter(state, null)}");
        }
    }
}

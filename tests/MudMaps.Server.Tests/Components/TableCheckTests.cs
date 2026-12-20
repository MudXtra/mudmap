using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The strict preflight <c>--check-tables</c> and <c>--check-identity</c> (design r2 §8 item 7, §12.3, §12.7, §13.4 item 3),
/// on table sets the generator's one-shot commands wrote.
/// </summary>
public sealed partial class TableFileTests
{
    private static (int Code, string Out, string Err) Check(Rig r, TimeProvider clock, params string[] extra)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = TableCheck.Run(["--check-tables", "--tables", TestTables.Root(r.Dir), .. extra], o, e, clock, Manifest, TimeSpan.Zero);
        return (code, o.ToString(), e.ToString());
    }

    private static FakeTimeProvider At(Rig r, TimeSpan after) => new(ReadIndex(r).GeneratedAt + after);

    private static void EditIndex(Rig r, Action<JsonObject> edit)
    {
        var path = Path.Combine(r.Dir, TableFile.IndexName);
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(node);
        File.WriteAllText(path, node.ToJsonString());
    }

    [Fact]
    public async Task Check_tables_passes_on_a_good_set_and_prints_its_facts()
    {
        await using var r = await Repos();
        await Generate(r);
        var (code, output, err) = Check(r, At(r, TimeSpan.FromMinutes(1)));
        Assert.True(code == TableCheck.Pass, err);
        var index = ReadIndex(r);
        Assert.Contains($"identity {TableFileIo.BuildIdentity}\n", output, StringComparison.Ordinal);
        Assert.Contains($"sequence {index.Sequence}\n", output, StringComparison.Ordinal);
        Assert.Contains($"files {index.Files.Count}\n", output, StringComparison.Ordinal);
        Assert.Contains("runtime .NET", output, StringComparison.Ordinal);
        Assert.Contains("check-tables: pass", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(26 * 3600, true)]
    [InlineData(26 * 3600 + 1, false)]
    [InlineData(-300, true)]
    [InlineData(-301, false)]
    public async Task Check_tables_freshness_bounds_are_26_hours_and_5_minutes_inclusive(int secondsAfter, bool passes)
    {
        await using var r = await Repos();
        await Generate(r);
        var (code, _, err) = Check(r, At(r, TimeSpan.FromSeconds(secondsAfter)));
        Assert.Equal(passes ? TableCheck.Pass : TableCheck.Failed, code);
        if (!passes) Assert.Contains(secondsAfter > 0 ? "older than 26 h" : "in the future", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_tables_fails_on_a_missing_file_a_replaced_file_or_a_wrong_size()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = At(r, TimeSpan.FromMinutes(1));
        var path = Path.Combine(r.Dir, ExtVersionFile);
        var bytes = File.ReadAllBytes(path);

        File.Delete(path);
        Assert.Contains($"entry {ExtVersionFile}: missing", Check(r, clock).Err, StringComparison.Ordinal);

        // Replaced under the same index, same size: the hash names it.
        var other = (byte[])bytes.Clone();
        other[^2] ^= 1;
        File.WriteAllBytes(path, other);
        var (code, _, err) = Check(r, clock);
        Assert.Equal(TableCheck.Failed, code);
        Assert.Contains($"entry {ExtVersionFile}: sha256 differs from the index", err, StringComparison.Ordinal);

        // Longer than the index says: refused at the size, never read past it.
        File.WriteAllBytes(path, [.. bytes, (byte)' ']);
        Assert.Contains($"entry {ExtVersionFile}: over the size cap", Check(r, clock).Err, StringComparison.Ordinal);
        File.WriteAllBytes(path, bytes);
        Assert.Equal(TableCheck.Pass, Check(r, clock).Code);
    }

    [Fact]
    public async Task Check_tables_fails_on_unknown_duplicate_or_missing_entries()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = At(r, TimeSpan.FromMinutes(1));
        var original = File.ReadAllText(Path.Combine(r.Dir, TableFile.IndexName));
        void Restore() => File.WriteAllText(Path.Combine(r.Dir, TableFile.IndexName), original);

        EditIndex(r, n => n["files"]!.AsArray().Add(JsonNode.Parse($$"""{"name":"evil.Repo.api.json","sha256":"{{new string('a', 64)}}","bytes":1,"listedAt":"{{n["generatedAt"]}}"}""")));
        Assert.Contains("unknown entry evil.Repo.api.json", Check(r, clock).Err, StringComparison.Ordinal);
        Restore();

        EditIndex(r, n => n["files"]!.AsArray().Add(n["files"]![0]!.DeepClone()));
        Assert.Contains("index entry name", Check(r, clock).Err, StringComparison.Ordinal);
        Restore();

        // The release version file a repository file names is required.
        EditIndex(r, n =>
        {
            var files = n["files"]!.AsArray();
            files.Remove(files.First(f => (string)f!["name"]! == CoreVersionFile));
        });
        Assert.Contains($"missing entry {CoreVersionFile}", Check(r, clock).Err, StringComparison.Ordinal);
        Restore();

        // A repository file is required for every manifest repository (a partial night fails the preflight).
        EditIndex(r, n =>
        {
            var files = n["files"]!.AsArray();
            files.Remove(files.First(f => (string)f!["name"]! == TableFile.RepoFileName(AppEntry.Repo)));
        });
        Assert.Contains($"missing entry {TableFile.RepoFileName(AppEntry.Repo)}", Check(r, clock).Err, StringComparison.Ordinal);
        Restore();
        Assert.Equal(TableCheck.Pass, Check(r, clock).Code);
    }

    [Fact]
    public async Task Check_tables_fails_on_a_foreign_identity_and_on_a_missing_folder()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = At(r, TimeSpan.FromMinutes(1));
        EditIndex(r, n => n["build"] = "1/v4");
        Assert.Contains("entry index.json: build identity", Check(r, clock).Err, StringComparison.Ordinal);
        var empty = Directory.CreateTempSubdirectory("mm-check-empty-").FullName;
        var e = new StringWriter();
        Assert.Equal(TableCheck.Failed, TableCheck.Run(["--check-tables", "--tables", empty], TextWriter.Null, e, clock, Manifest, TimeSpan.Zero));
        Assert.Contains($"no folder {TestTables.IdentityDir}", e.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_tables_retries_a_torn_snapshot_and_stops_at_once_on_anything_else()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = At(r, TimeSpan.FromMinutes(1));
        var path = Path.Combine(r.Dir, TableFile.IndexName);
        var original = File.ReadAllText(path);
        var calls = 0;
        try
        {
            // Torn once (a new index lands mid-check): retried, then passes.
            TableCheck.BeforeRecheckForTests = () =>
            {
                if (calls++ == 0) File.WriteAllText(path, original + " ");
            };
            var (code, _, err) = Check(r, clock);
            Assert.True(code == TableCheck.Pass, err);
            Assert.Contains("the index changed during the check; retrying", err, StringComparison.Ordinal);
            Assert.Equal(2, calls);

            // Torn every time: three retries, then a failure.
            File.WriteAllText(path, original);
            calls = 0;
            TableCheck.BeforeRecheckForTests = () => File.WriteAllText(path, original + new string('\n', ++calls));
            (code, _, err) = Check(r, clock);
            Assert.Equal(TableCheck.Failed, code);
            Assert.Contains($"still torn after {TableCheck.TornRetries} retries", err, StringComparison.Ordinal);
            Assert.Equal(TableCheck.TornRetries + 1, calls);

            // A non-torn failure (stale) is never retried.
            File.WriteAllText(path, original);
            calls = 0;
            TableCheck.BeforeRecheckForTests = () => calls++;
            (code, _, err) = Check(r, At(r, TimeSpan.FromHours(30)));
            Assert.Equal(TableCheck.Failed, code);
            Assert.DoesNotContain("retrying", err, StringComparison.Ordinal);
            Assert.Equal(0, calls);
        }
        finally
        {
            TableCheck.BeforeRecheckForTests = null;
        }
    }

    [Fact]
    public async Task Check_tables_legacy_mode_reads_a_flat_set_under_the_given_identity_only()
    {
        await using var r = await Repos();
        await Generate(r);
        var clock = At(r, TimeSpan.FromMinutes(1));
        // A flat set at the root as a commit-stamped build wrote it: every file's build is the commit identity.
        const string legacy = "1/28981e2805b938e7d51d9d3d72f2236d118e1888";
        var root = TestTables.Root(r.Dir);
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(r.Dir, TableFile.IndexName)))!.AsObject();
        foreach (var f in index["files"]!.AsArray())
        {
            var name = (string)f!["name"]!;
            var text = File.ReadAllText(Path.Combine(r.Dir, name)).Replace($"\"build\":\"{TableFileIo.BuildIdentity}\"", $"\"build\":\"{legacy}\"", StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(text);
            File.WriteAllBytes(Path.Combine(root, name), bytes);
            f["sha256"] = TableFile.Sha256(bytes);
            f["bytes"] = bytes.Length;
        }
        index["build"] = legacy;
        File.WriteAllText(Path.Combine(root, TableFile.IndexName), index.ToJsonString());

        var ok = Check(r, clock, "--legacy-identity", legacy, "--flat");
        Assert.True(ok.Code == TableCheck.Pass, ok.Err);
        var wrong = Check(r, clock, "--legacy-identity", "1/" + new string('b', 40), "--flat");
        Assert.Equal(TableCheck.Failed, wrong.Code);
        Assert.Contains("build identity", wrong.Err, StringComparison.Ordinal);
        Assert.Equal(TableCheck.Usage, Check(r, clock, "--flat").Code);
        Assert.Equal(TableCheck.Usage, Check(r, clock, "--legacy-identity", legacy).Code);
        Assert.Equal(TableCheck.Usage, Check(r, clock, "--legacy-identity", "1/v2", "--flat").Code);
        // The normal mode still reads only t1-v2/, not the flat set beside it.
        Assert.Equal(TableCheck.Pass, Check(r, clock).Code);
    }

    [Fact]
    public void Check_identity_prints_the_identity_folder_sdk_and_runtime()
    {
        var o = new StringWriter();
        Assert.Equal(TableCheck.Pass, TableCheck.Run(["--check-identity"], o, TextWriter.Null));
        var lines = o.ToString().Split('\n');
        Assert.Equal($"identity {TableFileIo.BuildIdentity}", lines[0]);
        Assert.Equal($"folder {TestTables.IdentityDir}", lines[1]);
        Assert.Matches(@"^sdk \d+\.\d+\.\d+", lines[2]);
        Assert.StartsWith("runtime .NET ", lines[3], StringComparison.Ordinal);
        Assert.Equal(TableCheck.Usage, TableCheck.Run(["--check-identity", "x"], TextWriter.Null, TextWriter.Null));
    }
}

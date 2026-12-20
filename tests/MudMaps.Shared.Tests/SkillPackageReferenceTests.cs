using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MudMaps.AgentText;
using MudMaps.Shared;

namespace MudMaps.Shared.Tests;

/// <summary>
/// F6 (design r2 §9, §12.6, §13.4 item 6): <c>references/</c> in a skill package. The bounds, the order, one read per file,
/// the published.json refusals, the source gate, and the 1.0.0 packages byte for byte as they were.
/// </summary>
public class SkillPackageReferenceTests
{
    // ---- current published packages ----

    /// <summary>Every latest package is byte-identical to its published.json record.</summary>
    [Theory]
    [MemberData(nameof(SkillNames))]
    public void Latest_packages_are_byte_identical(string name)
    {
        var release = SkillIndex.Latest(name)!;
        var package = SkillPackages.Build(release);
        Assert.Null(package.Problem);
        Assert.Equal(release.Size, package.Zip.Length);
        Assert.Equal(release.Sha256, Convert.ToHexStringLower(SHA256.HashData(package.Zip)));
        Assert.True(package.MatchesRecord);
    }

    public static IEnumerable<object[]> SkillNames => SkillIndex.Names.Select(name => new object[] { name });

    [Fact]
    public void Each_published_skill_has_one_latest_release()
    {
        Assert.Equal(SkillIndex.Names.Order(StringComparer.Ordinal), SkillIndex.Names.Select(name => SkillIndex.Latest(name)!.Name).Order(StringComparer.Ordinal));
    }

    // ---- a fixture skill with references ----

    [Fact]
    public void A_skill_with_references_builds_in_the_fixed_order_and_reads_each_file_once()
    {
        var fx = Fixture(("references/alpha.md", "# Alpha\n"), ("references/beta-2.md", "# Beta\n"));
        var package = SkillPackages.Build(fx.Release, fx.Read);

        Assert.Null(package.Problem);
        Assert.True(package.MatchesRecord);
        using var zip = new ZipArchive(new MemoryStream(package.Zip), ZipArchiveMode.Read);
        Assert.Equal(["fx/SKILL.md", "fx/agents/openai.yaml", "fx/references/alpha.md", "fx/references/beta-2.md"], zip.Entries.Select(e => e.FullName));
        foreach (var (reference, data) in package.References)
        {
            using var s = zip.GetEntry("fx/" + reference.Path)!.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            // The bytes zipped, served and checksummed are one array.
            Assert.Equal(data, m.ToArray());
            Assert.Same(fx.Returned[reference.Path], data);
            Assert.Equal(reference.Sha256, Convert.ToHexStringLower(SHA256.HashData(data)));
        }
        Assert.All(fx.Reads.Values, n => Assert.Equal(1, n));
        Assert.Equal(4, fx.Reads.Count);
    }

    [Fact]
    public void Two_builds_give_the_same_zip_bytes()
    {
        var fx = Fixture(("references/alpha.md", "# Alpha\n"));
        Assert.Equal(SkillPackages.Build(fx.Release, fx.Read).Zip, SkillPackages.Build(fx.Release, fx.Read).Zip);
    }

    /// <summary>A file whose bytes changed after its record was taken (or while it was read) fails on size or digest.</summary>
    [Theory]
    [InlineData("checksum")]
    [InlineData("size")]
    public void A_reference_that_does_not_match_its_record_is_refused(string kind)
    {
        var fx = Fixture(("references/alpha.md", "# Alpha\n"));
        var r = fx.Release.References[0];
        var release = fx.Release with
        {
            References = [kind == "size" ? r with { Size = r.Size + 1 } : r with { Sha256 = new string('0', 64) }],
        };
        var package = SkillPackages.Build(release, fx.Read);
        Assert.False(package.MatchesRecord);
        Assert.Contains("does not match its size and sha256", package.Problem, StringComparison.Ordinal);
        Assert.Empty(package.Zip);
    }

    /// <summary>A source that changes between the record and the build, here on the one read: refused, never re-read.</summary>
    [Fact]
    public void A_file_changed_during_the_read_is_refused()
    {
        var fx = Fixture(("references/alpha.md", "# Alpha\n"));
        var package = SkillPackages.Build(fx.Release, (n, v, f, cap) => f == "references/alpha.md" ? "# Alphb\n"u8.ToArray() : fx.Read(n, v, f, cap));
        Assert.Contains("does not match its size and sha256", package.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("references/../SKILL.md")]
    [InlineData("references/sub/x.md")]
    [InlineData("../x.md")]
    [InlineData("/references/x.md")]
    [InlineData("references/-x.md")]
    [InlineData("references/_x.md")]
    [InlineData("references/a.b.md")]
    [InlineData("references/x.txt")]
    [InlineData("references/x.md/")]
    [InlineData("SKILL.md")]
    [InlineData("references/x.md\n")]
    [InlineData("references/CON.md")]
    [InlineData("references/con.md")]
    [InlineData("references/Nul.md")]
    [InlineData("references/AUX.md")]
    [InlineData("references/prn.md")]
    [InlineData("references/COM1.md")]
    [InlineData("references/lpt9.md")]
    public void A_name_outside_the_pattern_is_refused(string path)
    {
        var fx = Fixture((path, "x"));
        var package = SkillPackages.Build(fx.Release, fx.Read);
        Assert.Contains("is not an allowed reference name", package.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("references/AI_REVIEW.md")]
    [InlineData("references/MUD-FAMILY.md")]
    [InlineData("references/CONSOLE.md")]
    [InlineData("references/COM10.md")]
    public void Uppercase_and_underscore_reference_names_are_accepted(string path)
    {
        var fx = Fixture((path, "reference"));
        Assert.Null(SkillPackages.Build(fx.Release, fx.Read).Problem);
    }

    [Fact]
    public void The_longest_allowed_name_is_accepted_and_one_more_character_is_not()
    {
        var ok = "references/a" + new string('b', 62) + ".md";
        Assert.Null(SkillPackages.Build(Fixture((ok, "x")).Release, Fixture((ok, "x")).Read).Problem);
        var over = "references/a" + new string('b', 63) + ".md";
        Assert.NotNull(SkillPackages.Build(Fixture((over, "x")).Release, Fixture((over, "x")).Read).Problem);
    }

    [Theory]
    [InlineData("references/alpha.md", "references/ALPHA.md")]
    [InlineData("references/Alpha.md", "references/alpha.md")]
    public void Case_only_reference_twins_are_refused(string first, string second)
    {
        var fx = Fixture((first, "x"), (second, "y"));
        Assert.Contains("collides ignoring case", SkillPackages.Build(fx.Release, fx.Read).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_and_unsorted_references_are_refused()
    {
        var dup = Fixture(("references/a.md", "x"), ("references/a.md", "x"));
        Assert.Contains("collides ignoring case", SkillPackages.Build(dup.Release, dup.Read).Problem, StringComparison.Ordinal);
        var unsorted = Fixture(("references/b.md", "x"), ("references/a.md", "y"));
        Assert.Contains("ordinal order", SkillPackages.Build(unsorted.Release, unsorted.Read).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void More_than_eight_references_are_refused()
    {
        var eight = Fixture(Enumerable.Range(0, 8).Select(i => ($"references/r{i}.md", "x")).ToArray());
        Assert.Null(SkillPackages.Build(eight.Release, eight.Read).Problem);
        var nine = Fixture(Enumerable.Range(0, 9).Select(i => ($"references/r{i}.md", "x")).ToArray());
        Assert.Contains("more than 8", SkillPackages.Build(nine.Release, nine.Read).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_reference_is_refused()
    {
        var recorded = Fixture(("references/a.md", ""));
        Assert.Contains("recorded size out of bounds", SkillPackages.Build(recorded.Release, recorded.Read).Problem, StringComparison.Ordinal);
        var actual = Fixture(("references/a.md", "x"));
        Assert.Contains("is empty", SkillPackages.Build(actual.Release, (n, v, f, cap) => f.StartsWith("references/", StringComparison.Ordinal) ? [] : actual.Read(n, v, f, cap)).Problem,
            StringComparison.Ordinal);
    }

    /// <summary>64 KiB is allowed; a byte more is refused, and the read stops at the cap plus one byte.</summary>
    [Fact]
    public void An_oversized_reference_is_refused_and_read_only_to_the_cap_plus_one()
    {
        var max = Fixture(("references/a.md", new string('x', SkillPackages.MaxReferenceBytes)));
        Assert.Null(SkillPackages.Build(max.Release, max.Read).Problem);

        var big = Fixture(("references/a.md", new string('x', SkillPackages.MaxReferenceBytes + 100)));
        var release = big.Release with { References = [big.Release.References[0] with { Size = SkillPackages.MaxReferenceBytes }] };
        var package = SkillPackages.Build(release, big.Read);
        Assert.Contains("over 64 KiB", package.Problem, StringComparison.Ordinal);
        Assert.Equal(SkillPackages.MaxReferenceBytes + 1, big.Returned["references/a.md"].Length);
    }

    [Fact]
    public void ReadCapped_stops_at_the_cap_plus_one_byte()
    {
        var endless = new Endless();
        Assert.Equal(11, SkillPackages.ReadCapped(endless, 10).Length);
        Assert.Equal(11, endless.Served);
        Assert.Equal(3, SkillPackages.ReadCapped(new MemoryStream([1, 2, 3]), 10).Length);
    }

    /// <summary>The 512 KiB cap counts SKILL.md, openai.yaml and every reference, before the zip is built.</summary>
    [Fact]
    public void The_uncompressed_total_is_capped_at_512_KiB()
    {
        var body = new string('x', 60 * 1024);
        var refs = Enumerable.Range(0, 8).Select(i => ($"references/r{i}.md", body)).ToArray();
        var fits = Fixture(refs, skillMd: new string('s', SkillPackages.MaxPackageBytes - 8 * body.Length - Yaml.Length));
        Assert.Null(SkillPackages.Build(fits.Release, fits.Read).Problem);
        var over = Fixture(refs, skillMd: new string('s', SkillPackages.MaxPackageBytes - 8 * body.Length - Yaml.Length + 1));
        Assert.Contains("over 512 KiB", SkillPackages.Build(over.Release, over.Read).Problem, StringComparison.Ordinal);
    }

    // ---- published.json ----

    [Theory]
    [InlineData("""{"skills":[{"name":"a","version":"1.0.0","description":"d","size":1,"sha256":"%"},{"name":"a","version":"1.0.0","description":"d","size":1,"sha256":"%"}]}""", "twice")]
    [InlineData("""{"skills":[{"name":"a","version":"1.0.0","description":"d","sha256":"%"}]}""", "no size")]
    [InlineData("""{"skills":[{"name":"a","version":"1.0.0","description":"d","size":1}]}""", "no sha256")]
    [InlineData("""{"skills":[{"name":"a","version":"1.0.0","description":"d","size":1,"sha256":"%","references":[{"path":"references/x.md","sha256":"%"}]}]}""", "no size")]
    [InlineData("""{"skills":[{"name":"a","version":"1.0.0","description":"d","size":1,"sha256":"%","references":[{"path":"references/x.md","size":1}]}]}""", "no sha256")]
    [InlineData("""{"skills":[{"name":"a","version":"1.0.0","description":"d","size":1,"sha256":"%","references":[{"path":"references/x.md","size":1,"sha256":"%"},{"path":"references/x.md","size":1,"sha256":"%"}]}]}""", "listed twice")]
    [InlineData("""{"skills":[{"name":"a","version":"1.0.0","description":"d","size":1,"sha256":"ABC"}]}""", "no sha256")]
    public void Published_json_refuses_duplicates_and_entries_without_size_or_digest(string json, string reason)
    {
        var text = json.Replace("%", new string('a', 64), StringComparison.Ordinal);
        var ex = Assert.Throws<InvalidDataException>(() => SkillIndex.Parse(new MemoryStream(Encoding.UTF8.GetBytes(text))));
        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Published_json_reads_references_in_order()
    {
        var sha = new string('b', 64);
        var json = $$"""{"skills":[{"name":"a","version":"1.1.0","description":"d","size":1,"sha256":"{{sha}}","references":[{"path":"references/x.md","size":3,"sha256":"{{sha}}"},{"path":"references/y.md","size":4,"sha256":"{{sha}}"}]}]}""";
        var r = Assert.Single(SkillIndex.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json))));
        Assert.Equal([new SkillReference("references/x.md", 3, sha), new SkillReference("references/y.md", 4, sha)], r.References);
    }

    // ---- the source gate ----

    [Fact]
    public void The_source_gate_passes_the_repository_tree()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(0, Gate(Repo.PathOf("skills")).Code);
    }

    [Theory]
    [InlineData("link")]
    [InlineData("dirlink")]
    [InlineData("fifo")]
    [InlineData("rootlink")]
    public void The_source_gate_refuses_a_link_or_a_non_regular_file(string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("skills-gate-").FullName;
        try
        {
            var version = Path.Combine(root, "skills", "fx", "1.1.0");
            Directory.CreateDirectory(Path.Combine(version, "references"));
            File.WriteAllText(Path.Combine(version, "SKILL.md"), "x");
            var outside = Path.Combine(root, "outside.md");
            File.WriteAllText(outside, "secret");
            var target = Path.Combine(root, "skills");
            switch (kind)
            {
                case "link":
                    File.CreateSymbolicLink(Path.Combine(version, "references", "a.md"), outside);
                    break;
                case "dirlink":
                    Directory.CreateSymbolicLink(Path.Combine(version, "agents"), root);
                    break;
                case "fifo":
                    Assert.Equal(0, Run("mkfifo", Path.Combine(version, "references", "a.md")).Code);
                    break;
                case "rootlink":
                    target = Path.Combine(root, "skills-link");
                    Directory.CreateSymbolicLink(target, Path.Combine(root, "skills"));
                    break;
            }
            if (kind == "rootlink") Assert.Equal(0, Gate(Path.Combine(root, "skills")).Code);
            var (code, err) = Gate(target);
            Assert.Equal(kind == "rootlink" ? 2 : 3, code);
            Assert.Contains("check-sources", err, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static (int Code, string Err) Gate(string skillsRoot) => Run("sh", Repo.PathOf("tools", "skills", "check-sources.sh"), skillsRoot);

    private static (int Code, string Err) Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, err.GetAwaiter().GetResult());
    }

    // ---- fixtures ----

    private const string Yaml = "interface:\n  display_name: \"Fx\"\n";

    private sealed record Fx(SkillRelease Release, Func<string, string, string, int, byte[]> Read, Dictionary<string, int> Reads, Dictionary<string, byte[]> Returned);

    /// <summary>A skill "fx" 1.1.0 whose record matches its files; reads go through the capped reader, as the embedded ones do.</summary>
    private static Fx Fixture((string Path, string Text)[] references, string skillMd = "---\nname: fx\n---\n# Fx\n")
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["SKILL.md"] = Encoding.UTF8.GetBytes(skillMd),
            ["agents/openai.yaml"] = Encoding.UTF8.GetBytes(Yaml),
        };
        foreach (var (path, text) in references) files[path] = Encoding.UTF8.GetBytes(text);
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        var returned = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        byte[] Read(string name, string version, string file, int cap)
        {
            Assert.Equal(("fx", "1.1.0"), (name, version));
            reads[file] = reads.GetValueOrDefault(file) + 1;
            return returned[file] = SkillPackages.ReadCapped(new MemoryStream(files[file]), cap);
        }
        var refs = references.Select(r => new SkillReference(r.Path, Encoding.UTF8.GetByteCount(r.Text), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(r.Text))))).ToList();
        var draft = new SkillRelease("fx", "1.1.0", "Fixture.", 0, new string('0', 64)) { References = refs };
        // Record the zip the bytes give, so a matching fixture matches.
        var built = SkillPackages.Build(draft, (n, v, f, cap) => SkillPackages.ReadCapped(new MemoryStream(files[f]), cap));
        var release = built.Problem is null ? draft with { Size = built.Zip.Length, Sha256 = built.Sha256 } : draft;
        return new Fx(release, Read, reads, returned);
    }

    private static Fx Fixture(params (string Path, string Text)[] references) => Fixture(references, "---\nname: fx\n---\n# Fx\n");

    /// <summary>A stream with no end, counting what it hands out.</summary>
    private sealed class Endless : Stream
    {
        public long Served { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'x', offset, count);
            Served += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// What <see cref="TableFileIo.ReadBounded(string, string, long)"/> accepts and refuses (security review F2, F3). It is
/// shared by the table reader and the lookup reader; the mm-lookup-reload-fix change must not move any of these. They use
/// only what 6ffc09b exposes, and pass there too.
/// </summary>
public sealed class ReadBoundedTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("read-bounded-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void A_file_at_the_cap_is_read_whole()
    {
        var bytes = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(Path.Combine(_dir, "t.json"), bytes);
        var got = TableFileIo.ReadBounded(_dir, "t.json", 1000, out var mtime);
        Assert.Equal(bytes, got);
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(_dir, "t.json")), mtime.UtcDateTime);
    }

    [Fact]
    public void An_empty_file_is_an_empty_array()
    {
        File.WriteAllBytes(Path.Combine(_dir, "e.json"), []);
        Assert.Empty(TableFileIo.ReadBounded(_dir, "e.json", 10));
    }

    [Fact]
    public void A_file_one_byte_over_the_cap_is_refused()
    {
        File.WriteAllBytes(Path.Combine(_dir, "t.json"), new byte[1001]);
        Refused("over the size cap", () => TableFileIo.ReadBounded(_dir, "t.json", 1000));
    }

    [Theory]
    [InlineData("../t.json")]
    [InlineData("sub/t.json")]
    [InlineData("..")]
    [InlineData("")]
    public void A_name_that_is_not_plain_is_refused(string name) =>
        Refused("not a plain file name", () => TableFileIo.ReadBounded(_dir, name, 1000));

    [Fact]
    public void A_missing_file_is_refused() =>
        Refused("missing", () => TableFileIo.ReadBounded(_dir, "none.json", 1000));

    [Fact]
    public void A_directory_is_refused()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "d.json"));
        Assert.Throws<TableFileIo.RefusedException>(() => TableFileIo.ReadBounded(_dir, "d.json", 1000));
    }

    [Fact]
    public void A_link_to_a_file_is_refused()
    {
        File.WriteAllBytes(Path.Combine(_dir, "real.json"), [1, 2, 3]);
        File.CreateSymbolicLink(Path.Combine(_dir, "t.json"), Path.Combine(_dir, "real.json"));
        Refused("is a link", () => TableFileIo.ReadBounded(_dir, "t.json", 1000));
    }

    [Fact]
    public void A_dangling_link_is_refused()
    {
        File.CreateSymbolicLink(Path.Combine(_dir, "t.json"), Path.Combine(_dir, "gone.json"));
        Assert.Throws<TableFileIo.RefusedException>(() => TableFileIo.ReadBounded(_dir, "t.json", 1000));
    }

    /// <summary>A file that reads past the length it had at open (procfs reports 0 bytes and then gives text) grew.</summary>
    [Fact]
    public void A_file_that_reads_more_than_its_length_is_refused()
    {
        if (!OperatingSystem.IsLinux()) return;
        Refused("changed while read", () => TableFileIo.ReadBounded("/proc/self", "status", 1024 * 1024));
    }

    /// <summary>A file that reads less than the length it had at open (sysfs reports a page and gives a line) shrank.</summary>
    [Fact]
    public void A_file_that_reads_less_than_its_length_is_refused()
    {
        const string dir = "/sys/kernel/mm/transparent_hugepage";
        if (!OperatingSystem.IsLinux() || !File.Exists(Path.Combine(dir, "enabled"))) return;
        Refused("changed while read", () => TableFileIo.ReadBounded(dir, "enabled", 1024 * 1024));
    }

    private static void Refused(string reason, Action read) =>
        Assert.Equal(reason, Assert.Throws<TableFileIo.RefusedException>(read).Message);
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Option B's allowance on / (DESIGN-B r1 §6, r2 §7): every case of tools/tablegen/ancestor-allowance-cases.json, the same
/// table tools/tablegen/test_ancestor_rule.py runs, so the two languages cannot drift; short reads; the baseline (mode, ACL)
/// on an overflow-owned /; and T-N, the native statvfs layout against this code's constants.
/// </summary>
[Collection("TableDirectoryHandle seams")]
public sealed class TableDirectoryHandleAllowanceTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        TableDirectoryHandle.ProcRootForTests.Value = null;
        TableDirectoryHandle.StatvfsFlagsForTests.Value = null;
        TableDirectoryHandle.IdsForTests.Value = null;
        TableDirectoryHandle.ArchitectureForTests.Value = null;
        TableDirectoryHandle.ProcReadChunkForTests.Value = null;
        TableDirectoryHandle.ComponentStatForTests.Value = null;
        TableDirectoryHandle.XattrNamesForTests.Value = null;
        foreach (var d in _dirs) Directory.Delete(d, true);
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MudMaps.slnx"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    private static bool Required => Environment.GetEnvironmentVariable("MUDMAPS_REQUIRE_SANDBOX") == "1";

    private static string Content(JsonElement v) => v.ValueKind == JsonValueKind.Object
        ? v.GetProperty("line").GetString()!.PadLeft(v.GetProperty("pad_to").GetInt32())
        : v.GetString()!;

    /// <summary>Points the seams at a fake /proc and fake ids for one case; returns the owner to test.</summary>
    private uint Fake(JsonElement? c)
    {
        JsonElement? Get(string key) => c is { } e && e.TryGetProperty(key, out var v) ? v : null;
        var proc = Directory.CreateTempSubdirectory("mm-proc-").FullName;
        _dirs.Add(proc);
        Directory.CreateDirectory(Path.Combine(proc, "self"));
        Directory.CreateDirectory(Path.Combine(proc, "sys", "kernel"));
        foreach (var (key, rel, dflt) in new[] { ("uid_map", "self/uid_map", "1000 1000 1\n"), ("gid_map", "self/gid_map", "1000 1000 1\n"), ("overflowuid", "sys/kernel/overflowuid", "65534\n") })
        {
            var v = Get(key);
            if (v is { ValueKind: JsonValueKind.Null }) continue;
            File.WriteAllBytes(Path.Combine(proc, rel), System.Text.Encoding.Latin1.GetBytes(v is { } x ? Content(x) : dflt));
        }
        TableDirectoryHandle.ProcRootForTests.Value = proc;
        var ids = Get("ids") is { } i ? i.EnumerateArray().Select(n => n.GetUInt32()).ToArray() : [1000u, 1000u, 1000u, 1000u];
        TableDirectoryHandle.IdsForTests.Value = (ids[0], ids[1], ids[2], ids[3]);
        TableDirectoryHandle.ArchitectureForTests.Value = Get("arch") is { } a && a.GetString() == "aarch64" ? Architecture.Arm64 : Architecture.X64;
        var ro = Get("ro");
        TableDirectoryHandle.StatvfsFlagsForTests.Value = _ => ro is { ValueKind: JsonValueKind.Null } ? null
            : ro is { ValueKind: JsonValueKind.False } ? 0UL : TableDirectoryHandle.StRdOnly;
        return Get("owner") is { } o ? o.GetUInt32() : 65534u;
    }

    [Fact]
    public void Every_shared_case()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tools", "tablegen", "ancestor-allowance-cases.json")));
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().ToList();
        Assert.True(cases.Count >= 50);
        foreach (var c in cases)
        {
            var owner = Fake(c);
            var reason = TableDirectoryHandle.RootAllowance(-1, owner);
            var expect = c.GetProperty("expect").GetString()!;
            var name = c.GetProperty("name").GetString();
            if (expect == "accept") Assert.True(reason is null, $"{name}: {reason}");
            else Assert.True(reason is not null && reason.Contains(expect, StringComparison.Ordinal), $"{name}: {reason}");
        }
    }

    [Fact]
    public void Short_reads_one_byte_at_a_time_are_read_to_eof()
    {
        var owner = Fake(null);
        TableDirectoryHandle.ProcReadChunkForTests.Value = 1;
        Assert.Null(TableDirectoryHandle.RootAllowance(-1, owner));
    }

    private string OverflowRoot(string octal)
    {
        var dir = Directory.CreateTempSubdirectory("mm-root-").FullName;
        _dirs.Add(dir);
        var mode = Convert.ToUInt32(octal, 8);
        File.SetUnixFileMode(dir, (UnixFileMode)mode);
        ulong ino;
        using (var raw = TableDirectoryHandle.OpenRawForTests(dir)) ino = raw.Identity.Ino;
        TableDirectoryHandle.ComponentStatForTests.Value = fd =>
        {
            var st = TableDirectoryHandle.FStatOf(fd);
            return st.Ino == ino ? st with { Uid = 65534, Gid = 65534, Mode = (st.Mode & ~0xFFFu) | mode } : null;
        };
        return dir;
    }

    /// <summary>Opens a child of the fake root, so the fake root is the first component of the walk.</summary>
    private static string Refusal(string root)
    {
        var child = Path.Combine(root, "c");
        Directory.CreateDirectory(child);
        File.SetUnixFileMode(child, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            CheckAsFirst(root);
            return "";
        }
        catch (TableFileIo.RefusedException e)
        {
            return e.Message;
        }
    }

    private static void CheckAsFirst(string dir)
    {
        var fd = TableDirectoryHandle.OpenFirstForTests(dir);
        fd.Dispose();
    }

    [Fact]
    public void An_overflow_owned_first_component_meeting_the_conditions_is_accepted()
    {
        Fake(null);
        Assert.Equal("", Refusal(OverflowRoot("755")));
    }

    [Fact]
    public void A_failed_condition_gives_today_s_text_plus_the_reason()
    {
        using var doc = JsonDocument.Parse("{\"ro\": false}");
        Fake(doc.RootElement);
        Assert.Equal("a component is not owned by root or this user (/ allowance: / is not a read-only mount here)", Refusal(OverflowRoot("755")));
    }

    [Fact]
    public void Overflow_owned_0777_and_0775_are_refused_by_the_baseline()
    {
        Fake(null);
        Assert.Contains("writable by group or other", Refusal(OverflowRoot("777")));
        Assert.Contains("writable by group or other", Refusal(OverflowRoot("775")));
    }

    [Fact]
    public void The_acl_baseline_applies_to_an_overflow_owned_root()
    {
        Fake(null);
        TableDirectoryHandle.XattrNamesForTests.Value = _ => ["system.posix_acl_access"];
        Assert.Equal("", Refusal(OverflowRoot("755")));
        Assert.Contains("carries an extended ACL", Refusal(OverflowRoot("775")));
        TableDirectoryHandle.XattrNamesForTests.Value = _ => ["system.nfs4_acl"];
        Assert.Contains("ACL model this check does not support", Refusal(OverflowRoot("755")));
    }

    [Fact]
    public void Open_of_slash_alone_never_gets_the_allowance()
    {
        // "/" has no next component: on this host / is root's, so the rule passes; the point is the code path, pinned by
        // CheckComponent's rootWithNext (parts.Length > 0). A later component is never the first (OpenChild passes false).
        Fake(null);
        TableDirectoryHandle.ComponentStatForTests.Value = fd => TableDirectoryHandle.FStatOf(fd) with { Uid = 65534 };
        var e = Assert.Throws<TableFileIo.RefusedException>(() => TableDirectoryHandle.Open("/", ownerRule: true).Dispose());
        Assert.Equal("a component is not owned by root or this user", e.Message);
    }

    /// <summary>T-N: the native struct statvfs layout equals this code's constants (x86-64).</summary>
    [Fact]
    public void T_N_native_statvfs_layout_matches()
    {
        var cc = File.Exists("/usr/bin/cc") ? "/usr/bin/cc" : null;
        if (cc is null)
        {
            Assert.False(Required, "/usr/bin/cc is missing (required under MUDMAPS_REQUIRE_SANDBOX=1)");
            return;
        }
        var dir = Directory.CreateTempSubdirectory("mm-tn-").FullName;
        _dirs.Add(dir);
        var exe = Path.Combine(dir, "statvfs_layout");
        Assert.Equal(0, Run(cc, "-O0", "-o", exe, Path.Combine(RepoRoot(), "tests", "native", "statvfs_layout.c")).Code);
        var (code, output) = Run(exe, "/");
        Assert.Equal(0, code);
        var kv = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')).ToDictionary(p => p[0], p => ulong.Parse(p[1]));
        Assert.Equal((ulong)TableDirectoryHandle.StatvfsSize, kv["sizeof_statvfs"]);
        Assert.Equal((ulong)TableDirectoryHandle.StatvfsFlagOffset, kv["offsetof_f_flag"]);
        Assert.Equal(8UL, kv["sizeof_f_flag"]);
        Assert.Equal(TableDirectoryHandle.StRdOnly, kv["ST_RDONLY"]);
        // The same mount's f_flag through the P/Invoke equals the native call's.
        var fd = TableDirectoryHandle.OpenFirstForTests("/");
        try
        {
            Assert.Equal(kv["f_flag"], TableDirectoryHandle.MountFlags(fd.Fd));
        }
        finally
        {
            fd.Dispose();
        }
    }

    private static (int Code, string Output) Run(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }
}

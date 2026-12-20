using System.Diagnostics;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The ancestor rule's ACL policy and verified account sources (security review of 6e009bb, musts 1 and 2); the
/// same cases as tools/tablegen/test_ancestor_rule.py. ACL cases set real POSIX ACLs with setfacl (they return early
/// where setfacl or ACL support is missing); account cases run the real reader over a fake root, not an injected result.
/// </summary>
[Collection("TableDirectoryHandle seams")]
public sealed class TableDirectoryHandleAncestorTests : IDisposable
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _base = Directory.CreateTempSubdirectory("mm-ancestor-").FullName;
    private readonly string _mid;
    private readonly string _leaf;
    private readonly string _accounts = Directory.CreateTempSubdirectory("mm-accounts-").FullName;

    public TableDirectoryHandleAncestorTests()
    {
        _mid = Path.Combine(_base, "mid");
        _leaf = Path.Combine(_mid, "leaf");
        Directory.CreateDirectory(_leaf);
        File.SetUnixFileMode(_base, Private);
        File.SetUnixFileMode(_leaf, Private);
        File.SetUnixFileMode(_mid, Private);
    }

    public void Dispose()
    {
        TableDirectoryHandle.AccountsForTests.Value = null;
        TableDirectoryHandle.AccountRootForTests.Value = null;
        TableDirectoryHandle.XattrNamesForTests.Value = null;
        TableDirectoryHandle.ProcessGidForTests.Value = null;
        Directory.Delete(_base, true);
        Directory.Delete(_accounts, true);
    }

    private static uint Me => TableDirectoryHandle.ProcessUid;

    private void Mode(string octal) => File.SetUnixFileMode(_mid, (UnixFileMode)Convert.ToInt32(octal, 8));

    private void Opens() => TableDirectoryHandle.Open(_leaf, ownerRule: true).Dispose();

    private string Refusal() => Assert.Throws<TableFileIo.RefusedException>(Opens).Message;

    private static bool SetFacl(string path, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo("setfacl") { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            start.ArgumentList.Add(path);
            using var p = Process.Start(start)!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private bool PrivateGroupWithAcl(params string[] acl)
    {
        TableDirectoryHandle.AccountsForTests.Value = g => new([], [(Me, g)]);
        return SetFacl(_mid, acl);
    }

    // ---------------- must 1: ACLs ----------------

    [Fact]
    public void A_named_user_with_write_on_a_private_group_component_is_refused()
    {
        Mode("755");
        if (!PrivateGroupWithAcl("-m", "u:65534:rwx")) return;
        Assert.Equal("a component is writable by group and carries an extended ACL", Refusal());
        Assert.Equal("a component is writable by group and carries an extended ACL",
            Assert.Throws<TableFileIo.RefusedException>(() => TableDirectoryHandle.Open(_leaf, ownerRule: false).Dispose()).Message);
    }

    [Fact]
    public void A_named_group_with_write_is_refused()
    {
        Mode("755");
        if (!PrivateGroupWithAcl("-m", "g:65534:rwx")) return;
        Assert.Equal("a component is writable by group and carries an extended ACL", Refusal());
    }

    [Fact]
    public void The_owning_group_read_only_under_a_writable_mask_is_refused()
    {
        Mode("755");
        if (!PrivateGroupWithAcl("-m", "u:65534:rwx,g::r-x,m::rwx")) return;
        Assert.Equal("a component is writable by group and carries an extended ACL", Refusal());
    }

    [Fact]
    public void A_masked_named_write_has_no_effect_and_opens()
    {
        Mode("755");
        if (!PrivateGroupWithAcl("-m", "u:65534:rwx,m::r-x")) return;
        Opens();
    }

    [Fact]
    public void A_default_acl_on_a_group_writable_component_is_refused()
    {
        Mode("775");
        if (!PrivateGroupWithAcl("-d", "-m", "u:65534:rwx")) return;
        Assert.Equal("a component is writable by group and carries an extended ACL", Refusal());
    }

    [Fact]
    public void A_private_group_component_without_an_acl_opens()
    {
        Mode("775");
        TableDirectoryHandle.AccountsForTests.Value = g => new([], [(Me, g)]);
        Opens();
    }

    [Fact]
    public void An_unsupported_acl_model_is_refused_on_any_component()
    {
        Mode("755");
        TableDirectoryHandle.XattrNamesForTests.Value = _ => ["user.note", "system.nfs4_acl"];
        Assert.Equal("a component carries an ACL model this check does not support", Refusal());
    }

    // ---------------- must 2: the account sources ----------------

    private void Write(string rel, string text)
    {
        var path = Path.Combine(_accounts, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private uint MyGid => uint.Parse(File.ReadAllText("/proc/self/status").Split('\n').First(l => l.StartsWith("Gid:")).Split('\t', StringSplitOptions.RemoveEmptyEntries)[2]);

    private void FakeHost()
    {
        Mode("775");
        TableDirectoryHandle.AccountRootForTests.Value = _accounts;
        Write("etc/nsswitch.conf", "# fixture\npasswd:         files systemd\ngroup:          files systemd\nshadow: files\n");
        Write("etc/passwd", $"root:x:0:0:root:/root:/bin/bash\nme:x:{Me}:{MyGid}::/home/me:/bin/sh\nnobody:x:65534:65534::/:/usr/sbin/nologin\n");
        Write("etc/group", $"root:x:0:\nme:x:{MyGid}:\nsudo:x:27:me\n");
        Write("run/systemd/userdb/io.systemd.DynamicUser", "");
    }

    private void RefusedWith(string needle)
    {
        var text = Refusal();
        Assert.StartsWith("a component is writable by group and its account sources are not verified: ", text);
        Assert.Contains(needle, text);
    }

    [Fact]
    public void Verified_sources_with_a_private_group_open()
    {
        FakeHost();
        if (MyGid >= TableDirectoryHandle.SystemdFirstId) return;
        Opens();
        Write("etc/nsswitch.conf", "passwd: files\ngroup: files\n");
        Opens();
    }

    [Theory]
    [InlineData("passwd: files sss")]
    [InlineData("passwd: files ldap")]
    [InlineData("passwd: compat")]
    [InlineData("passwd: files [NOTFOUND=return] systemd")]
    [InlineData("passwd: systemd")]
    public void Unenumerable_or_unknown_nss_sources_refuse(string line)
    {
        FakeHost();
        Write("etc/nsswitch.conf", $"{line}\ngroup: files\n");
        RefusedWith("not a verified account source set");
    }

    [Fact]
    public void Initgroups_a_missing_group_line_or_a_repeated_line_refuse()
    {
        FakeHost();
        Write("etc/nsswitch.conf", "passwd: files\ngroup: files\ninitgroups: files winbind\n");
        RefusedWith("initgroups");
        Write("etc/nsswitch.conf", "passwd: files\n");
        RefusedWith("no group line");
        Write("etc/nsswitch.conf", "passwd: files\npasswd: files sss\ngroup: files\n");
        RefusedWith("twice");
    }

    [Theory]
    [InlineData("etc/nsswitch.conf")]
    [InlineData("etc/passwd")]
    [InlineData("etc/group")]
    public void An_unreadable_source_refuses(string rel)
    {
        FakeHost();
        File.Move(Path.Combine(_accounts, rel), Path.Combine(_accounts, rel + ".away"));
        RefusedWith($"/{rel} could not be read");
        File.Move(Path.Combine(_accounts, rel + ".away"), Path.Combine(_accounts, rel));
        if (Me == 0) return;
        File.SetUnixFileMode(Path.Combine(_accounts, rel), UnixFileMode.None);
        RefusedWith($"/{rel} could not be read");
    }

    [Fact]
    public void Malformed_or_compat_lines_refuse()
    {
        FakeHost();
        Write("etc/passwd", $"me:x:{Me}:{MyGid}::/home/me:/bin/sh\nbroken:x:1\n");
        RefusedWith("/etc/passwd has a malformed line");
        Write("etc/passwd", $"me:x:{Me}:{MyGid}::/home/me:/bin/sh\n+@netgroup::::::\n");
        RefusedWith("compat (+/-) line");
        Write("etc/passwd", $"me:x:{Me}:{MyGid}::/home/me:/bin/sh\n");
        Write("etc/group", $"me:x:{MyGid}:\n-somegroup\n");
        RefusedWith("compat (+/-) line");
    }

    [Fact]
    public void Another_account_in_the_group_is_refused_by_the_rule()
    {
        FakeHost();
        Write("etc/passwd", $"me:x:{Me}:{MyGid}::/h:/bin/sh\nother:x:{Me + 7}:{MyGid}::/h:/bin/sh\n");
        Assert.Equal("a component is writable by group or other", Refusal());
        Write("etc/passwd", $"me:x:{Me}:{MyGid}::/h:/bin/sh\n");
        Write("etc/group", $"me:x:{MyGid}:\nalias:x:{MyGid}:someone\n");
        Assert.Equal("a component is writable by group or other", Refusal());
    }

    [Fact]
    public void Nss_systemd_records_or_services_beyond_the_verified_set_refuse()
    {
        FakeHost();
        foreach (var rel in TableDirectoryHandle.SystemdRecordStores)
        {
            Write($"{rel}/x.user", "{}");
            RefusedWith($"record store /{rel} is not empty");
            Directory.Delete(Path.Combine(_accounts, rel), true);
        }
        Write("run/systemd/userdb/io.systemd.Home", "");
        RefusedWith("unverified userdb service is registered: io.systemd.Home");
    }

    [Fact]
    public void A_gid_in_an_nss_systemd_range_refuses()
    {
        FakeHost();
        TableDirectoryHandle.ProcessGidForTests.Value = 61200;
        var e = Assert.Throws<TableFileIo.RefusedException>(() => TableDirectoryHandle.IsOwnPrivateGroup(61200));
        Assert.Contains("in an id range nss-systemd allocates", e.Message);
    }

    [Fact]
    public void This_host_is_a_verified_source_set()
    {
        // C3: main as it is today (files systemd, no userdb records, DynamicUser only) passes.
        var facts = TableDirectoryHandle.ReadAccounts(MyGid)!;
        Assert.Contains((Me, MyGid), facts.Users);
        Assert.Empty(facts.GroupMembers);
    }
}

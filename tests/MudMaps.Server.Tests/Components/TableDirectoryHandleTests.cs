using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The table folder handle (design r2 §4 must 3, §8 items 3 and 4, §12.2, §13.0): the component-wise open with the
/// ancestor rule, fd-relative reads and writes, the server's identity folder, and the generator's <c>--out</c> rule.
/// </summary>
public sealed class TableDirectoryHandleTests
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static string NewRoot() => Directory.CreateTempSubdirectory("mm-handle-").FullName;

    private static string Mkdir(string path, UnixFileMode mode = Private)
    {
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, mode);
        return path;
    }

    private static string Refusal(Action a) => Assert.Throws<TableFileIo.RefusedException>(a).Message;

    // ---------------- the component-wise open (§12.2, §13.0) ----------------

    [Fact]
    public void A_strict_path_opens_and_its_identity_is_the_folders()
    {
        var dir = Mkdir(Path.Combine(NewRoot(), "a"));
        using var h = TableDirectoryHandle.Open(dir, ownerRule: true);
        var st = new DirectoryInfo(dir);
        Assert.True(st.Exists);
        Assert.Equal(h.Identity, TableDirectoryHandle.Open(dir, ownerRule: false).Identity);
    }

    [Fact]
    public void A_link_at_any_component_is_refused()
    {
        var root = NewRoot();
        var real = Mkdir(Path.Combine(root, "real"));
        Mkdir(Path.Combine(real, "inner"));
        // The link as an ancestor, and as the final component.
        File.CreateSymbolicLink(Path.Combine(root, "link"), real);
        Assert.Equal("a component is a link or not a directory", Refusal(() => TableDirectoryHandle.Open(Path.Combine(root, "link", "inner"), true)));
        Assert.Equal("a component is a link or not a directory", Refusal(() => TableDirectoryHandle.Open(Path.Combine(root, "link"), true)));
        Assert.Equal("a component is a link or not a directory", Refusal(() => TableDirectoryHandle.Open(Path.Combine(root, "link"), false)));
        using var h = TableDirectoryHandle.Open(root, true);
        Assert.Equal("a component is a link or not a directory", Refusal(() => h.OpenChild("link", true)));
    }

    private static TableDirectoryHandle.AccountFacts PrivateGroup() => new([], [(TableDirectoryHandle.ProcessUid, 4242u)]);

    [Theory]
    [InlineData("757")]
    [InlineData("777")]
    [InlineData("1777")]
    public void An_other_writable_ancestor_is_refused_sticky_or_not_even_in_a_private_group(string mode)
    {
        var root = NewRoot();
        var mid = Mkdir(Path.Combine(root, "mid"));
        var leaf = Mkdir(Path.Combine(mid, "leaf"));
        File.SetUnixFileMode(mid, (UnixFileMode)Convert.ToInt32(mode, 8));
        TableDirectoryHandle.AccountsForTests.Value = _ => PrivateGroup();
        try
        {
            Assert.Equal("a component is writable by group or other", Refusal(() => TableDirectoryHandle.Open(leaf, true)));
            // The server waives the owner rule, never the mode rule.
            Assert.Equal("a component is writable by group or other", Refusal(() => TableDirectoryHandle.Open(leaf, false)));
        }
        finally
        {
            TableDirectoryHandle.AccountsForTests.Value = null;
        }
        File.SetUnixFileMode(mid, Private);
        TableDirectoryHandle.Open(leaf, true).Dispose();
    }

    // ---------------- the private-group exception (§13.0 as amended at integration) ----------------

    /// <summary>A leaf under a group-writable <c>mid</c> whose gid is the process's (mkdir gives it the effective gid).</summary>
    private static string GroupWritableAncestor(string mode = "775")
    {
        var root = NewRoot();
        var mid = Mkdir(Path.Combine(root, "mid"));
        var leaf = Mkdir(Path.Combine(mid, "leaf"));
        File.SetUnixFileMode(mid, (UnixFileMode)Convert.ToInt32(mode, 8));
        return leaf;
    }

    private static void WithAccounts(Func<uint, TableDirectoryHandle.AccountFacts?> facts, Action a, uint? processGid = null)
    {
        TableDirectoryHandle.AccountsForTests.Value = facts;
        TableDirectoryHandle.ProcessGidForTests.Value = processGid;
        try { a(); }
        finally
        {
            TableDirectoryHandle.AccountsForTests.Value = null;
            TableDirectoryHandle.ProcessGidForTests.Value = null;
        }
    }

    [Theory]
    [InlineData("775")]
    [InlineData("770")]
    [InlineData("1775")]
    public void A_group_writable_ancestor_in_the_processs_own_private_group_opens(string mode)
    {
        var leaf = GroupWritableAncestor(mode);
        WithAccounts(_ => PrivateGroup(), () =>
        {
            TableDirectoryHandle.Open(leaf, true).Dispose();
            TableDirectoryHandle.Open(leaf, false).Dispose();
        });
    }

    [Fact]
    public void A_group_writable_ancestor_whose_group_lists_a_member_is_refused()
    {
        var leaf = GroupWritableAncestor();
        WithAccounts(_ => new([ "someone" ], [(TableDirectoryHandle.ProcessUid, 4242u)]), () =>
        {
            Assert.Equal("a component is writable by group or other", Refusal(() => TableDirectoryHandle.Open(leaf, true)));
            Assert.Equal("a component is writable by group or other", Refusal(() => TableDirectoryHandle.Open(leaf, false)));
        });
    }

    [Fact]
    public void A_group_writable_ancestor_that_is_another_users_primary_group_is_refused()
    {
        var leaf = GroupWritableAncestor();
        WithAccounts(g => new([], [(TableDirectoryHandle.ProcessUid, g), (TableDirectoryHandle.ProcessUid + 1, g)]), () =>
            Assert.Equal("a component is writable by group or other", Refusal(() => TableDirectoryHandle.Open(leaf, true))));
        // The process user's own entry with that primary gid is not "another" user.
        WithAccounts(g => new([], [(TableDirectoryHandle.ProcessUid, g)]), () => TableDirectoryHandle.Open(leaf, true).Dispose());
    }

    [Fact]
    public void A_group_writable_ancestor_of_another_gid_is_refused_without_reading_the_databases()
    {
        var leaf = GroupWritableAncestor();
        var read = 0;
        WithAccounts(_ => { read++; return PrivateGroup(); }, () =>
            Assert.Equal("a component is writable by group or other", Refusal(() => TableDirectoryHandle.Open(leaf, true))),
            processGid: 999_999u);
        Assert.Equal(0, read);
    }

    [Fact]
    public void A_group_writable_ancestor_is_refused_when_the_databases_cannot_be_read()
    {
        var leaf = GroupWritableAncestor();
        WithAccounts(_ => null, () => Assert.Equal("a component is writable by group and the user and group databases could not be read",
            Refusal(() => TableDirectoryHandle.Open(leaf, true))));
    }

    [Fact]
    public void The_generators_own_folder_stays_strict_in_a_private_group()
    {
        // The amendment covers the components; the generator's final folder rule (§12.2) is unchanged.
        var root = NewRoot();
        var dir = Mkdir(Path.Combine(root, "own"), (UnixFileMode)Convert.ToInt32("775", 8));
        WithAccounts(_ => PrivateGroup(), () =>
        {
            using var h = TableDirectoryHandle.Open(dir, true);
            Assert.Equal("the folder is writable by group or other", Refusal(h.RequireOwnedBySelf));
        });
    }

    [Fact]
    public void The_real_databases_are_read_for_the_processs_own_gid()
    {
        // The libc read itself (getgrgid_r, getpwent_r): this user appears among the users, so the pass read real entries.
        var facts = TableDirectoryHandle.ReadAccounts(GetEgidForTest());
        Assert.NotNull(facts);
        Assert.Contains(facts!.Users, u => u.Uid == TableDirectoryHandle.ProcessUid);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEgidForTest();

    [Fact]
    public void Tmp_itself_is_refused_because_there_is_no_sticky_exception()
    {
        Assert.Equal("a component is writable by group or other", Refusal(() => TableDirectoryHandle.Open("/tmp", false)));
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("/a/../b")]
    [InlineData("/a/./b")]
    public void Only_absolute_normal_paths_open(string path)
    {
        Refusal(() => TableDirectoryHandle.Open(path, true));
    }

    [Fact]
    public void A_missing_path_is_missing_and_a_missing_child_is_null()
    {
        var root = NewRoot();
        Assert.Equal("missing", Refusal(() => TableDirectoryHandle.Open(Path.Combine(root, "none"), true)));
        using var h = TableDirectoryHandle.Open(root, true);
        Assert.Null(h.OpenChild("none", true));
    }

    [Fact]
    public void The_owner_rule_accepts_this_user_and_root_owned_ancestors()
    {
        // Every ancestor of the strict base is root's or this user's (that is why it was chosen); /proc is root's.
        TableDirectoryHandle.Open(NewRoot(), ownerRule: true).Dispose();
        Assert.True(TableDirectoryHandle.ProcessUid > 0);
    }

    // ---------------- fd-relative reads and writes (§12.2) ----------------

    [Fact]
    public void Reads_and_writes_go_through_the_handle_and_a_link_at_a_file_is_refused()
    {
        var dir = Mkdir(Path.Combine(NewRoot(), "f"));
        using var h = TableDirectoryHandle.Open(dir, true);
        h.WriteAtomic("a.json", "{}"u8.ToArray(), 1 << 20);
        Assert.Equal("{}", Encoding.UTF8.GetString(h.ReadBounded("a.json", 10)));
        // Readable by "other" (the production host's container user reads the mount as other) and writable by the owner only.
        var mode = (int)File.GetUnixFileMode(Path.Combine(dir, "a.json"));
        Assert.NotEqual(0, mode & Convert.ToInt32("004", 8));
        Assert.Equal(0, mode & Convert.ToInt32("022", 8));
        File.CreateSymbolicLink(Path.Combine(dir, "b.json"), Path.Combine(dir, "a.json"));
        Assert.Equal("could not be opened", Refusal(() => h.ReadBounded("b.json", 10)));
        Assert.False(h.FileExists("b.json"));
        Assert.DoesNotContain(h.RegularFiles(), f => f.Name == "b.json");
        Mkdir(Path.Combine(dir, "sub"));
        Assert.Equal("not a regular file", Refusal(() => h.ReadBounded("sub", 10)));
        h.Delete("a.json");
        Assert.False(File.Exists(Path.Combine(dir, "a.json")));
        h.Delete("a.json"); // absent: not an error
    }

    [Fact]
    public void A_folder_renamed_away_and_replaced_by_a_link_keeps_receiving_the_writes()
    {
        var root = NewRoot();
        var dir = Mkdir(Path.Combine(root, "t"));
        var other = Mkdir(Path.Combine(root, "other"));
        using var h = TableDirectoryHandle.Open(dir, true);
        h.WriteAtomic("before.json", "1"u8.ToArray(), 1 << 20);
        // After the open: the folder moves away and a link to another writable folder takes its name.
        Directory.Move(dir, Path.Combine(root, "moved"));
        File.CreateSymbolicLink(dir, other);
        h.WriteAtomic("after.json", "2"u8.ToArray(), 1 << 20);
        h.Delete("before.json");
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
        Assert.Equal(["after.json"], Directory.EnumerateFiles(Path.Combine(root, "moved")).Select(Path.GetFileName));
        Assert.Equal("2", Encoding.UTF8.GetString(h.ReadBounded("after.json", 10)));
        // The leftover scan and the size sum see the opened inode too.
        File.WriteAllText(Path.Combine(other, "x.api.json.tmp-1-0123456789abcdef0123456789abcdef"), "x");
        Assert.Equal(0, h.DeleteLeftoverTemporaryFiles());
        Assert.Single(Directory.EnumerateFiles(other));
    }

    [Fact]
    public void The_lock_is_taken_through_the_handle_and_a_second_lock_is_refused()
    {
        var dir = Mkdir(Path.Combine(NewRoot(), "l"));
        using var h = TableDirectoryHandle.Open(dir, true);
        using (var first = h.TryLock())
        {
            Assert.NotNull(first);
            using var h2 = TableDirectoryHandle.Open(dir, true);
            Assert.Null(h2.TryLock());
        }
        using var again = h.TryLock();
        Assert.NotNull(again);
        // A link at the lock name is never followed.
        var dir2 = Mkdir(Path.Combine(NewRoot(), "l2"));
        File.CreateSymbolicLink(Path.Combine(dir2, TableFileIo.LockName), Path.Combine(dir, "elsewhere"));
        using var h3 = TableDirectoryHandle.Open(dir2, true);
        Assert.Equal("lock file could not be opened", Refusal(() => h3.TryLock()));
        Assert.False(File.Exists(Path.Combine(dir, "elsewhere")));
    }

    [Fact]
    public void A_write_stopped_before_its_rename_leaves_no_temporary_file()
    {
        var dir = Mkdir(Path.Combine(NewRoot(), "w"));
        using var h = TableDirectoryHandle.Open(dir, true);
        h.WriteAtomic("a.json", "old"u8.ToArray(), 1 << 20);
        Assert.Throws<IOException>(() => h.WriteAtomic("a.json", "new"u8.ToArray(), 1 << 20, () => throw new IOException("killed")));
        Assert.Equal(["a.json"], Directory.EnumerateFiles(dir).Select(Path.GetFileName));
        Assert.Equal("old", File.ReadAllText(Path.Combine(dir, "a.json")));
    }

    // ---------------- the server's identity folder (§8 item 3) ----------------

    private static TableFileLoader Loader(string root, ComponentTables tables) =>
        new(Options.Create(new ComponentOptions { Enabled = true, TableDirectory = root }), tables, TimeProvider.System, NullLogger<TableFileLoader>.Instance);

    [Fact]
    public void The_server_opens_its_own_identity_folder_through_the_root()
    {
        var root = NewRoot();
        Assert.Null(TableFileLoader.OpenTables(root)); // no folder yet: not ready
        Assert.Null(TableFileLoader.OpenTables(Path.Combine(root, "absent"))); // no root: not ready
        var dir = Mkdir(Path.Combine(root, TestTables.IdentityDir), (UnixFileMode)Convert.ToInt32("755", 8));
        using var h = TableFileLoader.OpenTables(root);
        Assert.NotNull(h);
        Assert.Equal(TableDirectoryHandle.Open(dir, false).Identity, h!.Identity);
    }

    [Fact]
    public async Task A_link_at_the_identity_folder_is_refused_and_nothing_loads()
    {
        var root = NewRoot();
        var real = Mkdir(Path.Combine(root, "real"));
        File.WriteAllText(Path.Combine(real, TableFile.IndexName), "{}");
        File.CreateSymbolicLink(Path.Combine(root, TestTables.IdentityDir), real);
        Assert.Equal("a component is a link or not a directory", Refusal(() => TableFileLoader.OpenTables(root)));
        var tables = new ComponentTables();
        var loader = Loader(root, tables);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(1, loader.RefusedIndexWarnings);
        Assert.Same(ComponentsSnapshot.Empty, tables.Snapshot);
    }

    [Fact]
    public async Task A_foreign_versions_folder_and_the_flat_set_are_never_opened()
    {
        var root = NewRoot();
        // A complete-looking set for another version and a flat index at the root: neither is this build's folder.
        var foreign = Mkdir(Path.Combine(root, "t1-v4"));
        File.WriteAllText(Path.Combine(foreign, TableFile.IndexName), "not json");
        File.WriteAllText(Path.Combine(root, TableFile.IndexName), "not json");
        var tables = new ComponentTables();
        var loader = Loader(root, tables);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Equal(0, loader.RefusedIndexWarnings);
        Assert.Equal(0, loader.IndexParses);
        Assert.Same(ComponentsSnapshot.Empty, tables.Snapshot);
    }

    [Fact]
    public async Task A_group_writable_root_in_a_shared_group_is_refused_by_the_server()
    {
        var root = NewRoot();
        Mkdir(Path.Combine(root, TestTables.IdentityDir));
        File.SetUnixFileMode(root, (UnixFileMode)Convert.ToInt32("775", 8));
        TableDirectoryHandle.AccountsForTests.Value = _ => new(["someone"], []);
        try
        {
            var loader = Loader(root, new ComponentTables());
            await loader.LoadAsync(CancellationToken.None);
            Assert.Equal(1, loader.RefusedIndexWarnings);
        }
        finally
        {
            TableDirectoryHandle.AccountsForTests.Value = null;
        }
    }

    [Fact]
    public void The_servers_identity_folder_swapped_for_a_link_after_the_open_is_not_followed()
    {
        var root = NewRoot();
        var dir = Mkdir(Path.Combine(root, TestTables.IdentityDir));
        File.WriteAllText(Path.Combine(dir, TableFile.IndexName), "original");
        var other = Mkdir(Path.Combine(root, "other"));
        File.WriteAllText(Path.Combine(other, TableFile.IndexName), "replacement");
        using var h = TableFileLoader.OpenTables(root)!;
        Directory.Move(dir, Path.Combine(root, "moved"));
        File.CreateSymbolicLink(dir, other);
        Assert.Equal("original", Encoding.UTF8.GetString(h.ReadBounded(TableFile.IndexName, 100)));
    }

    // ---------------- the generator's --out rule (§8 item 4) ----------------

    private static Task<int> Gen(TextWriter err, params string[] args) =>
        TableGenCommand.RunAsync(args, TextWriter.Null, err, CancellationToken.None, ComponentManifest.Default);

    [Fact]
    public async Task An_out_whose_name_is_not_the_builds_identity_folder_exits_3_and_writes_nothing()
    {
        var root = NewRoot();
        foreach (var name in new[] { "tables", "t1-v4", "t1-v1", "t2-v2" })
        {
            var dir = Mkdir(Path.Combine(root, name));
            var err = new StringWriter();
            Assert.Equal(TableGenCommand.Refused, await Gen(err, "index", "--out", dir));
            Assert.Contains("not this build's own table folder", err.ToString(), StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
        }
        // The root itself (today's flat layout) is refused the same way.
        var e2 = new StringWriter();
        Assert.Equal(TableGenCommand.Refused, await Gen(e2, "index", "--out", root));
        Assert.DoesNotContain(Directory.EnumerateFiles(root), f => true);
    }

    [Fact]
    public async Task An_out_that_is_a_link_or_under_a_link_or_relative_exits_3_and_writes_nothing()
    {
        var root = NewRoot();
        var real = Mkdir(Path.Combine(root, "real"));
        var realId = Mkdir(Path.Combine(real, TestTables.IdentityDir));
        var link = Path.Combine(root, TestTables.IdentityDir);
        File.CreateSymbolicLink(link, realId);
        File.CreateSymbolicLink(Path.Combine(root, "via"), real);
        foreach (var path in new[] { link, Path.Combine(root, "via", TestTables.IdentityDir), TestTables.IdentityDir })
        {
            var err = new StringWriter();
            Assert.Equal(TableGenCommand.Refused, await Gen(err, "index", "--out", path));
            Assert.Empty(Directory.EnumerateFileSystemEntries(realId));
        }
    }

    [Fact]
    public async Task A_group_writable_or_missing_out_exits_3_and_writes_nothing()
    {
        var root = NewRoot();
        var dir = Mkdir(Path.Combine(root, TestTables.IdentityDir), (UnixFileMode)Convert.ToInt32("770", 8));
        var err = new StringWriter();
        Assert.Equal(TableGenCommand.Refused, await Gen(err, "index", "--out", dir));
        Assert.Contains("writable by group or other", err.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
        Directory.Delete(dir);
        Assert.Equal(TableGenCommand.Refused, await Gen(new StringWriter(), "index", "--out", dir));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task The_builds_own_identity_folder_is_accepted_and_written_through_the_handle()
    {
        var dir = TestTables.NewFolder("mm-handle-ok-");
        var err = new StringWriter();
        Assert.Equal(TableGenCommand.Ok, await Gen(err, "index", "--out", dir + "/"));
        Assert.True(File.Exists(Path.Combine(dir, TableFile.IndexName)), err.ToString());
        Assert.Empty(Directory.EnumerateFiles(TestTables.Root(dir)));
    }
}

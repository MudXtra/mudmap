using System.Diagnostics;
using System.Text.Json.Nodes;
using MudMaps.Server.Components;
using MudMaps.Server.Research;

namespace MudMaps.Server.Tests;

/// <summary>The four lookup answers and their caps (phase 2 lookup door).</summary>
public sealed class LookupToolTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lookup-root-").FullName;
    private readonly string _out = Directory.CreateTempSubdirectory("lookup-out-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
        try { Directory.Delete(_out, true); } catch (IOException) { }
    }

    /// <summary>A method named only from .razor markup is a usage. The FormatTooltip shape.</summary>
    [Fact]
    public void A_method_named_only_from_razor_markup_is_a_usage()
    {
        Commit("one/Lib",
            ("Host.cs", "namespace One;\npublic class Host { public void FormatTooltip() {} }\n"),
            ("Page.razor", "@namespace One\n<MudButton>@FormatTooltip()</MudButton>\n"));
        var text = Answer("find_usages", new JsonObject { ["name"] = "FormatTooltip" });
        Assert.Contains("Page.razor", text, StringComparison.Ordinal);
        Assert.Contains("FormatTooltip", text, StringComparison.Ordinal);
    }

    /// <summary>One type in two partials is one answer. Two types with one spelling are a candidate list, capped at 12.</summary>
    [Fact]
    public void Partials_are_one_answer_and_two_spellings_are_capped_candidates()
    {
        var files = new List<(string, string)>
        {
            ("OneA.cs", "namespace One;\npublic partial class One { public int A => 1; }\n"),
            ("OneB.cs", "namespace One;\npublic partial class One { public int B => 2; }\n"),
        };
        for (var i = 0; i < 13; i++) files.Add(($"Twin{i:00}.cs", $"namespace T{i:00};\npublic class Twin {{}}\n"));
        Commit("one/Lib", files.ToArray());
        var one = Answer("find_symbol", new JsonObject { ["name"] = "One" });
        Assert.Contains("OneA.cs", one, StringComparison.Ordinal);
        Assert.Contains("OneB.cs", one, StringComparison.Ordinal);
        Assert.DoesNotContain("types named", one, StringComparison.Ordinal);
        var twins = Answer("find_symbol", new JsonObject { ["name"] = "Twin" });
        Assert.Contains("13 types named Twin. Showing 12 of 13.", twins, StringComparison.Ordinal);
        Assert.DoesNotContain("T12", twins, StringComparison.Ordinal);
    }

    /// <summary>Bases come back in order. A grandchild is not in find_derived.</summary>
    [Fact]
    public void Bases_are_in_order_and_a_grandchild_is_not_derived()
    {
        Commit("one/Lib", ("Chain.cs", """
            namespace One;
            public class A : ComponentBase { }
            public class B : A { }
            public class C : B { }
            """));
        var bases = Answer("find_bases", new JsonObject { ["name"] = "C" });
        var a = bases.IndexOf("class A :", StringComparison.Ordinal);
        var b = bases.IndexOf("class B :", StringComparison.Ordinal);
        var c = bases.IndexOf("class C :", StringComparison.Ordinal);
        Assert.True(c >= 0 && c < b && b < a, bases);
        Assert.Contains("external ComponentBase", bases, StringComparison.Ordinal);
        var derived = Answer("find_derived", new JsonObject { ["name"] = "A" });
        Assert.Contains("B", derived, StringComparison.Ordinal);
        Assert.DoesNotContain("class C", derived, StringComparison.Ordinal);
    }

    [Fact]
    public void Bases_print_interface_names_not_resolved_id_arities()
    {
        Commit("one/Lib", ("Interfaces.cs", "namespace One; public interface IResolved { } public class Host : IResolved, IMissing { }"));
        var bases = Answer("find_bases", new JsonObject { ["name"] = "Host" });
        Assert.Contains("implements IResolved, IMissing", bases, StringComparison.Ordinal);
        Assert.DoesNotContain("implements 0", bases, StringComparison.Ordinal);
    }

    /// <summary>repo omitted selects the one declaring repository. all false hides another repository. all true caps each repository.</summary>
    [Fact]
    public void Repo_omitted_selects_one_repository_and_all_caps_each_repository()
    {
        Commit("one/Lib", ("Only.cs", "namespace One;\npublic class Unique { }\npublic class Host { public void FormatTooltip() {} }\n" + string.Join('\n', Enumerable.Range(0, 8).Select(i => $"// FormatTooltip {i}"))));
        Commit("two/Other",
            ("Ext.cs", "namespace Two;\npublic class Ext : Unique { public void M() { FormatTooltip(); } }\n"),
            ("Shared.cs", "namespace Two;\npublic class Shared { }\n"));
        CommitAdd("one/Lib", ("Shared.cs", "namespace One;\npublic class Shared { }\n"));
        var unique = Answer("find_symbol", new JsonObject { ["name"] = "Unique" }, "one/Lib", "two/Other");
        Assert.Contains("one/Lib @", unique, StringComparison.Ordinal);
        var hidden = Answer("find_derived", new JsonObject { ["name"] = "Unique" }, "one/Lib", "two/Other");
        Assert.DoesNotContain("Ext", hidden, StringComparison.Ordinal);
        var shown = Answer("find_derived", new JsonObject { ["name"] = "Unique", ["all"] = true }, "one/Lib", "two/Other");
        Assert.Contains("Ext", shown, StringComparison.Ordinal);
        var several = Answer("find_usages", new JsonObject { ["name"] = "Shared", ["all"] = true }, "one/Lib", "two/Other");
        Assert.Contains("types named Shared", several, StringComparison.Ordinal);
        Assert.DoesNotContain("FormatTooltip", several, StringComparison.Ordinal);
        var capped = Answer("find_usages", new JsonObject { ["name"] = "FormatTooltip", ["all"] = true }, "one/Lib", "two/Other");
        Assert.Contains("Ext.cs", capped, StringComparison.Ordinal);
        var oneLines = capped.Split('\n').Count(l => l.Contains("FormatTooltip", StringComparison.Ordinal) && l.Contains("one/", StringComparison.Ordinal) || l.StartsWith("// FormatTooltip", StringComparison.Ordinal) || l.Contains("Host.cs", StringComparison.Ordinal));
        Assert.True(capped.Split('\n').Count(l => l.Contains("FormatTooltip", StringComparison.Ordinal)) <= 7, capped);
    }

    /// <summary>
    /// F2, the FilterAsync shape: a member declared twice used to come back as a candidate list with no call sites.
    /// Both declarations and all three call sites are returned, call sites first, and another repository is counted.
    /// </summary>
    [Fact]
    public void A_member_declared_twice_returns_every_call_site()
    {
        Commit("one/Lib",
            ("Tree.cs", "namespace One;\npublic class Tree { public Task FilterAsync() => Task.CompletedTask; }\n"),
            ("Hierarchy.cs", "namespace One;\npublic static class Hierarchy { public static Task FilterAsync(int x) => Task.CompletedTask; }\n"),
            ("Uses.cs", "namespace One;\npublic class Uses\n{\n    async Task A(Tree t) { await t.FilterAsync(); }\n    async Task B() { await Hierarchy.FilterAsync(1); }\n}\n"),
            ("Page.razor", "@namespace One\n<button @onclick=\"@(() => _tree.FilterAsync())\">x</button>\n"));
        Commit("two/Other", ("Far.cs", "namespace Two;\npublic class Far { void M(One.Tree t) { t.FilterAsync(); } }\n"));
        var text = Answer("find_usages", new JsonObject { ["name"] = "FilterAsync" }, "one/Lib", "two/Other");
        Assert.DoesNotContain("named FilterAsync", text, StringComparison.Ordinal);
        Assert.Contains("Tree.cs:2", text, StringComparison.Ordinal);
        Assert.Contains("Hierarchy.cs:2", text, StringComparison.Ordinal);
        var lines = text.Split('\n');
        var block = Array.FindIndex(lines, l => l.StartsWith("one/Lib ", StringComparison.Ordinal) && !l.Contains('@', StringComparison.Ordinal));
        Assert.True(block > 0, text);
        Assert.Equal("one/Lib 5", lines[block]);
        var hits = lines.Skip(block + 1).TakeWhile(l => !l.Contains("more in", StringComparison.Ordinal)).ToList();
        Assert.Equal(["Page.razor:2", "Uses.cs:4", "Uses.cs:5"], hits.Take(3).Select(l => l[..l.IndexOf("  ", StringComparison.Ordinal)]).Order(StringComparer.Ordinal));
        Assert.All(hits.Skip(3), l => Assert.Matches("^(Tree|Hierarchy)\\.cs:2  ", l));
        Assert.EndsWith("1 more in 1 other repository; all=true shows them", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Far.cs", text, StringComparison.Ordinal);
        var everywhere = Answer("find_usages", new JsonObject { ["name"] = "FilterAsync", ["all"] = true }, "one/Lib", "two/Other");
        Assert.Contains("Far.cs:2", everywhere, StringComparison.Ordinal);
        var symbol = Answer("find_symbol", new JsonObject { ["name"] = "FilterAsync" }, "one/Lib", "two/Other");
        Assert.Contains("2 members named FilterAsync.", symbol, StringComparison.Ordinal);
    }

    /// <summary>The whole answer stops at 6,000 characters.</summary>
    [Fact]
    public void The_answer_stops_at_6000_characters()
    {
        var slices = new List<LookupShard.RepoSlice>();
        var order = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var repo = $"o{i:00}/" + new string('r', 70);
            order.Add(repo);
            var hits = Enumerable.Range(0, 20).Select(n => new LookupShard.Hit($"f{n}.cs", n + 1, new string('x', 180))).ToList();
            var symbols = i == 0
                ? new List<LookupShard.Symbol>
                {
                    new("class", "Wide", 0, "", "N", "public", [new LookupShard.Site("a.cs", 1, new string('y', 180))], [], null, null, []) { Repo = repo },
                }
                : [];
            slices.Add(new LookupShard.RepoSlice(repo, new string('a', 40), DateTimeOffset.UnixEpoch, true, null, symbols,
                new Dictionary<string, LookupShard.Posting>(StringComparer.Ordinal) { ["Wide"] = new(5000, hits) }, []));
        }
        var text = LookupTools.Render(new LookupShard.LookupIndex(slices), "find_usages", new JsonObject { ["name"] = "Wide", ["all"] = true }, order);
        Assert.Equal(6000, text.Length);
        Assert.DoesNotContain(order[^1], text, StringComparison.Ordinal);
    }

    /// <summary>An empty index says the source is unavailable and does not invent a search.</summary>
    [Fact]
    public void A_missing_index_says_unavailable()
    {
        var text = LookupTools.Render(LookupShard.LookupIndex.Empty, "find_symbol", new JsonObject { ["name"] = "MudButton" }, ["one/Lib"]);
        Assert.Equal("the source index is unavailable", text);
    }

    private string Answer(string tool, JsonObject args, params string[] repos)
    {
        if (repos.Length == 0) repos = ["one/Lib"];
        var code = LookupBuilder.Build(new LookupBuilder.Request(_out, _root, repos, TimeSpan.FromSeconds(30)), TextWriter.Null, CancellationToken.None);
        Assert.Equal(0, code);
        return LookupTools.Render(LookupShard.LookupIndex.Load(_out), tool, args, repos);
    }

    private void Commit(string repo, params (string Path, string Text)[] files) => Write(repo, false, files);

    private void CommitAdd(string repo, params (string Path, string Text)[] files) => Write(repo, true, files);

    private void Write(string repo, bool append, params (string Path, string Text)[] files)
    {
        var slash = repo.IndexOf('/');
        var dir = Path.Combine(_root, repo[..slash], repo[(slash + 1)..]);
        Directory.CreateDirectory(dir);
        if (!append)
        {
            Git(dir, "init");
            Git(dir, "config", "user.email", "t@example.com");
            Git(dir, "config", "user.name", "t");
        }
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        Git(dir, "add", "-A");
        Git(dir, "commit", "-m", "t");
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("safe.directory=*");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var errTask = process.StandardError.ReadToEndAsync();
        var outTask = process.StandardOutput.ReadToEndAsync();
        process.WaitForExit();
        var err = errTask.GetAwaiter().GetResult();
        outTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException(err);
    }
}

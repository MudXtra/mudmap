using System.Diagnostics;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>The lookup builder's parser and shard rules (phase 2 lookup door).</summary>
public sealed class LookupBuilderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lookup-root-").FullName;
    private readonly string _out = Directory.CreateTempSubdirectory("lookup-out-").FullName;

    public void Dispose()
    {
        TryDelete(_root);
        TryDelete(_out);
    }

    /// <summary>A record and an expression-bodied member are declarations. ctags missed both.</summary>
    [Fact]
    public void A_record_and_an_expression_bodied_member_are_declarations()
    {
        var repo = "one/Lib";
        Commit(repo, ("Types.cs", """
            namespace One;
            public record Rec(int X)
            {
                public int Twice => X * 2;
            }
            """));
        var index = Build(repo);
        var symbols = index.Find(repo)!.Symbols;
        Assert.Contains(symbols, s => s.Kind == "record" && s.Name == "Rec");
        Assert.Contains(symbols, s => s.Kind == "property" && s.Name == "Twice");
    }

    /// <summary>@inherits and @implements are read. Markup is not parsed as C#.</summary>
    [Fact]
    public void Razor_inherits_and_implements_are_read_and_markup_is_not()
    {
        var repo = "one/Lib";
        Commit(repo,
            ("Base.cs", """
                namespace Lib;
                public abstract class Base { }
                public interface IThing { }
                """),
            ("Widget.razor", """
                @namespace Lib
                @inherits Base
                @implements IThing
                <MudButton>class Fake {}</MudButton>
                @code {
                    public string Title { get; set; } = "";
                }
                """));
        var symbols = Build(repo).Find(repo)!.Symbols;
        var widget = Assert.Single(symbols, s => s.Kind == "class" && s.Name == "Widget");
        Assert.EndsWith("|Base|0", widget.Parent);
        Assert.Contains(widget.Interfaces, i => i.EndsWith("|IThing|0"));
        Assert.Contains(symbols, s => s.Kind == "property" && s.Name == "Title");
        Assert.DoesNotContain(symbols, s => s.Name == "Fake");
    }

    /// <summary>@implements must not change what the component tables already report.</summary>
    [Fact]
    public void Implements_does_not_change_the_component_table()
    {
        var dir = TestRepo.Create(
            ("src/Lib/Lib.csproj", TestRepo.Csproj()),
            ("src/Lib/Base.cs", """
                namespace Lib;
                public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { }
                public interface ILookupDoorLock { }
                """),
            ("src/Lib/Widget.razor", """
                @namespace Lib
                @inherits Base
                @implements ILookupDoorLock
                <MudButton>class Fake {}</MudButton>
                @code {
                    [Parameter] public string? Title { get; set; }
                }
                """));
        var table = TestRepo.Build(dir, ["src/Lib"]);
        var widget = table.Components["Widget"];
        Assert.Contains(widget.Chain, l => l.Display == "Base");
        Assert.DoesNotContain(widget.Chain, l => l.Display.Contains("ILookupDoorLock", StringComparison.Ordinal));
        Assert.DoesNotContain(table.Components.Keys, k => k == "Fake");
        Assert.Contains(widget.Parameters, p => p.Property.Name == "Title");
    }

    /// <summary>A tracked file under a directory named in .gitignore stays in the usage shard.</summary>
    [Fact]
    public void A_tracked_file_under_an_ignored_directory_name_is_in_the_usage_shard()
    {
        var repo = "one/Lib";
        var dir = Path.Combine(_root, "one", "Lib");
        Directory.CreateDirectory(Path.Combine(dir, "Icon"));
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "Icon\n");
        File.WriteAllText(Path.Combine(dir, "Host.cs"), "namespace One;\npublic class Host { public void FormatTooltip() {} }\n");
        File.WriteAllText(Path.Combine(dir, "Icon", "Use.cs"), "namespace One;\npublic class Use { void M() { FormatTooltip(); } }\n");
        Git(dir, "init");
        Git(dir, "config", "user.email", "t@example.com");
        Git(dir, "config", "user.name", "t");
        Git(dir, "add", "-A");
        Git(dir, "add", "-f", "Icon/Use.cs");
        Git(dir, "commit", "-m", "t");
        var index = Build(repo);
        var posting = index.Find(repo)!.Postings["FormatTooltip"];
        Assert.Contains(posting.Hits, h => h.File.Contains("Icon/Use.cs", StringComparison.Ordinal));
    }

    /// <summary>A syntax error drops that file's declarations, keeps its usages, and keeps the repository.</summary>
    [Fact]
    public void A_syntax_error_drops_declarations_and_keeps_usages()
    {
        var repo = "one/Lib";
        Commit(repo,
            ("Good.cs", "namespace One;\npublic class Keeper { }\n"),
            ("Broken.cs", "public class Dropped { {{{ \nKeeper\n"));
        var slice = Build(repo).Find(repo)!;
        Assert.True(slice.Available);
        Assert.Contains(slice.Symbols, s => s.Name == "Keeper");
        Assert.DoesNotContain(slice.Symbols, s => s.Name == "Dropped");
        Assert.Contains(slice.Unread, u => u.EndsWith("Broken.cs", StringComparison.Ordinal));
        Assert.Contains(slice.Postings["Keeper"].Hits, h => h.File.EndsWith("Broken.cs", StringComparison.Ordinal));
    }

    private LookupShard.LookupIndex Build(params string[] repos)
    {
        var code = LookupBuilder.Build(new LookupBuilder.Request(_out, _root, repos, TimeSpan.FromSeconds(30)), TextWriter.Null, CancellationToken.None);
        Assert.Equal(0, code);
        return LookupShard.LookupIndex.Load(_out);
    }

    private void Commit(string repo, params (string Path, string Text)[] files)
    {
        var slash = repo.IndexOf('/');
        var dir = Path.Combine(_root, repo[..slash], repo[(slash + 1)..]);
        Directory.CreateDirectory(dir);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        Git(dir, "init");
        Git(dir, "config", "user.email", "t@example.com");
        Git(dir, "config", "user.name", "t");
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

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, true); } catch (IOException) { }
    }
}

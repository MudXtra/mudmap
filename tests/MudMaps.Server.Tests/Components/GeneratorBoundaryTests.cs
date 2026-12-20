using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// What separates the generator from the server: the server carries no Roslyn and no parser (security review
/// T5, T6), the generator carries no MSBuild or NuGet assembly and loads nothing from a repository (02398 A2), and the
/// generator holds no credential (02395 G4).
/// </summary>
public sealed class GeneratorBoundaryTests
{
    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "MudMaps.slnx"))) return d.FullName;
        }
        throw new InvalidOperationException("repository root not found");
    }

    /// <summary>The libraries a project's build output depends on, from its deps.json (what its publish output carries).</summary>
    private static List<string> Libraries(string project, string assembly)
    {
        var deps = Path.Combine(RepoRoot(), "src", project, "bin", "Release", "net10.0", assembly + ".deps.json");
        Assert.True(File.Exists(deps), $"build {project} in Release first: {deps}");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(deps));
        return doc.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name).ToList();
    }

    [Fact]
    public void The_server_has_no_roslyn_and_no_generator_in_its_dependencies()
    {
        var libs = Libraries("MudMaps.Server", "MudMaps.Server");
        Assert.DoesNotContain(libs, l => l.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(libs, l => l.StartsWith("MudMaps.TableGen", StringComparison.OrdinalIgnoreCase));
        foreach (var a in new[] { typeof(Program).Assembly, typeof(TableFile).Assembly })
        {
            Assert.DoesNotContain(a.GetReferencedAssemblies(), n => n.Name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) || n.Name == "MudMaps.TableGen");
        }
    }

    /// <summary>
    /// The generator's whole dependency set, by name (security review M6, A1, A2): a parse-only binary. A new library, a
    /// transitive one included, fails here and is reviewed before it ships. MudMaps.Shared (a Razor library with MudBlazor
    /// and SignalR) is not among them.
    /// </summary>
    [Fact]
    public void The_generator_depends_on_the_allowed_libraries_only()
    {
        string[] allowed =
        [
            "Microsoft.CodeAnalysis.CSharp", "Microsoft.CodeAnalysis.Common", "Microsoft.Extensions.DependencyInjection.Abstractions",
            "Microsoft.Extensions.Logging.Abstractions", "Microsoft.Extensions.Options", "Microsoft.Extensions.Primitives",
            "MudMaps.TableGen", "MudMaps.Tables",
        ];
        Assert.Equal(allowed.Order(StringComparer.Ordinal), Libraries("MudMaps.TableGen", "MudMaps.TableGen").Select(l => l[..l.IndexOf('/')]).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(typeof(TableFile).Assembly.GetReferencedAssemblies(), n => n.Name == "MudMaps.Shared");
        Assert.DoesNotContain(typeof(MudMaps.Shared.McpFacts).Assembly.GetReferencedAssemblies(), n => n.Name == "MudMaps.Tables");
    }

    [Fact]
    public void The_generator_has_no_msbuild_or_nuget_assembly()
    {
        var libs = Libraries("MudMaps.TableGen", "MudMaps.TableGen");
        Assert.Contains(libs, l => l.StartsWith("Microsoft.CodeAnalysis.CSharp/", StringComparison.Ordinal));
        Assert.DoesNotContain(libs, l => l.StartsWith("Microsoft.Build", StringComparison.OrdinalIgnoreCase) || l.StartsWith("NuGet.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(TableGenCommand).Assembly.GetReferencedAssemblies(),
            n => n.Name!.StartsWith("Microsoft.Build", StringComparison.Ordinal) || n.Name.StartsWith("NuGet.", StringComparison.Ordinal));
    }

    [Fact]
    public void The_generator_never_compiles_nor_loads_an_analyzer_generator_or_assembly()
    {
        // Every type and member the generator's code references, from its metadata: syntax trees only, no compilation, no
        // analyzer or generator driver, no assembly loading.
        using var pe = new PEReader(File.OpenRead(typeof(TableGenCommand).Assembly.Location));
        var md = pe.GetMetadataReader();
        var types = md.TypeReferences.Select(h => md.GetTypeReference(h)).Select(t => $"{md.GetString(t.Namespace)}.{md.GetString(t.Name)}").ToHashSet();
        string[] forbidden =
        [
            "Microsoft.CodeAnalysis.CSharp.CSharpCompilation", "Microsoft.CodeAnalysis.Compilation", "Microsoft.CodeAnalysis.Diagnostics.AnalyzerFileReference",
            "Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver", "Microsoft.CodeAnalysis.GeneratorDriver", "Microsoft.CodeAnalysis.MetadataReference",
            "System.Runtime.Loader.AssemblyLoadContext", "System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo",
        ];
        Assert.DoesNotContain(forbidden, types.Contains);
        var members = md.MemberReferences.Select(h => md.GetMemberReference(h))
            .Where(m => m.Parent.Kind == HandleKind.TypeReference)
            .Select(m => $"{md.GetString(md.GetTypeReference((TypeReferenceHandle)m.Parent).Name)}.{md.GetString(m.Name)}").ToHashSet();
        Assert.DoesNotContain(new[] { "Assembly.Load", "Assembly.LoadFrom", "Assembly.LoadFile", "Assembly.UnsafeLoadFrom" }, members.Contains);
        Assert.Contains("CSharpSyntaxTree", types.Select(t => t[(t.LastIndexOf('.') + 1)..]));
    }

    [Fact]
    public void The_generator_options_have_no_credential_field()
    {
        var names = typeof(TableGenOptions).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Select(p => p.Name).Concat(typeof(TableGenOptions).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Select(f => f.Name)).ToList();
        Assert.NotEmpty(names);
        Assert.DoesNotContain(names, n => new[] { "token", "secret", "password", "credential", "auth", "key" }.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void The_generator_http_clients_have_no_auth_handler_and_no_default_credentials()
    {
        var field = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var (client, host) in new[] { (TableGenCommand.NuGetClient(), "api.nuget.org"), (TableGenCommand.CodeloadClient(), "codeload.github.com") })
        {
            using (client)
            {
                Assert.Equal(host, client.BaseAddress!.Host);
                Assert.Null(client.DefaultRequestHeaders.Authorization);
                Assert.DoesNotContain(client.DefaultRequestHeaders, h => h.Key.Contains("Auth", StringComparison.OrdinalIgnoreCase) || h.Key.Contains("Token", StringComparison.OrdinalIgnoreCase));
                // The primary handler directly: no DelegatingHandler in between that could add a header.
                var handler = Assert.IsType<SocketsHttpHandler>(field.GetValue(client));
                Assert.False(handler.AllowAutoRedirect);
                Assert.Null(handler.Credentials);
                Assert.False(handler.PreAuthenticate);
                Assert.False(handler.UseCookies);
                Assert.Equal(System.Net.DecompressionMethods.None, handler.AutomaticDecompression);
            }
        }
    }

    /// <summary>
    /// security review N-9: the generator holds no api.github.com client and no handler other than codeload's and NuGet's.
    /// Its only HttpClient factories are those two, no source under the generator or the tables library names api.github.com
    /// or another host, and every <c>new HttpClient(</c> there is one of the two factories.
    /// </summary>
    [Fact]
    public void The_generator_holds_no_github_api_client_and_no_handler_but_codeload_and_nuget()
    {
        var factories = typeof(TableGenCommand).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.ReturnType == typeof(HttpClient)).Select(m => m.Name).Order(StringComparer.Ordinal);
        Assert.Equal(["CodeloadClient", "NuGetClient"], factories);
        Assert.Equal(new Uri("https://api.nuget.org/"), NuGetReader.NuGetBase);
        Assert.Equal("codeload.github.com", ArchiveFetcher.CodeloadBase.Host);
        var sources = new[] { "MudMaps.TableGen", "MudMaps.Tables" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(sources);
        var newClients = new List<string>();
        foreach (var f in sources)
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain("api.github.com", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("GitHubHttp", text, StringComparison.Ordinal);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"https?://[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+"))
                Assert.Contains(m.Value, new[] { "https://api.nuget.org", "https://codeload.github.com", "https://github.com" });
            newClients.AddRange(text.Split('\n').Where(l => l.Contains("new HttpClient(", StringComparison.Ordinal) && !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Select(l => l.Trim()));
        }
        Assert.Equal(["var c = new HttpClient(ArchiveFetcher.CreateHandler());", "var c = new HttpClient(NuGetReader.CreateHandler());"], newClients.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// security review N-9: the frozen NuGet map (and the fake codeload) are selectable by tests only. In every source file under
    /// src each hook is only declared or read with <c>.Value ??</c>; no source outside the tests assigns one, and no option,
    /// argument or file names a map.
    /// </summary>
    [Fact]
    public void The_nuget_map_and_the_fake_codeload_are_selectable_by_tests_only()
    {
        var hooks = new[] { "NuGetSourceForTests", "CodeloadForTests" };
        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;
            foreach (var line in File.ReadLines(file))
            {
                foreach (var h in hooks)
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(line, $@"\b{h}\b")) continue;
                    var declared = line.Contains("internal static readonly AsyncLocal<", StringComparison.Ordinal) && line.Contains($"> {h} = new();", StringComparison.Ordinal);
                    var read = line.Contains($"{h}.Value ??", StringComparison.Ordinal) && !System.Text.RegularExpressions.Regex.IsMatch(line, $@"{h}\s*\.\s*Value\s*(\?\?)?=(?!=)");
                    var comment = line.TrimStart().StartsWith("//", StringComparison.Ordinal);
                    Assert.True(declared || read || comment, $"{Path.GetFileName(file)}: {line.Trim()}");
                    uses[h] = uses.GetValueOrDefault(h) + 1;
                }
            }
        }
        Assert.All(hooks, h => Assert.True(uses.GetValueOrDefault(h) >= 2, $"{h} not found"));
        var names = typeof(TableGenOptions).GetProperties().Select(p => p.Name);
        Assert.DoesNotContain(names, n => n.Contains("Map", StringComparison.OrdinalIgnoreCase) || n.Contains("NuGetBase", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void No_server_source_holds_a_parse_path()
    {
        var server = Path.Combine(RepoRoot(), "src", "MudMaps.Server");
        var hits = Directory.EnumerateFiles(server, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), "CSharpSyntaxTree|ParseText|CSharpReader|RazorReader"))
            .ToList();
        Assert.Empty(hits);
    }
    /// <summary>
    /// The three test hooks (security review section 5, recommended): in every source file under src, each is only declared
    /// and invoked with <c>?.Invoke</c>; no source outside the tests assigns one.
    /// </summary>
    [Fact]
    public void No_source_outside_the_tests_assigns_a_test_hook()
    {
        var hooks = new[] { "DuringRead", "BeforeRead", "AfterWrite" };
        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;
            foreach (var line in File.ReadLines(file))
            {
                foreach (var h in hooks)
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(line, $@"\b{h}\b")) continue;
                    var declared = line.Contains($"internal static readonly AsyncLocal<", StringComparison.Ordinal) && line.Contains($"> {h} = new();", StringComparison.Ordinal);
                    var invoked = line.Contains($"{h}.Value?.Invoke(", StringComparison.Ordinal) && !System.Text.RegularExpressions.Regex.IsMatch(line, $@"{h}\s*\.\s*Value\s*(\?\?)?=(?!=)");
                    var comment = line.TrimStart().StartsWith("//", StringComparison.Ordinal);
                    Assert.True(declared || invoked || comment, $"{Path.GetFileName(file)}: {line.Trim()}");
                    uses[h] = uses.GetValueOrDefault(h) + 1;
                }
            }
        }
        Assert.All(hooks, h => Assert.True(uses.GetValueOrDefault(h) >= 2, $"{h} not found"));
    }
}

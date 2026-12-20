using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace MudMaps.Server.Components;

/// <summary>
/// Builds one repository's lookup shards from its clone. Syntax trees only, the same parse <see cref="CSharpReader"/>
/// uses: no compilation, no references, nothing executed. A file Roslyn rejects adds no declarations and is listed as
/// unread; its text still feeds the usage index.
/// </summary>
public static class LookupBuilder
{
    public sealed record Request(string OutDir, string Root, IReadOnlyList<string> Repos, TimeSpan Timeout);

    private static readonly HashSet<string> TypeKinds = new(StringComparer.Ordinal)
        { "class", "record", "record struct", "struct", "interface", "enum", "delegate" };

    public static int Command(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        _ = stdout;
        var repos = new List<string>();
        string? outDir = null;
        string? root = null;
        var timeout = TimeSpan.FromSeconds(60);
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--repo")
            {
                if (i + 1 >= args.Length) return Fail(stderr, "usage: lookup --out DIR --root DIR --repo owner/name");
                repos.Add(args[++i]);
                continue;
            }
            if (a is not ("--out" or "--root" or "--timeout-seconds") || i + 1 >= args.Length)
                return Fail(stderr, "usage: lookup --out DIR --root DIR --repo owner/name");
            var value = args[++i];
            if (a == "--out") outDir = value;
            else if (a == "--root") root = value;
            else
            {
                if (!int.TryParse(value, out var seconds) || seconds is < 1 or > 600) return Fail(stderr, "usage: --timeout-seconds 1..600");
                timeout = TimeSpan.FromSeconds(seconds);
            }
        }
        if (outDir is null || root is null || repos.Count == 0 || !Directory.Exists(outDir) || !Directory.Exists(root))
            return Fail(stderr, "usage: lookup --out DIR --root DIR --repo owner/name");
        try
        {
            return Build(new Request(outDir, root, repos, timeout), stderr, ct);
        }
        catch (TableFileIo.RefusedException r)
        {
            return Fail(stderr, $"lookup not written: {r.Message}", 3);
        }
    }

    public static int Build(Request request, TextWriter stderr, CancellationToken ct)
    {
        foreach (var repo in request.Repos)
        {
            if (!LookupShard.RepoName(repo)) return Fail(stderr, "usage: --repo owner/name");
        }
        IDisposable? held;
        try
        {
            held = TableFileIo.TryLockNamed(request.OutDir, LookupShard.LockName);
        }
        catch (TableFileIo.RefusedException r)
        {
            return Fail(stderr, $"lookup directory not locked: {r.Message}", 3);
        }
        if (held is null) return Fail(stderr, "another run holds the lookup directory; nothing written", 3);
        using (held)
        {
            TableFileIo.DeleteLeftoverTemporaryFiles(request.OutDir);
            var previous = ReadPrevious(request.OutDir, stderr);
            var previousByRepo = previous?.Repos.ToDictionary(r => r.Repo, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
            var carriedSymbols = LoadCarried(request.OutDir, previous);
            var parsed = new List<ParsedRepo>();
            var entries = new List<LookupShard.IndexRepo>();
            var replaced = new List<string>();
            foreach (var repo in request.Repos)
            {
                ct.ThrowIfCancellationRequested();
                var clone = CloneOf(request.Root, repo);
                previousByRepo.TryGetValue(repo, out var prior);
                string? head = null;
                try
                {
                    if (!Directory.Exists(clone)) throw new InvalidOperationException("missing");
                    head = UsageScan.Head(clone);
                    if (prior is not null && prior.Commit == head && prior.Failure is null
                        && File.Exists(Path.Combine(request.OutDir, prior.Symbol)) && File.Exists(Path.Combine(request.OutDir, prior.Usage)))
                    {
                        entries.Add(prior);
                        continue;
                    }
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(request.Timeout);
                    parsed.Add(ParseRepo(repo, clone, head, limit.Token));
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    stderr.WriteLine($"lookup {repo} not rebuilt: {(e is OperationCanceledException ? "timed out" : "failed")}");
                    if (prior is not null) entries.Add(prior with { Failure = e is OperationCanceledException ? "timed out" : "failed" });
                }
            }
            var external = ExternalNames();
            var pool = carriedSymbols.Concat(parsed.SelectMany(p => p.Types)).ToList();
            foreach (var type in parsed.SelectMany(p => p.Types)) Resolve(type, pool, external);
            var names = new HashSet<string>(pool.Select(s => s.Name).Concat(parsed.SelectMany(p => p.Members).Select(s => s.Name)), StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            foreach (var repo in parsed)
            {
                var symbols = repo.Types.Concat(repo.Members).Select(s => s.ToSymbol()).ToList();
                var postings = UsageScan.Postings(repo.Files.Select(f => (f.Path, f.Text)), names);
                var symbolBytes = LookupShard.WriteSymbols(repo.Repo, repo.Commit, repo.Unread, symbols);
                var usageBytes = LookupShard.WriteUsage(repo.Repo, repo.Commit, postings);
                var symbolName = LookupShard.WriteShard(request.OutDir, repo.Repo, "s", symbolBytes);
                var usageName = LookupShard.WriteShard(request.OutDir, repo.Repo, "u", usageBytes);
                if (previousByRepo.TryGetValue(repo.Repo, out var prior))
                {
                    if (prior.Symbol != symbolName) replaced.Add(prior.Symbol);
                    if (prior.Usage != usageName) replaced.Add(prior.Usage);
                }
                entries.Add(new LookupShard.IndexRepo(repo.Repo, repo.Commit, now, symbolName, TableFile.Sha256(symbolBytes), symbolBytes.LongLength,
                    usageName, TableFile.Sha256(usageBytes), usageBytes.LongLength, null));
            }
            // Carried repositories stay in their previous place so a later reader sees a stable order.
            var order = request.Repos.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i, StringComparer.Ordinal);
            entries.Sort((a, b) => order[a.Repo].CompareTo(order[b.Repo]));
            LookupShard.WriteIndexAtomic(request.OutDir, new LookupShard.Index(LookupShard.Schema, now, entries));
            foreach (var name in replaced.Distinct(StringComparer.Ordinal))
            {
                if (TableFileIo.PlainName(name)) TableFileIo.Delete(request.OutDir, name);
            }
            return 0;
        }
    }

    private static int Fail(TextWriter stderr, string message, int code = 1)
    {
        stderr.WriteLine(message);
        return code;
    }

    private static LookupShard.Index? ReadPrevious(string dir, TextWriter stderr)
    {
        try
        {
            return LookupShard.TryReadIndex(dir);
        }
        catch (TableFileIo.RefusedException r)
        {
            stderr.WriteLine($"previous lookup index not read: {r.Message}");
            return null;
        }
    }

    private static List<Sym> LoadCarried(string dir, LookupShard.Index? previous)
    {
        if (previous is null) return [];
        try
        {
            return LookupShard.LookupIndex.Load(dir).Repos.Where(r => r.Available).SelectMany(r => r.Symbols).Select(Sym.From).ToList();
        }
        catch (TableFileIo.RefusedException)
        {
            return [];
        }
    }

    private static string CloneOf(string root, string repo)
    {
        var slash = repo.IndexOf('/');
        var path = Path.GetFullPath(Path.Combine(root, repo[..slash], repo[(slash + 1)..]));
        var fullRoot = Path.GetFullPath(root);
        if (!path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("clone path");
        return path;
    }

    private static ParsedRepo ParseRepo(string repo, string clone, string commit, CancellationToken ct)
    {
        var files = new List<Source>();
        var unread = new List<string>();
        foreach (var rel in UsageScan.TrackedFiles(clone))
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(clone, rel);
            var info = new FileInfo(full);
            if (!info.Exists || info.LinkTarget is not null || info.Length > UsageScan.MaxFileBytes)
            {
                unread.Add(rel.Replace('\\', '/'));
                continue;
            }
            files.Add(new Source(rel.Replace('\\', '/'), File.ReadAllText(full)));
        }
        var facts = ProjectFacts.Read(files.Where(f => f.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.Path.EndsWith(".props", StringComparison.OrdinalIgnoreCase))
            .Select(f => new SourceFile(f.Path, f.Text)), [], new HashSet<string>(StringComparer.OrdinalIgnoreCase), null);
        var options = CSharpReader.Options(facts.Symbols());
        var imports = RazorImports(files);
        var types = new List<Sym>();
        var members = new List<Sym>();
        var globalUsings = new List<string>();
        var globalAliases = new List<string>();
        foreach (var file in files.Where(f => f.Path.EndsWith(".cs", StringComparison.Ordinal)))
        {
            ct.ThrowIfCancellationRequested();
            if (!ReadCSharp(repo, file, options, types, members, globalUsings, globalAliases, ct)) unread.Add(file.Path);
        }
        foreach (var file in files.Where(f => f.Path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) && !f.Path.EndsWith("_Imports.razor", StringComparison.OrdinalIgnoreCase)))
        {
            ct.ThrowIfCancellationRequested();
            if (!ReadRazor(repo, file, options, imports, types, members, ct)) unread.Add(file.Path);
        }
        foreach (var type in types)
        {
            type.Usings.AddRange(globalUsings.Where(u => !type.Usings.Contains(u)));
            type.Aliases.AddRange(globalAliases.Where(a => !type.Aliases.Contains(a)));
        }
        return new ParsedRepo(repo, commit, Merge(types), members, unread, files);
    }

    private static Dictionary<string, (string? Ns, List<string> Usings)> RazorImports(List<Source> files)
    {
        var map = new Dictionary<string, (string?, List<string>)>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => f.Path.EndsWith("_Imports.razor", StringComparison.OrdinalIgnoreCase)))
        {
            var d = RazorReader.Read(file.Text, 256);
            if (d is null) continue;
            var slash = file.Path.LastIndexOf('/');
            var dir = slash < 0 ? "" : file.Path[..slash];
            map[dir] = (d.Namespace, d.Usings.ToList());
        }
        return map;
    }

    private static bool ReadCSharp(string repo, Source file, CSharpParseOptions options, List<Sym> types, List<Sym> members,
        List<string> globalUsings, List<string> globalAliases, CancellationToken ct)
    {
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(file.Text), options, cancellationToken: ct);
        if (tree.GetDiagnostics(ct).Any(d => d.Severity == DiagnosticSeverity.Error)) return false;
        var root = (CompilationUnitSyntax)tree.GetRoot(ct);
        var text = tree.GetText(ct);
        foreach (var u in root.Usings)
        {
            if (!u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)) continue;
            if (u.Alias is { } alias) globalAliases.Add(alias.Name.Identifier.ValueText);
            else if (u.Name is not null) globalUsings.Add(u.Name.ToString());
        }
        var fileUsings = root.Usings.Where(u => !u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && u.Alias is null && u.Name is not null)
            .Select(u => u.Name!.ToString()).ToList();
        var fileAliases = root.Usings.Where(u => u.Alias is not null).Select(u => u.Alias!.Name.Identifier.ValueText).ToList();
        Walk(repo, file.Path, root.Members, "", fileUsings, fileAliases, text, types, members);
        return true;
    }

    private static void Walk(string repo, string file, SyntaxList<MemberDeclarationSyntax> members, string ns, List<string> usings,
        List<string> aliases, SourceText text, List<Sym> types, List<Sym> resultMembers)
    {
        var work = new Stack<(SyntaxList<MemberDeclarationSyntax> Members, string Ns, string Container, List<string> Usings, List<string> Aliases)>();
        work.Push((members, ns, "", usings, aliases));
        while (work.Count > 0)
        {
            var (list, curNs, container, curUsings, curAliases) = work.Pop();
            foreach (var m in list)
            {
                switch (m)
                {
                    case BaseNamespaceDeclarationSyntax n:
                    {
                        var full = CSharpReader.NamespaceName(n.Name, curNs);
                        if (full is null) return;
                        var more = n.Usings.Where(u => u.Alias is null && u.Name is not null).Select(u => u.Name!.ToString()).ToList();
                        var moreAlias = n.Usings.Where(u => u.Alias is not null).Select(u => u.Alias!.Name.Identifier.ValueText).ToList();
                        work.Push((n.Members, full, container, [.. curUsings, .. more], [.. curAliases, .. moreAlias]));
                        break;
                    }
                    case TypeDeclarationSyntax t:
                    {
                        var sym = TypeSym(repo, file, t, curNs, container, curUsings, curAliases, text);
                        if (sym is null) break;
                        types.Add(sym);
                        var segment = sym.Arity == 0 ? sym.Name : $"{sym.Name}`{sym.Arity}";
                        var next = container.Length == 0 ? segment : container + "." + segment;
                        work.Push((t.Members, curNs, next, curUsings, curAliases));
                        ReadMembers(repo, file, t, next, curNs, text, resultMembers);
                        break;
                    }
                    case EnumDeclarationSyntax e:
                    {
                        if (Ident(e.Identifier.ValueText) is not { } name) break;
                        var sym = New(repo, file, "enum", name, 0, container, curNs, Access(e.Modifiers), e, text, curUsings, curAliases, []);
                        types.Add(sym);
                        foreach (var em in e.Members)
                        {
                            if (Ident(em.Identifier.ValueText) is not { } id) continue;
                            resultMembers.Add(New(repo, file, "enum-member", id, 0, NameOf(container, name, 0), curNs, "none", em, text, [], [], []));
                        }
                        break;
                    }
                    case DelegateDeclarationSyntax d:
                    {
                        if (Ident(d.Identifier.ValueText) is not { } name) break;
                        types.Add(New(repo, file, "delegate", name, d.TypeParameterList?.Parameters.Count ?? 0, container, curNs, Access(d.Modifiers), d, text, curUsings, curAliases, []));
                        break;
                    }
                }
            }
        }
    }

    private static void ReadMembers(string repo, string file, TypeDeclarationSyntax t, string container, string ns, SourceText text, List<Sym> members)
    {
        foreach (var m in t.Members)
        {
            switch (m)
            {
                case MethodDeclarationSyntax method when Ident(method.Identifier.ValueText) is { } name:
                    members.Add(New(repo, file, "method", name, method.TypeParameterList?.Parameters.Count ?? 0, container, ns, Access(method.Modifiers), method, text, [], [], []));
                    break;
                case ConstructorDeclarationSyntax ctor:
                    members.Add(New(repo, file, "constructor", ctor.Identifier.ValueText, 0, container, ns, Access(ctor.Modifiers), ctor, text, [], [], []));
                    break;
                case PropertyDeclarationSyntax p when Ident(p.Identifier.ValueText) is { } name:
                    members.Add(New(repo, file, "property", name, 0, container, ns, Access(p.Modifiers), p, text, [], [], []));
                    break;
                case EventDeclarationSyntax ev when Ident(ev.Identifier.ValueText) is { } name:
                    members.Add(New(repo, file, "event", name, 0, container, ns, Access(ev.Modifiers), ev, text, [], [], []));
                    break;
                case FieldDeclarationSyntax f:
                    foreach (var v in f.Declaration.Variables)
                    {
                        if (Ident(v.Identifier.ValueText) is not { } name) continue;
                        var kind = f.Modifiers.Any(SyntaxKind.ConstKeyword) ? "constant" : "field";
                        members.Add(New(repo, file, kind, name, 0, container, ns, Access(f.Modifiers), v, text, [], [], []));
                    }
                    break;
                case EventFieldDeclarationSyntax ef:
                    foreach (var v in ef.Declaration.Variables)
                    {
                        if (Ident(v.Identifier.ValueText) is not { } name) continue;
                        members.Add(New(repo, file, "event", name, 0, container, ns, Access(ef.Modifiers), v, text, [], [], []));
                    }
                    break;
            }
        }
    }

    private static Sym? TypeSym(string repo, string file, TypeDeclarationSyntax t, string ns, string container, List<string> usings, List<string> aliases, SourceText text)
    {
        if (Ident(t.Identifier.ValueText) is not { } name) return null;
        var kind = t switch
        {
            InterfaceDeclarationSyntax => "interface",
            StructDeclarationSyntax => "struct",
            RecordDeclarationSyntax r when r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
            RecordDeclarationSyntax => "record",
            _ => "class",
        };
        var bases = t.BaseList?.Types.Select(b => UsageScan.Clip(b.Type.ToString())).Where(b => b.Length > 0).ToList() ?? [];
        return New(repo, file, kind, name, t.TypeParameterList?.Parameters.Count ?? 0, container, ns, Access(t.Modifiers), t, text, usings, aliases, bases);
    }

    private static bool ReadRazor(string repo, Source file, CSharpParseOptions options, Dictionary<string, (string? Ns, List<string> Usings)> imports,
        List<Sym> types, List<Sym> members, CancellationToken ct)
    {
        var directives = RazorReader.Read(file.Text, 256);
        if (directives is null) return false;
        var slash = file.Path.LastIndexOf('/');
        var dir = slash < 0 ? "" : file.Path[..slash];
        var fileName = Path.GetFileNameWithoutExtension(file.Path);
        if (Ident(fileName) is not { } name) return false;
        var ns = directives.Namespace ?? AncestorImport(dir, imports).Ns ?? "";
        var usings = directives.Usings.Concat(AncestorUsings(dir, imports)).Distinct(StringComparer.Ordinal).ToList();
        var bases = new List<string>();
        if (directives.Inherits is { } inherits) bases.Add(UsageScan.Clip(inherits));
        if (directives.CodeBlocks.Count > 0)
        {
            var body = string.Join("\n", directives.CodeBlocks);
            var wrapped = (ns.Length == 0 ? "" : "namespace " + ns + ";\n") + "partial class " + name + " {\n" + body + "\n}";
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(wrapped), options, cancellationToken: ct);
            // A code block Roslyn rejects drops the whole file's declarations. The caller still scans the file's text for usages.
            if (tree.GetDiagnostics(ct).Any(d => d.Severity == DiagnosticSeverity.Error)) return false;
            var root = (CompilationUnitSyntax)tree.GetRoot(ct);
            var text = tree.GetText(ct);
            var cls = root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
            if (cls is null) return false;
            var before = members.Count;
            ReadMembers(repo, file.Path, cls, name, ns, text, members);
            // The wrapper's line numbers are not the razor file's. Point each member at the razor line that declares it.
            for (var i = before; i < members.Count; i++)
            {
                var member = members[i];
                var line = LineOf(file.Text, member.Name);
                member.Sites[0] = new LookupShard.Site(file.Path, line, UsageScan.Clip(LineText(file.Text, line)));
            }
        }
        var sym = New(repo, file.Path, "class", name, directives.TypeParams.Count, "", ns, "public", null, null, usings, [], bases);
        sym.Sites[0] = sym.Sites[0] with { Line = LineOf(file.Text, directives.Inherits ?? name), Declaration = UsageScan.Clip(directives.Inherits is null ? name : "@inherits " + directives.Inherits) };
        foreach (var implemented in directives.Implements) sym.Bases.Add(UsageScan.Clip(implemented));
        types.Add(sym);
        return true;
    }

    private static (string? Ns, List<string> Usings) AncestorImport(string dir, Dictionary<string, (string? Ns, List<string> Usings)> imports)
    {
        var cur = dir;
        while (true)
        {
            if (imports.TryGetValue(cur, out var hit) && hit.Ns is not null) return hit;
            if (cur.Length == 0) break;
            var slash = cur.LastIndexOf('/');
            cur = slash < 0 ? "" : cur[..slash];
        }
        return (null, []);
    }

    private static IEnumerable<string> AncestorUsings(string dir, Dictionary<string, (string? Ns, List<string> Usings)> imports)
    {
        var cur = dir;
        while (true)
        {
            if (imports.TryGetValue(cur, out var hit)) foreach (var u in hit.Usings) yield return u;
            if (cur.Length == 0) yield break;
            var slash = cur.LastIndexOf('/');
            cur = slash < 0 ? "" : cur[..slash];
        }
    }

    private static int LineOf(string text, string needle)
    {
        var at = text.IndexOf(needle, StringComparison.Ordinal);
        if (at < 0) return 1;
        return text[..at].Count(c => c == '\n') + 1;
    }

    private static string LineText(string text, int line)
    {
        var cur = 1;
        var start = 0;
        for (var i = 0; i < text.Length && cur < line; i++)
        {
            if (text[i] == '\n')
            {
                cur++;
                start = i + 1;
            }
        }
        var end = text.IndexOf('\n', start);
        return text[start..(end < 0 ? text.Length : end)];
    }

    private static List<Sym> Merge(List<Sym> types)
    {
        var map = new Dictionary<string, Sym>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            var key = type.Repo + "|" + type.Kind + "|" + type.Namespace + "|" + type.Containing + "|" + type.Name + "|" + type.Arity;
            if (!map.TryGetValue(key, out var have))
            {
                map[key] = type;
                continue;
            }
            have.Sites.AddRange(type.Sites);
            foreach (var b in type.Bases)
            {
                if (!have.Bases.Contains(b)) have.Bases.Add(b);
            }
            foreach (var u in type.Usings)
            {
                if (!have.Usings.Contains(u)) have.Usings.Add(u);
            }
        }
        return map.Values.ToList();
    }

    private static void Resolve(Sym type, List<Sym> pool, HashSet<string> external)
    {
        string? parent = null;
        string? parentWritten = null;
        var ifaces = new List<string>();
        foreach (var written in type.Bases)
        {
            var link = Bind(written, type, pool, external);
            var kind = link is null || link.StartsWith("external|", StringComparison.Ordinal) ? null : pool.FirstOrDefault(t => t.Id == link)?.Kind;
            if (kind is "class" or "record" or "record struct")
            {
                if (parent is null)
                {
                    parent = link;
                    parentWritten = written;
                }
                continue;
            }
            if (kind is not null)
            {
                ifaces.Add(link!);
                continue;
            }
            var simple = TableBuilder.ParseBase(written)?.Name ?? written;
            if (LooksLikeInterface(written)) ifaces.Add("unresolved|" + simple);
            else if (parent is null)
            {
                parent = "external|" + simple;
                parentWritten = written;
            }
            else ifaces.Add("unresolved|" + simple);
        }
        type.Parent = parent;
        type.ParentWritten = parentWritten;
        type.Interfaces = ifaces;
    }

    private static string? Bind(string written, Sym decl, List<Sym> pool, HashSet<string> external)
    {
        var parsed = TableBuilder.ParseBase(written);
        if (parsed is null) return null;
        if (parsed.Alias is not null && parsed.Alias != "global") return null;
        var simple = parsed.Name;
        var arity = parsed.Args.Count;
        if (parsed.Alias is null && parsed.Qualifier.Count == 0 && external.Contains(simple)) return "external|" + simple;
        var first = parsed.Qualifier.Count == 0 ? simple : parsed.Qualifier[0];
        if (decl.Aliases.Contains(first)) return null;
        bool Type(Sym s) => TypeKinds.Contains(s.Kind);
        List<Sym> Of(IEnumerable<Sym> source) => source.Where(s => Type(s) && s.Name == simple && (s.Arity == arity || arity == 0)).ToList();
        List<Sym> hits;
        if (parsed.Alias == "global")
        {
            var ns = string.Join('.', parsed.Qualifier);
            hits = Of(pool.Where(s => s.Namespace == ns && s.Containing.Length == 0));
        }
        else if (parsed.Qualifier.Count > 0)
        {
            var ns = decl.Namespace.Length == 0 ? string.Join('.', parsed.Qualifier) : decl.Namespace + "." + string.Join('.', parsed.Qualifier);
            hits = Of(pool.Where(s => s.Repo == decl.Repo && s.Namespace == ns && s.Containing.Length == 0));
            if (hits.Count == 0) hits = Of(pool.Where(s => s.Repo == decl.Repo && s.Namespace == string.Join('.', parsed.Qualifier) && s.Containing.Length == 0));
        }
        else
        {
            hits = Of(pool.Where(s => s.Repo == decl.Repo && s.Namespace == decl.Namespace && s.Containing.Length == 0));
            if (hits.Count == 0)
            {
                var imported = new List<Sym>();
                foreach (var u in decl.Usings) imported.AddRange(Of(pool.Where(s => s.Repo == decl.Repo && s.Namespace == u && s.Containing.Length == 0)));
                hits = imported;
            }
        }
        var distinct = hits.GroupBy(s => s.Id).Select(g => g.First()).ToList();
        if (distinct.Count == 1) return distinct[0].Id;
        if (distinct.Count > 1) return null;
        var elsewhere = Of(pool.Where(s => s.Containing.Length == 0)).GroupBy(s => s.Id).Select(g => g.First()).ToList();
        return elsewhere.Count == 1 ? elsewhere[0].Id : null;
    }

    private static bool LooksLikeInterface(string written)
    {
        var name = TableBuilder.ParseBase(written)?.Name ?? "";
        return name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]);
    }

    private static HashSet<string> ExternalNames()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var stream = typeof(TableFile).Assembly.GetManifestResourceStream("MudMaps.Server.Components.external-bases.json");
        if (stream is null) return set;
        using var doc = JsonDocument.Parse(stream);
        foreach (var pkg in doc.RootElement.GetProperty("packages").EnumerateArray())
        {
            foreach (var type in pkg.GetProperty("types").EnumerateArray()) set.Add(type.GetProperty("name").GetString() ?? "");
        }
        set.Remove("");
        return set;
    }

    private static string? Ident(string value) => UpstreamText.Identifier(value);

    private static string Access(SyntaxTokenList modifiers)
    {
        if (modifiers.Any(SyntaxKind.PublicKeyword)) return "public";
        if (modifiers.Any(SyntaxKind.FileKeyword)) return "file";
        if (modifiers.Any(SyntaxKind.PrivateKeyword) && modifiers.Any(SyntaxKind.ProtectedKeyword)) return "private protected";
        if (modifiers.Any(SyntaxKind.ProtectedKeyword) && modifiers.Any(SyntaxKind.InternalKeyword)) return "protected internal";
        if (modifiers.Any(SyntaxKind.ProtectedKeyword)) return "protected";
        if (modifiers.Any(SyntaxKind.InternalKeyword)) return "internal";
        if (modifiers.Any(SyntaxKind.PrivateKeyword)) return "private";
        return "none";
    }

    private static string NameOf(string container, string name, int arity) =>
        (container.Length == 0 ? "" : container + ".") + (arity == 0 ? name : $"{name}`{arity}");

    private static Sym New(string repo, string file, string kind, string name, int arity, string containing, string ns, string access,
        SyntaxNode? node, SourceText? text, List<string> usings, List<string> aliases, List<string> bases)
    {
        var line = 1;
        var declaration = name;
        if (node is not null && text is not null)
        {
            line = text.Lines.GetLineFromPosition(node.SpanStart).LineNumber + 1;
            declaration = UsageScan.Clip(text.Lines[line - 1].ToString());
        }
        return new Sym
        {
            Repo = repo,
            Kind = kind,
            Name = name,
            Arity = arity,
            Containing = containing,
            Namespace = ns,
            Accessibility = access,
            Usings = [.. usings],
            Aliases = [.. aliases],
            Bases = [.. bases],
            Sites = [new LookupShard.Site(file, line, declaration)],
        };
    }

    private sealed class Source(string path, string text)
    {
        public string Path { get; } = path;
        public string Text { get; } = text;
    }

    private sealed record ParsedRepo(string Repo, string Commit, List<Sym> Types, List<Sym> Members, List<string> Unread, List<Source> Files);

    private sealed class Sym
    {
        public required string Repo { get; init; }
        public required string Kind { get; init; }
        public required string Name { get; init; }
        public int Arity { get; init; }
        public required string Containing { get; init; }
        public required string Namespace { get; init; }
        public required string Accessibility { get; init; }
        public List<string> Usings { get; init; } = [];
        public List<string> Aliases { get; init; } = [];
        public List<string> Bases { get; init; } = [];
        public List<LookupShard.Site> Sites { get; init; } = [];
        public string? Parent { get; set; }
        public string? ParentWritten { get; set; }
        public List<string> Interfaces { get; set; } = [];
        public string Id => LookupShard.Id(Repo, Namespace, Containing, Name, Arity);

        public LookupShard.Symbol ToSymbol() => new(Kind, Name, Arity, Containing, Namespace, Accessibility,
            Sites.Take(LookupShard.MaxSitesStored).ToList(), Bases, Parent, ParentWritten, Interfaces)
        { Repo = Repo };

        public static Sym From(LookupShard.Symbol s) => new()
        {
            Repo = s.Repo,
            Kind = s.Kind,
            Name = s.Name,
            Arity = s.Arity,
            Containing = s.ContainingType,
            Namespace = s.Namespace,
            Accessibility = s.Accessibility,
            Bases = s.Bases.ToList(),
            Sites = s.Sites.ToList(),
            Parent = s.Parent,
            ParentWritten = s.ParentWritten,
            Interfaces = s.Interfaces.ToList(),
        };
    }
}

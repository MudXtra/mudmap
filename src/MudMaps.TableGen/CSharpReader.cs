using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace MudMaps.Server.Components;

/// <summary>One declaration of a type as one file states it; partial declarations are merged by <see cref="TableBuilder"/>.</summary>
public sealed class PartialType
{
    public required string Name { get; init; }
    public required string Namespace { get; set; }
    public List<TypeParam> TypeParams { get; } = [];
    public string? BaseType { get; set; }
    public required string Kind { get; init; }
    /// <summary>"public", "internal" or another accessibility when the declaration states one; null when it does not.</summary>
    public string? Access { get; set; }
    public bool ContainersPublic { get; init; } = true;
    public bool IsNested { get; init; }
    /// <summary>
    /// The containing types of a nested type, outermost first and dot-separated, each with its arity when generic
    /// (<c>Outer`1.Mid</c>), so a type nested in <c>Outer</c> and one nested in <c>Outer&lt;T&gt;</c> stay apart; empty when not nested.
    /// </summary>
    public string Container { get; init; } = "";

    /// <summary>
    /// The using directives in force where this declaration is written, innermost level first: those of each enclosing
    /// namespace declaration, then the file's. The project's global usings are added when the table is built.
    /// </summary>
    public List<UsingScope> Scopes { get; set; } = [];
    public bool IsAbstract { get; set; }
    public bool IsStatic { get; set; }
    public bool FromRazor { get; init; }
    /// <summary>Razor only: the base came from an @inherits directive rather than the implicit ComponentBase.</summary>
    public bool ExplicitBase { get; set; }
    public ObsoleteInfo? Obsolete { get; set; }
    public string? Doc { get; set; }
    public List<PropertyRecord> Properties { get; } = [];
    public List<MethodRecord> Methods { get; } = [];
    public List<string> EnumMembers { get; } = [];
    public required string Project { get; init; }
    public required string File { get; init; }
}

/// <summary>What one C# file declares: its types, and the global usings it adds to its project.</summary>
public sealed record CSharpFile(List<PartialType> Types, List<string> GlobalImports, List<string> GlobalAliases);

/// <summary>Source that Roslyn could read only with errors: some declarations may be missing (codebringer:02354 F4).</summary>
public sealed class SourceParseException : Exception;

/// <summary>
/// Reads C# with Roslyn syntax trees only (design 1.4): no compilation, no references, nothing executed. Every
/// string taken from the tree is sanitized by <see cref="UpstreamText"/> as it is read, and every slice of source text
/// is bounded, so a 2 MiB initializer costs a 4 KiB copy.
/// </summary>
public static class CSharpReader
{
    // Internal widths: wider than the display caps so generic substitution has the whole text to work on.
    internal const int InternalTypeCap = TableLimits.InternalTypeCap;

    private static readonly HashSet<string> Lifecycle = new(StringComparer.Ordinal)
    {
        "OnInitialized", "OnInitializedAsync", "OnParametersSet", "OnParametersSetAsync", "OnAfterRender",
        "OnAfterRenderAsync", "SetParametersAsync", "BuildRenderTree", "ShouldRender", "StateHasChanged",
        "Dispose", "DisposeAsync", "DisposeAsyncCore", "ToString", "Equals", "GetHashCode", "Attach",
        "HandleEventAsync", "OnAfterRenderCoreAsync", "InvokeAsync",
    };

    public static CSharpParseOptions Options(IEnumerable<string> symbols) =>
        new(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, symbols);

    /// <summary>
    /// The types declared in a C# file, and the global usings it adds. Source with a syntax error is not partly read:
    /// it throws <see cref="SourceParseException"/>, and the file counts as not read (Certainty, inputs rule).
    /// </summary>
    public static CSharpFile ReadFile(string text, string file, string project, CSharpParseOptions options, CancellationToken ct)
    {
        var tree = Parse(text, options, ct);
        var root = (CompilationUnitSyntax)tree.GetRoot(ct);
        var source = tree.GetText(ct);
        var result = new List<PartialType>();
        var globalImports = new List<string>();
        var globalAliases = new List<string>();
        var fileScope = Scope("", root.Usings, root.Externs, globalImports, globalAliases);
        var regions = FrameworkCondition.Read(root);
        Walk(root.Members, "", containersPublic: true, source, file, project, result, [fileScope], regions, ct);
        return new CSharpFile(result, globalImports, globalAliases);
    }

    /// <summary>Parses, and refuses source with a syntax error.</summary>
    internal static SyntaxTree Parse(string text, CSharpParseOptions options, CancellationToken ct)
    {
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(text), options, path: "", cancellationToken: ct);
        if (tree.GetDiagnostics(ct).Any(d => d.Severity == DiagnosticSeverity.Error)) throw new SourceParseException();
        return tree;
    }

    /// <summary>
    /// A namespace declaration's full name: the enclosing namespace and the name's identifier tokens, each through
    /// UpstreamText.Identifier and the whole through UpstreamText.Namespace. Null when a part is refused or withheld,
    /// or the result is.
    /// </summary>
    internal static string? NamespaceName(NameSyntax name, string outer)
    {
        var parts = new List<string>();
        var cur = name;
        while (cur is QualifiedNameSyntax q)
        {
            parts.Add(q.Right.Identifier.Text);
            cur = q.Left;
        }
        if (cur is not IdentifierNameSyntax first) return null;
        parts.Add(first.Identifier.Text);
        parts.Reverse();
        var safe = new List<string>(parts.Count);
        foreach (var p in parts)
        {
            if (UpstreamText.Identifier(p) is not { } id || id == UpstreamText.Withheld) return null;
            safe.Add(id);
        }
        var joined = string.Join('.', safe);
        var full = outer.Length == 0 ? joined : outer + "." + joined;
        return UpstreamText.Namespace(full) is { } ns && ns != UpstreamText.Withheld ? ns : null;
    }

    /// <summary>The usings and extern aliases of one level; <c>global using</c> goes to the project's lists instead.</summary>
    private static UsingScope Scope(string level, SyntaxList<UsingDirectiveSyntax> usings, SyntaxList<ExternAliasDirectiveSyntax> externs,
        List<string>? globalImports, List<string>? globalAliases)
    {
        var imports = new List<string>();
        var aliases = new List<string>();
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var x in externs) aliases.Add(x.Identifier.ValueText);
        foreach (var u in usings)
        {
            var global = u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && globalImports is not null;
            if (u.Alias is { } a)
            {
                (global ? globalAliases! : aliases).Add(a.Name.Identifier.ValueText);
                if (!global && UpstreamText.Identifier(a.Name.Identifier.ValueText) is { } alias
                    && AliasTarget(u.NamespaceOrType.ToString()) is { } target)
                {
                    targets[alias] = target;
                }
                continue;
            }
            var name = u.NamespaceOrType.ToString().Replace(" ", "", StringComparison.Ordinal);
            if (name.Length > 1024) continue;
            (global ? globalImports! : imports).Add(name);
        }
        return new UsingScope(level, imports, aliases) { AliasTargets = targets };
    }

    /// <summary>
    /// The name shown for a using alias's target: its last identifier when the target is a plain dotted name
    /// (<c>global::</c> allowed), null otherwise (generic arguments, arrays, tuples, pointers, anything else).
    /// </summary>
    internal static string? AliasTarget(string written)
    {
        var t = written.Replace(" ", "", StringComparison.Ordinal).Trim();
        if (t.Length == 0 || t.Length > 1024) return null;
        if (t.StartsWith("global::", StringComparison.Ordinal)) t = t["global::".Length..];
        string? last = null;
        foreach (var part in t.Split('.'))
        {
            if (UpstreamText.Identifier(part) is not { } id || id != part) return null;
            last = id;
        }
        return last;
    }

    /// <summary>
    /// A type as written, with every identifier that names a using alias in force (innermost scope first) replaced by
    /// the alias target's name (<see cref="UsingScope.AliasTargets"/>). Only a whole name is replaced: one preceded by
    /// <c>.</c> or <c>::</c>, or followed by them, is a qualifier or a member and is left as written.
    /// </summary>
    internal static string ShowAliases(string type, IReadOnlyList<UsingScope> scopes)
    {
        if (scopes.All(s => s.AliasTargets.Count == 0)) return type;
        var sb = new StringBuilder(type.Length);
        var i = 0;
        while (i < type.Length)
        {
            var c = type[i];
            if (!(char.IsLetter(c) || c == '_' || c == '@'))
            {
                sb.Append(c);
                i++;
                continue;
            }
            var j = i + 1;
            while (j < type.Length && (char.IsLetterOrDigit(type[j]) || type[j] == '_')) j++;
            var word = type[i..j];
            var before = i > 0 ? type[i - 1] : ' ';
            var after = j < type.Length ? type[j] : ' ';
            string? shown = null;
            if (before is not ('.' or ':') && after is not ('.' or ':'))
            {
                var name = word.TrimStart('@');
                foreach (var s in scopes)
                {
                    if (s.AliasTargets.TryGetValue(name, out var target)) { shown = target; break; }
                    // An alias is found at the innermost level that defines the name; a non-type alias there hides outer ones.
                    if (s.Aliases.Contains(name, StringComparer.Ordinal)) break;
                }
            }
            sb.Append(shown ?? word);
            i = j;
        }
        return sb.ToString();
    }

    /// <summary>
    /// The members declared in a Razor <c>@code</c> block: the body is wrapped in a class and parsed as its members.
    /// </summary>
    public static PartialType ReadRazorBlocks(PartialType target, IEnumerable<string> blocks, CSharpParseOptions options, CancellationToken ct)
    {
        var failed = false;
        foreach (var body in blocks)
        {
            // Razor markup in the block is not C#: it is removed first. A block whose markup does not close, or whose C#
            // has a syntax error, is not read; the others are, and the caller is told (SourceParseException at the end).
            var code = RazorMarkup.Strip(body);
            SyntaxTree tree;
            try
            {
                tree = Parse("partial class __RazorCode__ {\n" + (code ?? throw new SourceParseException()) + "\n}", options, ct);
            }
            catch (SourceParseException)
            {
                failed = true;
                continue;
            }
            var root = (CompilationUnitSyntax)tree.GetRoot(ct);
            var source = tree.GetText(ct);
            if (root.Members.OfType<ClassDeclarationSyntax>().FirstOrDefault() is { } cls)
            {
                ReadMembers(cls, target, source, isInterface: false, FrameworkCondition.Read(root), ct);
            }
        }
        if (failed) throw new SourceParseException();
        return target;
    }

    /// <summary>The [Obsolete] marker among <c>@attribute</c> lines of a Razor file.</summary>
    public static ObsoleteInfo? ReadRazorAttributes(IEnumerable<string> attributeLines, CSharpParseOptions options, CancellationToken ct)
    {
        var text = new StringBuilder();
        foreach (var a in attributeLines) text.Append(a).Append('\n');
        text.Append("class __RazorAttributes__ {}");
        var tree = Parse(text.ToString(), options, ct);
        var root = (CompilationUnitSyntax)tree.GetRoot(ct);
        var source = tree.GetText(ct);
        return root.Members.OfType<ClassDeclarationSyntax>().FirstOrDefault() is { } cls ? Obsolete(cls.AttributeLists, source) : null;
    }

    private static void Walk(SyntaxList<MemberDeclarationSyntax> members, string ns, bool containersPublic, SourceText source,
        string file, string project, List<PartialType> result, List<UsingScope> fileScopes, FrameworkCondition.Regions regions,
        CancellationToken ct)
    {
        // Explicit work list: no recursion over the tree (sentinel:02314 F2). Container is the chain of enclosing types,
        // kept so a qualified base (Outer.Inner) can be checked against real containment (codebringer:02348 M3). Scopes
        // are the using directives in force, innermost first, for the binding rule (codebringer:02354 F2).
        var work = new Stack<(SyntaxList<MemberDeclarationSyntax> Members, string Ns, bool Public, string Container, List<UsingScope> Scopes)>();
        work.Push((members, ns, containersPublic, "", fileScopes));
        while (work.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (list, curNs, curPublic, curContainer, curScopes) = work.Pop();
            var curNested = curContainer.Length > 0;
            foreach (var m in list)
            {
                switch (m)
                {
                    case BaseNamespaceDeclarationSyntax n:
                    {
                        // Built from the name's identifier tokens, never a source slice: the span of a qualified name holds
                        // the trivia between its parts (sentinel:02365 N1). A part or a result that is not safe to show
                        // is not invented: the file is not read.
                        var full = NamespaceName(n.Name, curNs) ?? throw new SourceParseException();
                        var scopes = n.Usings.Count > 0 || n.Externs.Count > 0
                            ? [Scope(full, n.Usings, n.Externs, null, null), .. curScopes]
                            : curScopes;
                        work.Push((n.Members, full, curPublic, curContainer, scopes));
                        break;
                    }
                    case TypeDeclarationSyntax t:
                    {
                        var pt = ReadType(t, curNs, curPublic, curContainer, source, file, project, regions, ct);
                        if (pt is null) break;
                        pt.Scopes = curScopes;
                        result.Add(pt);
                        var segment = pt.TypeParams.Count == 0 ? pt.Name : $"{pt.Name}`{pt.TypeParams.Count}";
                        work.Push((t.Members, curNs, curPublic && pt.Access == "public", curContainer.Length == 0 ? segment : curContainer + "." + segment, curScopes));
                        break;
                    }
                    case EnumDeclarationSyntax e:
                    {
                        if (UpstreamText.Identifier(e.Identifier.ValueText) is not { } name) break;
                        var pt = new PartialType
                        {
                            Name = name,
                            Namespace = curNs,
                            Kind = "enum",
                            ContainersPublic = curPublic,
                            IsNested = curNested,
                            Container = curContainer,
                            Project = project,
                            File = file,
                            Scopes = curScopes,
                        };
                        pt.Access = Access(e.Modifiers);
                        pt.Obsolete = Obsolete(e.AttributeLists, source);
                        pt.Doc = Doc(e, source);
                        foreach (var em in e.Members)
                        {
                            if (UpstreamText.Identifier(em.Identifier.ValueText) is { } id) pt.EnumMembers.Add(id);
                        }
                        result.Add(pt);
                        break;
                    }
                }
            }
        }
    }

    private static PartialType? ReadType(TypeDeclarationSyntax t, string ns, bool containersPublic, string container, SourceText source,
        string file, string project, FrameworkCondition.Regions regions, CancellationToken ct)
    {
        if (UpstreamText.Identifier(t.Identifier.ValueText) is not { } name) return null;
        var kind = t switch
        {
            InterfaceDeclarationSyntax => "interface",
            StructDeclarationSyntax => "struct",
            RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "struct" : "record",
            _ => "class",
        };
        var pt = new PartialType
        {
            Name = name,
            Namespace = ns,
            Kind = kind,
            ContainersPublic = containersPublic,
            IsNested = container.Length > 0,
            Container = container,
            Project = project,
            File = file,
        };
        pt.Access = Access(t.Modifiers);
        pt.IsAbstract = t.Modifiers.Any(SyntaxKind.AbstractKeyword);
        pt.IsStatic = t.Modifiers.Any(SyntaxKind.StaticKeyword);
        if (t.TypeParameterList is { } tpl)
        {
            foreach (var p in tpl.Parameters)
            {
                var pname = UpstreamText.Identifier(p.Identifier.ValueText) ?? "T";
                var clause = t.ConstraintClauses.FirstOrDefault(c => c.Name.Identifier.ValueText == p.Identifier.ValueText);
                var constraint = clause is null ? null : UpstreamText.Clean(Slice(source, clause.Constraints.Span, 1024), UpstreamText.ConstraintCap);
                pt.TypeParams.Add(new TypeParam(pname, constraint));
            }
        }
        if (t.BaseList?.Types.FirstOrDefault() is { } first)
        {
            pt.BaseType = UpstreamText.Clean(Slice(source, first.Type.Span, 1024), InternalTypeCap);
        }
        pt.Obsolete = Obsolete(t.AttributeLists, source);
        pt.Doc = Doc(t, source);
        ReadMembers(t, pt, source, kind == "interface", regions, ct);
        return pt;
    }

    private static void ReadMembers(TypeDeclarationSyntax t, PartialType pt, SourceText source, bool isInterface,
        FrameworkCondition.Regions regions, CancellationToken ct)
    {
        foreach (var member in t.Members)
        {
            ct.ThrowIfCancellationRequested();
            switch (member)
            {
                case PropertyDeclarationSyntax p:
                {
                    if (UpstreamText.Identifier(p.Identifier.ValueText) is not { } pname) break;
                    var isParameter = false;
                    var cascading = false;
                    var capture = false;
                    var required = false;
                    foreach (var attr in p.AttributeLists.SelectMany(l => l.Attributes))
                    {
                        switch (AttributeName(attr))
                        {
                            case "Parameter":
                                isParameter = true;
                                capture |= attr.ArgumentList?.Arguments.Any(a =>
                                    a.NameEquals?.Name.Identifier.ValueText == "CaptureUnmatchedValues"
                                    && a.Expression.IsKind(SyntaxKind.TrueLiteralExpression)) == true;
                                break;
                            case "CascadingParameter":
                                cascading = true;
                                break;
                            case "EditorRequired":
                                required = true;
                                break;
                        }
                    }
                    var access = Access(p.Modifiers);
                    var isPublic = access == "public" || (isInterface && access is null);
                    // Only parameters and public properties are kept: nothing else can appear in an answer.
                    if (!isParameter && !cascading && !isPublic) break;
                    var type = UpstreamText.Clean(Slice(source, p.Type.Span, 1024), InternalTypeCap) ?? "?";
                    var def = p.Initializer is { } init ? UpstreamText.Clean(Slice(source, init.Value.Span, 4096), UpstreamText.DefaultCap) : null;
                    pt.Properties.Add(new PropertyRecord(pname, type, def, isParameter, cascading, capture, required, isPublic,
                        p.Modifiers.Any(SyntaxKind.StaticKeyword), Obsolete(p.AttributeLists, source), Doc(p, source))
                    {
                        Framework = regions.PhraseAt(p.SpanStart),
                    });
                    break;
                }
                case MethodDeclarationSyntax m:
                {
                    var access = Access(m.Modifiers);
                    if (!(access == "public" || (isInterface && access is null))) break;
                    if (UpstreamText.Identifier(m.Identifier.ValueText) is not { } mname) break;
                    if (Lifecycle.Contains(mname)) break;
                    var sigText = Slice(source, m.ReturnType.Span, 512) + " " + mname
                        + (m.TypeParameterList is { } mtp ? Slice(source, mtp.Span, 512) : "")
                        + Slice(source, m.ParameterList.Span, 2048);
                    var sig = UpstreamText.Clean(sigText, UpstreamText.SignatureCap) ?? mname;
                    pt.Methods.Add(new MethodRecord(mname, sig, m.Modifiers.Any(SyntaxKind.StaticKeyword), Obsolete(m.AttributeLists, source), Doc(m, source)));
                    break;
                }
            }
        }
    }

    /// <summary>The accessibility keywords a declaration states, or null when it states none.</summary>
    private static string? Access(SyntaxTokenList modifiers)
    {
        var pub = modifiers.Any(SyntaxKind.PublicKeyword);
        var intl = modifiers.Any(SyntaxKind.InternalKeyword);
        var prot = modifiers.Any(SyntaxKind.ProtectedKeyword);
        var priv = modifiers.Any(SyntaxKind.PrivateKeyword);
        var file = modifiers.Any(SyntaxKind.FileKeyword);
        if (pub) return "public";
        if (file) return "file";
        if (prot && intl) return "protected internal";
        if (prot && priv) return "private protected";
        if (prot) return "protected";
        if (intl) return "internal";
        if (priv) return "private";
        return null;
    }

    /// <summary>An attribute's simple name without the <c>Attribute</c> suffix.</summary>
    internal static string AttributeName(AttributeSyntax a)
    {
        var name = a.Name switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax aq => aq.Name.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => "",
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static ObsoleteInfo? Obsolete(SyntaxList<AttributeListSyntax> lists, SourceText source)
    {
        foreach (var attr in lists.SelectMany(l => l.Attributes))
        {
            if (AttributeName(attr) != "Obsolete") continue;
            var arg = attr.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals is null && a.NameColon is null);
            if (arg is null) return new ObsoleteInfo(null);
            var raw = arg.Expression is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression)
                ? Bounded(lit.Token.ValueText, 4096)
                : Slice(source, arg.Expression.Span, 4096);
            return new ObsoleteInfo(UpstreamText.Clean(raw, UpstreamText.ObsoleteCap));
        }
        return null;
    }

    private static string Bounded(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Source text of a span, at most <paramref name="max"/> characters.</summary>
    internal static string Slice(SourceText source, TextSpan span, int max) =>
        source.ToString(new TextSpan(span.Start, Math.Min(span.Length, max)));

    /// <summary>The first sentence of the node's <c>&lt;summary&gt;</c>, markup removed, sanitized and capped.</summary>
    private static string? Doc(SyntaxNode node, SourceText source)
    {
        var lines = new List<string>();
        foreach (var trivia in node.GetLeadingTrivia())
        {
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
            {
                var text = Slice(source, trivia.Span, 2048);
                if (text.StartsWith("///", StringComparison.Ordinal)) lines.Add(text[3..]);
                else lines.Clear();
            }
            if (lines.Count > 200) break;
        }
        if (lines.Count == 0) return null;
        return DocText.FirstSentence(string.Join(" ", lines));
    }
}

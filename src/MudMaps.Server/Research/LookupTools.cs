using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;

namespace MudMaps.Server.Research;

/// <summary>
/// The four lookup answers. They read the loaded shards and nothing else: no Roslyn, no graphify, no live search.
/// A missing shard says the repository is unavailable.
/// </summary>
public sealed class LookupTools(LookupSource source, IOptions<MapsOptions> maps)
{
    public const string SymbolTool = "find_symbol";
    public const string DerivedTool = "find_derived";
    public const string BasesTool = "find_bases";
    public const string UsagesTool = "find_usages";
    public const int MaxAnswerChars = 6_000;
    public const int MaxCandidateLines = 12;
    public const int MaxDerivedLines = 24;
    public const int MaxUsageLines = 20;
    public const int MaxUsageLinesPerRepo = 5;
    public const int MaxSites = 8;
    public const int MaxChain = 12;
    public const int MaxInterfaces = 8;

    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal)
        { SymbolTool, DerivedTool, BasesTool, UsagesTool };

    public ComponentAnswer Run(string tool, JsonObject args)
    {
        var text = Render(source.Current, tool, args, maps.Value.Repos.Select(r => r.FullName).ToArray());
        return new ComponentAnswer(text, text.Contains("unavailable", StringComparison.Ordinal) || text.StartsWith("unknown", StringComparison.Ordinal));
    }

    public static string Render(LookupShard.LookupIndex index, string tool, JsonObject args, IReadOnlyList<string> repoOrder)
    {
        var name = Str(args, "name");
        if (name is null) return Cap("name is required");
        var repo = Str(args, "repo");
        var all = args["all"] is JsonValue flag && flag.GetValueKind() == JsonValueKind.True;
        if (repo is not null && index.Find(repo) is not { Available: true }) return Cap($"{repo} is unavailable");
        var picked = Resolve(index, name, repo, repoOrder);
        if (picked.Unavailable is not null) return Cap(picked.Unavailable);
        // Postings are keyed by the bare name, so a member declared more than once has one usage answer: its
        // declarations, then the hits of that name. A candidate list here hid every call site (F2, FilterAsync).
        if (picked.Candidates is not null && tool == UsagesTool && !picked.Candidates.Any(IsType))
            return Cap(Usages(index, picked.Candidates, all, repoOrder));
        if (picked.Candidates is not null) return Cap(Header(picked.Candidates, index) + "\n" + Candidates(picked.Candidates, name));
        var symbol = picked.Symbol!;
        var slice = index.Find(symbol.Repo)!;
        var text = tool switch
        {
            SymbolTool => Header(slice) + "\n" + ShowSymbol(symbol),
            DerivedTool => symbol.Kind is "method" or "constructor" or "property" or "field" or "event" or "constant" or "enum-member"
                ? Header(slice) + "\n" + $"{symbol.Name} is a {symbol.Kind} of {Containing(symbol)}, not a type"
                : Derived(index, symbol, all, repoOrder),
            BasesTool => symbol.Kind is "method" or "constructor" or "property" or "field" or "event" or "constant" or "enum-member"
                ? Header(slice) + "\n" + $"{symbol.Name} is a {symbol.Kind} of {Containing(symbol)}, not a type"
                : Bases(index, symbol),
            UsagesTool => Usages(index, [symbol], all, repoOrder),
            _ => "unknown lookup tool",
        };
        return Cap(text);
    }

    private static string Cap(string text) => text.Length <= MaxAnswerChars ? text : text[..MaxAnswerChars];

    private static string Clip(string s)
    {
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= LookupShard.MaxLineChars ? clean : clean[..LookupShard.MaxLineChars];
    }

    private static string? Str(JsonObject args, string key) =>
        args[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private sealed record Pick(LookupShard.Symbol? Symbol, List<LookupShard.Symbol>? Candidates, string? Unavailable);

    private static Pick Resolve(LookupShard.LookupIndex index, string name, string? repo, IReadOnlyList<string> order)
    {
        var slices = index.Repos.Where(r => r.Available && (repo is null || r.Repo == repo)).ToList();
        if (repo is not null && slices.Count == 0) return new Pick(null, null, $"{repo} is unavailable");
        if (slices.Count == 0) return new Pick(null, null, "the source index is unavailable");
        var types = slices.SelectMany(r => r.Symbols).Where(s => IsType(s) && s.Name == name).ToList();
        var groups = types.GroupBy(s => s.Repo + "|" + s.Namespace + "|" + s.ContainingType + "|" + s.Name).Select(g => g.First()).ToList();
        if (groups.Count == 1) return new Pick(groups[0], null, null);
        if (groups.Count > 1) return new Pick(null, Order(groups, order), null);
        var members = slices.SelectMany(r => r.Symbols).Where(s => !IsType(s) && s.Name == name).ToList();
        var memberGroups = members.GroupBy(s => s.Repo + "|" + s.Namespace + "|" + s.ContainingType + "|" + s.Name + "|" + s.Kind).Select(g => g.First()).ToList();
        if (memberGroups.Count == 1) return new Pick(memberGroups[0], null, null);
        if (memberGroups.Count > 1) return new Pick(null, Order(memberGroups, order), null);
        return new Pick(null, null, repo is null ? $"{name} is not declared" : Header(slices[0]) + "\n" + $"{name} is not declared");
    }

    private static bool IsType(LookupShard.Symbol s) =>
        s.Kind is "class" or "record" or "record struct" or "struct" or "interface" or "enum" or "delegate";

    private static List<LookupShard.Symbol> Order(List<LookupShard.Symbol> symbols, IReadOnlyList<string> order)
    {
        var rank = order.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i, StringComparer.Ordinal);
        return symbols.OrderBy(s => rank.GetValueOrDefault(s.Repo, int.MaxValue)).ThenBy(s => s.Namespace, StringComparer.Ordinal).ThenBy(s => s.Sites[0].File, StringComparer.Ordinal).ToList();
    }

    private static string Header(LookupShard.RepoSlice slice) => $"{slice.Repo} @ {slice.Commit}";

    private static string Header(IReadOnlyList<LookupShard.Symbol> symbols, LookupShard.LookupIndex index)
    {
        var repos = symbols.Select(s => s.Repo).Distinct(StringComparer.Ordinal).ToList();
        if (repos.Count != 1) return "several repositories";
        return Header(index.Find(repos[0])!);
    }

    private static string Candidates(IReadOnlyList<LookupShard.Symbol> symbols, string name)
    {
        var shown = Math.Min(MaxCandidateLines, symbols.Count);
        var noun = symbols.Any(IsType) ? "types" : "members";
        var head = symbols.Count > MaxCandidateLines
            ? $"{symbols.Count} {noun} named {name}. Showing {shown} of {symbols.Count}."
            : $"{symbols.Count} {noun} named {name}.";
        var lines = symbols.Take(shown).Select(s => $"{s.Kind}  {s.Name}  {s.ContainingType}  {s.Sites[0].File}:{s.Sites[0].Line}");
        return head + "\n" + string.Join('\n', lines);
    }

    private static string ShowSymbol(LookupShard.Symbol s)
    {
        var b = new StringBuilder();
        b.Append(s.Kind).Append(' ').Append(s.Name);
        if (s.ContainingType.Length > 0) b.Append(" of ").Append(Containing(s));
        foreach (var site in s.Sites.Take(MaxSites))
        {
            b.Append('\n').Append(site.File).Append(':').Append(site.Line);
            b.Append('\n').Append(Clip(site.Declaration));
        }
        return b.ToString();
    }

    private static string Containing(LookupShard.Symbol s) =>
        s.ContainingType.Length == 0 ? s.Name : s.ContainingType.Split('.')[^1].Split('`')[0];

    private static string Derived(LookupShard.LookupIndex index, LookupShard.Symbol type, bool all, IReadOnlyList<string> order)
    {
        var id = LookupShard.Id(type.Repo, type.Namespace, type.ContainingType, type.Name, type.Arity);
        bool InScope(LookupShard.Symbol s) => all || s.Repo == type.Repo;
        var extends = index.Repos.SelectMany(r => r.Symbols).Where(s => InScope(s) && s.Parent == id).ToList();
        var implements = index.Repos.SelectMany(r => r.Symbols).Where(s => InScope(s) && s.Interfaces.Contains(id)).ToList();
        var b = new StringBuilder(Header(index.Find(type.Repo)!));
        var used = 0;
        var hidden = 0;
        void Group(string label, List<LookupShard.Symbol> rows)
        {
            b.Append('\n').Append(label);
            foreach (var repo in RepoSequence(rows, order))
            {
                var mine = rows.Where(s => s.Repo == repo).ToList();
                if (all) b.Append('\n').Append(repo).Append(' ').Append(mine.Count);
                foreach (var s in mine)
                {
                    if (used >= MaxDerivedLines)
                    {
                        hidden++;
                        continue;
                    }
                    var site = s.Sites[0];
                    b.Append('\n').Append(s.Name).Append("  ").Append(site.File).Append(':').Append(site.Line).Append("  ").Append(Clip(site.Declaration));
                    used++;
                }
            }
        }
        Group("extends", Order(extends, order));
        Group("implements", Order(implements, order));
        if (hidden > 0) b.Append('\n').Append(hidden).Append(" more");
        return b.ToString();
    }

    private static IEnumerable<string> RepoSequence(List<LookupShard.Symbol> rows, IReadOnlyList<string> order)
    {
        var have = rows.Select(s => s.Repo).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        foreach (var repo in order)
        {
            if (have.Remove(repo)) yield return repo;
        }
        foreach (var repo in have.Order(StringComparer.Ordinal)) yield return repo;
    }

    private static string Bases(LookupShard.LookupIndex index, LookupShard.Symbol type)
    {
        var b = new StringBuilder(Header(index.Find(type.Repo)!));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cur = type;
        for (var step = 0; step < MaxChain && cur is not null; step++)
        {
            var id = LookupShard.Id(cur.Repo, cur.Namespace, cur.ContainingType, cur.Name, cur.Arity);
            if (!seen.Add(id)) break;
            var site = cur.Sites[0];
            b.Append('\n').Append(site.File).Append(':').Append(site.Line).Append("  ").Append(Clip(site.Declaration));
            if (cur.Parent is null) break;
            if (cur.Parent.StartsWith("external|", StringComparison.Ordinal))
            {
                b.Append('\n').Append("external ").Append(cur.ParentWritten ?? cur.Parent["external|".Length..]);
                break;
            }
            var next = index.Repos.SelectMany(r => r.Symbols).FirstOrDefault(s => LookupShard.Id(s.Repo, s.Namespace, s.ContainingType, s.Name, s.Arity) == cur.Parent);
            if (next is null)
            {
                b.Append('\n').Append("external ").Append(cur.ParentWritten ?? cur.Parent);
                break;
            }
            cur = next;
        }
        // Interfaces written on the type itself, not walked. The class parent is not in this list.
        var names = type.Interfaces.Select(i => i.StartsWith("unresolved|", StringComparison.Ordinal)
                ? i["unresolved|".Length..]
                : i.StartsWith("external|", StringComparison.Ordinal)
                    ? i["external|".Length..]
                    : i.Split('|') is { Length: 5 } parts ? parts[3] : i.Split('|')[^1])
            .Where(n => n.Length > 0).Take(MaxInterfaces).ToList();
        if (names.Count > 0) b.Append('\n').Append("implements ").Append(string.Join(", ", names));
        return b.ToString();
    }

    /// <summary>
    /// The hits of one name. <paramref name="declared"/> is every declaration the name resolved to (one, or several
    /// members); they all share the posting, which is keyed by the bare name. Without <c>all</c> the declaring
    /// repositories are shown and the rest are counted in one closing line. Within a repository, call sites come before
    /// the declaration lines, so a capped answer is not filled with declarations.
    /// </summary>
    private static string Usages(LookupShard.LookupIndex index, IReadOnlyList<LookupShard.Symbol> declared, bool all, IReadOnlyList<string> order)
    {
        var name = declared[0].Name;
        var declaring = RepoSequence(declared.ToList(), order).ToList();
        var b = new StringBuilder(declaring.Count == 1 ? Header(index.Find(declaring[0])!) : "several repositories");
        var siteLines = 0;
        foreach (var s in declared)
        {
            foreach (var site in s.Sites)
            {
                if (siteLines++ >= MaxSites) break;
                b.Append('\n');
                if (declaring.Count > 1) b.Append(s.Repo).Append(' ');
                b.Append(site.File).Append(':').Append(site.Line).Append("  ").Append(Clip(site.Declaration));
            }
        }
        if (siteLines > MaxSites) b.Append('\n').Append(siteLines - MaxSites).Append(" more declarations");
        var repos = new List<string>(declaring);
        if (all)
        {
            foreach (var r in order) if (index.Find(r)?.Available == true && !repos.Contains(r)) repos.Add(r);
            foreach (var r in index.Repos.Where(r => r.Available && !repos.Contains(r.Repo)).Select(r => r.Repo)) repos.Add(r);
        }
        var linesLeft = MaxUsageLines;
        var perRepo = all || declaring.Count > 1 ? MaxUsageLinesPerRepo : MaxUsageLines;
        foreach (var repo in repos)
        {
            var posting = index.Find(repo)?.Postings.GetValueOrDefault(name);
            var count = posting?.Count ?? 0;
            if (count == 0 && !declaring.Contains(repo)) continue;
            b.Append('\n').Append(repo).Append(' ').Append(count);
            if (posting is null) continue;
            var own = declared.Where(s => s.Repo == repo).SelectMany(s => s.Sites).Select(x => (x.File, x.Line)).ToHashSet();
            var ranked = posting.Hits.Where(h => !own.Contains((h.File, h.Line))).Concat(posting.Hits.Where(h => own.Contains((h.File, h.Line))));
            foreach (var hit in ranked.Take(Math.Min(perRepo, linesLeft)))
            {
                b.Append('\n').Append(hit.File).Append(':').Append(hit.Line).Append("  ").Append(Clip(hit.Text));
                linesLeft--;
            }
        }
        if (!all)
        {
            var others = index.Repos.Where(r => r.Available && !declaring.Contains(r.Repo) && r.Postings.GetValueOrDefault(name)?.Count > 0).ToList();
            if (others.Count > 0)
            {
                var hits = others.Sum(r => (long)r.Postings[name].Count);
                b.Append('\n').Append(hits).Append(" more in ").Append(others.Count).Append(others.Count == 1 ? " other repository" : " other repositories").Append("; all=true shows them");
            }
        }
        return b.ToString();
    }
}

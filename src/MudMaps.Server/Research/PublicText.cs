using System.Text.RegularExpressions;

namespace MudMaps.Server.Research;

/// <summary>
/// The two rewrites the public profile applies to graphify's text, and nothing else. The pages' door never uses them.
/// <list type="bullet">
/// <item>An "Ambiguous" lookup where exactly one candidate has a source path and every other candidate is an empty
/// placeholder (its path line is just its id) is resolved to that one candidate.</item>
/// <item>Truncation advice that names a token budget over the public maximum is replaced, and the CLI hint is dropped.</item>
/// </list>
/// Parsing is exact: on any doubt the text is left as it is.
/// </summary>
public static partial class PublicText
{
    /// <summary>The largest token_budget the public schema accepts.</summary>
    public const int MaxTokenBudget = 8000;

    /// <summary>What a resolvable ambiguity came to.</summary>
    public sealed record Pick(string Label, string Id, string Path, int Placeholders);

    [GeneratedRegex(@"^Ambiguous: '(.{1,300})' matches (\d{1,4}) nodes in different files\.$")]
    private static partial Regex AmbiguousHeader();

    // graphify's node ids: lower-case words, digits and underscores, optionally behind a "Repo::" prefix in the merged graph.
    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,300}$")]
    private static partial Regex NodeId();

    /// <summary>The single real candidate of a placeholder-only ambiguity, or null when the text is anything else.</summary>
    public static Pick? ResolveAmbiguity(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length < 4) return null;
        var head = AmbiguousHeader().Match(lines[0]);
        if (!head.Success || !int.TryParse(head.Groups[2].Value, out var count)) return null;
        // header, two lines per candidate, then exactly one closing "Retry with ..." line
        if (lines.Length != 1 + 2 * count + 1 || !lines[^1].StartsWith("Retry with ", StringComparison.Ordinal)) return null;
        var real = new List<(string Path, string Id)>();
        var placeholders = 0;
        for (var i = 0; i < count; i++)
        {
            var pathLine = lines[1 + 2 * i];
            var idLine = lines[2 + 2 * i];
            if (!pathLine.StartsWith("  ", StringComparison.Ordinal) || pathLine.StartsWith("   ", StringComparison.Ordinal)) return null;
            if (!idLine.StartsWith("    id: ", StringComparison.Ordinal)) return null;
            var path = pathLine[2..];
            var id = idLine[8..];
            if (path.Length == 0 || id.Length == 0) return null;
            if (IsPlaceholder(path, id)) placeholders++;
            else real.Add((path, id));
        }
        if (real.Count != 1 || placeholders == 0) return null;
        var (p, chosen) = real[0];
        // The id goes back to graphify, so it must look like one of its ids, whatever the text said.
        if (!NodeId().IsMatch(chosen)) return null;
        return new Pick(head.Groups[1].Value, chosen, p, placeholders);
    }

    /// <summary>A node with no source file: graphify prints its bare id where the path would be.</summary>
    private static bool IsPlaceholder(string path, string id) =>
        !path.Contains('/') && (path == id || id.EndsWith("::" + path, StringComparison.Ordinal));

    /// <summary>The note put in front of a resolved answer.</summary>
    public static string ResolvedNote(Pick pick) =>
        $"Resolved {pick.Label} to {pick.Path} ({pick.Placeholders} empty placeholder{(pick.Placeholders == 1 ? "" : "s")} ignored).";

    [GeneratedRegex(@"([Rr])aise the token budget to (\d{1,9}) to get all (\d{1,9}) \((?:CLI: --budget \d{1,9}, MCP: )?token_budget=\d{1,9}\)")]
    private static partial Regex BudgetAdvice();

    [GeneratedRegex(@"CLI: --budget \d{1,9}, ")]
    private static partial Regex CliHint();

    /// <summary>The text with budget advice the public schema cannot follow replaced, and the CLI hint removed.</summary>
    public static string RewriteTruncation(string text)
    {
        var s = BudgetAdvice().Replace(text, m =>
        {
            var budget = long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var all = m.Groups[3].Value;
            if (budget > MaxTokenBudget)
                return $"token_budget is at most {MaxTokenBudget}, too few to get all {all}; narrow the question or set project_path";
            return $"{m.Groups[1].Value}aise the token budget to {budget} to get all {all} (token_budget={budget})";
        });
        return CliHint().Replace(s, "");
    }
}

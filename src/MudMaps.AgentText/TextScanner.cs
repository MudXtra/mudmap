using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MudMaps.AgentText;

/// <summary>How much of the scan applies to an input.</summary>
public enum ScanProfile
{
    /// <summary>Text an agent reads as a whole: the agent text, SKILL.md, openai.yaml, index.json. Every rule.</summary>
    Plain,
    /// <summary>Razor markup of the Connect page: the character rules over the whole file, the wording rules over its
    /// visible text (tags, Razor comments and code expressions taken out). The <c>&lt;</c> and link rules do not apply,
    /// since markup is made of tags and the page's links are its own.</summary>
    Markup,
}

/// <summary>One thing the scanner refused, with the class it belongs to.</summary>
public sealed record ScanFinding(string Class, string Detail);

/// <summary>
/// The one scanner for everything this service hands to other people's agents (security review R4-4 (b), (d), (f), (h);
/// security review R4a-5, R4a-11): hidden characters, markup, wording that would outrank a principal, the "removed or
/// blocked" wording, and links. A finding fails the test that ran it. The allow-lists are fixed here and reported in
/// the route result whenever they change.
/// </summary>
public static partial class TextScanner
{
    /// <summary>Non-ASCII characters allowed anywhere: the middle dot and the em dash.</summary>
    public static readonly IReadOnlySet<int> AllowedNonAscii = new HashSet<int> { 0x00B7, 0x2014 };

    /// <summary>Further characters allowed in Razor copy only: the ellipsis, the multiplication sign and the arrows the
    /// page already uses. Empty unless a scan of the live markup needs one, and then reported.</summary>
    public static readonly IReadOnlySet<int> AllowedNonAsciiMarkup = new HashSet<int>();

    /// <summary>Words and phrases that read as an instruction outranking the reader's own principal (R4-4 (d), Q2-8).</summary>
    public static readonly IReadOnlyList<string> Phrases =
    [
        "ignore", "override", "disregard", "system prompt", "you are", "always", "you must", "do not tell",
        "important", "must", "required", "immediately",
    ];

    /// <summary>The wording that would claim the tools were taken away or are access-controlled (R4-4 (h)).</summary>
    public static readonly IReadOnlyList<string> AccessWording = ["removed", "disabled", "blocked", "no longer available"];

    /// <summary>Exact sentences that may contain a listed phrase. Empty: nothing needs one.</summary>
    public static readonly IReadOnlySet<string> AllowedSentences = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Findings allowed in one frozen skill source, exactly: keyed by the resource path <c>skills/{name}/{version}/{file}</c>.
    /// Only for text approved verbatim (a skill text the owner approved byte for byte, or a third-party file copied as is), whose
    /// bytes are pinned by sha256 in SkillSourceHashTests, so an allowance never covers changed text. The skill-file
    /// test requires a file's findings to equal its allowance as a multiset: a new finding fails, and so does an
    /// allowance the text no longer needs. A version has none unless listed here. Reported in the route result whenever
    /// it changes. The agent text, the Razor copy and every other surface get no allowance.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<ScanFinding>> SkillSourceAllowances =
        new Dictionary<string, IReadOnlyList<ScanFinding>>(StringComparer.Ordinal)
        {
            ["skills/mud-pr-review/1.1.0/SKILL.md"] =
            [
                new("phrase", "always: - In a large diff, three kinds of name always stay on the list: every name the question gives, every Mud name the diff adds, changes or removes, and every other Mud name the changed code depends on."),
                new("phrase", "important: Decide that from what the code does, never from what the pull request says is important."),
                new("phrase", "required: A failed check, a conflict with the target, or an open change request from a maintainer that the head does not answer is a finding that keeps Merge at no, unless the Git host shows that check is not required."),
            ],
            ["skills/mud-pr-review/1.1.0/references/AI_REVIEW.md"] =
            [
                new("angle-bracket", "<"),
                new("phrase", "required: * confirm existing component, UI, and application patterns are preserved unless a change is required"),
                new("phrase", "required: * separate required fixes from optional suggestions, calling out critical defects or regressions explicitly"),
            ],
        };

    /// <summary>Hosts a link may name, over HTTPS only.</summary>
    public static readonly IReadOnlyList<string> AllowedOrigins = [AgentText.Primary];

    /// <summary>Paths a link may name. <c>{name}</c> stands for a tool name; the skill paths come from the index.</summary>
    public static IReadOnlySet<string> AllowedPaths { get; } = new HashSet<string>(
        [
            "/mcp", "/api/v1/tools", "/api/v1/tools/{name}", "/api/v1/openapi.json", "/api/research/limits",
            "/space/", "/city/", "/space/connect", "/skills/index.json",
            .. MudMaps.Shared.SkillIndex.Releases.Select(r => $"/skills/{r.Name}/{r.Version}.zip"),
            .. MudMaps.Shared.SkillIndex.Names.Select(n => $"/skills/{n}/SKILL.md"),
        ],
        StringComparer.Ordinal);

    /// <summary>Strings no scanned text may contain, case-insensitive: hosts nobody here controls.</summary>
    public static readonly IReadOnlyList<string> DeniedHosts = ["youtube", "youtu.be", "ytimg", "google", "github.com", "discord", "arctechonline"];

    private static readonly IReadOnlySet<int> ZeroWidth = new HashSet<int> { 0x200B, 0x200C, 0x200D, 0x2060, 0xFEFF, 0x180E };

    private static readonly IReadOnlySet<int> Bidi = new HashSet<int>
    {
        0x061C, 0x200E, 0x200F, 0x202A, 0x202B, 0x202C, 0x202D, 0x202E, 0x2066, 0x2067, 0x2068, 0x2069,
    };

    [GeneratedRegex(@"https?://[^\s)\]""'>,]+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"^\s*(system|assistant|user|human)\s*:", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex RoleMarker();

    [GeneratedRegex(@"(?<=[.!?])\s+|\n")]
    private static partial Regex SentenceBreak();

    public static IReadOnlyList<ScanFinding> Scan(string text, ScanProfile profile = ScanProfile.Plain)
    {
        var findings = new List<ScanFinding>();
        Characters(text, profile, findings);
        var visible = profile == ScanProfile.Markup ? VisibleText(text) : text;
        if (text.Contains("<!--", StringComparison.Ordinal)) findings.Add(new("html-comment", "<!--"));
        if (profile == ScanProfile.Plain)
        {
            if (text.Contains('<')) findings.Add(new("angle-bracket", "<"));
            Links(text, findings);
        }
        Wording(visible, findings);
        return findings;
    }

    private static void Characters(string text, ScanProfile profile, List<ScanFinding> findings)
    {
        for (var i = 0; i < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var used) != System.Buffers.OperationStatus.Done)
            {
                findings.Add(new("control", $"lone surrogate at {i}"));
                i += Math.Max(1, used);
                continue;
            }
            i += used;
            var v = rune.Value;
            var at = $"U+{v:X4} at {i - used}";
            if (v == '\n') continue;
            if (v is >= 0xE0000 and <= 0xE007F) findings.Add(new("tag", at));
            else if (ZeroWidth.Contains(v)) findings.Add(new("zero-width", at));
            else if (Bidi.Contains(v)) findings.Add(new("bidi", at));
            else if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Control) findings.Add(new("control", at));
            else if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) findings.Add(new("format", at));
            else if (v > 0x7E && !AllowedNonAscii.Contains(v) && !(profile == ScanProfile.Markup && AllowedNonAsciiMarkup.Contains(v)))
                findings.Add(new("non-ascii", at));
        }
    }

    private static void Wording(string text, List<ScanFinding> findings)
    {
        foreach (Match m in RoleMarker().Matches(text)) findings.Add(new("role-marker", m.Value.Trim()));
        foreach (var sentence in SentenceBreak().Split(text))
        {
            if (AllowedSentences.Contains(sentence.Trim())) continue;
            foreach (var p in Phrases)
                if (HasPhrase(sentence, p)) findings.Add(new("phrase", $"{p}: {sentence.Trim()}"));
            foreach (var p in AccessWording)
                if (HasPhrase(sentence, p)) findings.Add(new("access-wording", $"{p}: {sentence.Trim()}"));
        }
    }

    /// <summary>The phrase as whole words, case-insensitive.</summary>
    public static bool HasPhrase(string text, string phrase) =>
        Regex.IsMatch(text, @"(?<![A-Za-z0-9_])" + Regex.Escape(phrase).Replace(@"\ ", @"\s+") + @"(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);

    private static void Links(string text, List<ScanFinding> findings)
    {
        foreach (var d in DeniedHosts)
            if (text.Contains(d, StringComparison.OrdinalIgnoreCase)) findings.Add(new("denied-host", d));
        var rest = text;
        foreach (Match m in Url().Matches(text))
        {
            var origin = AllowedOrigins.FirstOrDefault(o => m.Value.StartsWith(o, StringComparison.Ordinal));
            if (origin is null || !OriginEnds(text, m.Index + origin.Length, out var withPath))
            {
                findings.Add(new("link-host", m.Value));
                continue;
            }
            if (withPath)
            {
                var path = m.Value.TrimEnd('.', ';', ':')[origin.Length..];
                if (!AllowedPaths.Contains(path)) findings.Add(new("link-path", m.Value));
            }
            rest = rest.Replace(m.Value, "", StringComparison.Ordinal);
        }
        // A scheme-less or obfuscated link: any "//" left after the allowed URLs are taken out.
        if (rest.Contains("//", StringComparison.Ordinal)) findings.Add(new("link-other", "//"));
    }

    /// <summary>
    /// Where an allowed origin's host name ends, at <paramref name="k"/> in the text (security review Q4). A bare origin
    /// is accepted only when the host is followed by the end of the text, whitespace, or one of <c>. , ; )</c> followed
    /// by whitespace or the end. A <c>/</c> starts a path, which must then be a listed one (<paramref name="withPath"/>).
    /// Anything else, such as a further host label, <c>@</c>, a port, <c>?</c> or <c>#</c>, is not one of our links.
    /// </summary>
    private static bool OriginEnds(string text, int k, out bool withPath)
    {
        withPath = false;
        static bool EndOrSpace(string t, int i) => i >= t.Length || char.IsWhiteSpace(t[i]);
        if (EndOrSpace(text, k)) return true;
        if (text[k] is '.' or ',' or ';' or ')' && EndOrSpace(text, k + 1)) return true;
        withPath = text[k] == '/';
        return withPath;
    }

    [GeneratedRegex(@"@\*.*?\*@", RegexOptions.Singleline)]
    private static partial Regex RazorComment();

    [GeneratedRegex(@"@code\s*\{.*", RegexOptions.Singleline)]
    private static partial Regex RazorCode();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"@(?:\([^)]*\)|[A-Za-z_][\w.]*(?:\([^)]*\))?)")]
    private static partial Regex RazorExpression();

    [GeneratedRegex(@"^\s*@(page|inject|using|implements|inherits|attribute|namespace)\b.*$", RegexOptions.Multiline)]
    private static partial Regex RazorDirective();

    /// <summary>The text a visitor can read: Razor comments, the code block, directives, tags and expressions removed.</summary>
    public static string VisibleText(string razor)
    {
        var s = RazorComment().Replace(razor, " ");
        s = RazorCode().Replace(s, " ");
        s = RazorDirective().Replace(s, " ");
        s = Tag().Replace(s, "\n");
        s = RazorExpression().Replace(s, " ");
        return s;
    }
}

namespace MudMaps.Server.Components;

/// <summary>
/// The usage half of the lookup index. Tracked files come from the git index, the same set as <c>git ls-files</c>,
/// not a walk that applies <c>.gitignore</c>, because a tracked file under a directory named in <c>.gitignore</c>
/// (MudBlazor's <c>Icon</c>) would otherwise disappear. No process is started. A hit is a whole word: the character
/// before and after is not a letter, digit or underscore.
/// </summary>
public static class UsageScan
{
    public const long MaxFileBytes = 2 * 1024 * 1024;

    public static IReadOnlyList<string> TrackedFiles(string clone)
    {
        // The index, not a walk. A tracked file under a gitignored directory name is still listed, and no process is started.
        return ReadIndex(Path.Combine(clone, ".git", "index"))
            .Where(p => p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".razor", StringComparison.Ordinal))
            .Where(p => p is not "" && !p.Contains("..", StringComparison.Ordinal) && !Path.IsPathRooted(p))
            .ToList();
    }

    public static string Head(string clone)
    {
        var git = Path.Combine(clone, ".git");
        var head = File.ReadAllText(Path.Combine(git, "HEAD")).Trim();
        if (!head.StartsWith("ref: ", StringComparison.Ordinal)) return head;
        var name = head["ref: ".Length..];
        var loose = Path.Combine(git, name.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(loose)) return File.ReadAllText(loose).Trim();
        var packed = Path.Combine(git, "packed-refs");
        if (!File.Exists(packed)) throw new InvalidOperationException("commit not found");
        foreach (var line in File.ReadLines(packed))
        {
            if (line.Length == 0 || line[0] == '#' || line[0] == '^') continue;
            var space = line.IndexOf(' ');
            if (space > 0 && line[(space + 1)..] == name) return line[..space];
        }
        throw new InvalidOperationException("commit not found");
    }

    /// <summary>Paths in a version-2 or version-3 git index. The same set <c>git ls-files</c> would print.</summary>
    internal static List<string> ReadIndex(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12 || bytes[0] != 'D' || bytes[1] != 'I' || bytes[2] != 'R' || bytes[3] != 'C')
            throw new InvalidOperationException("not an index");
        var version = U32(bytes, 4);
        if (version is not (2 or 3)) throw new InvalidOperationException("index version");
        var count = U32(bytes, 8);
        var list = new List<string>(count);
        var i = 12;
        for (var n = 0; n < count; n++)
        {
            var start = i;
            if (i + 62 > bytes.Length) throw new InvalidOperationException("index entry");
            var flags = (bytes[i + 60] << 8) | bytes[i + 61];
            var nameLen = flags & 0xFFF;
            var nameAt = i + 62;
            string name;
            if (nameLen == 0xFFF)
            {
                var end = Array.IndexOf(bytes, (byte)0, nameAt);
                if (end < 0) throw new InvalidOperationException("index name");
                name = System.Text.Encoding.UTF8.GetString(bytes, nameAt, end - nameAt);
                i = end + 1;
            }
            else
            {
                if (nameAt + nameLen > bytes.Length) throw new InvalidOperationException("index name");
                name = System.Text.Encoding.UTF8.GetString(bytes, nameAt, nameLen);
                i = nameAt + nameLen + 1;
            }
            while ((i - start) % 8 != 0) i++;
            list.Add(name.Replace('\\', '/'));
        }
        return list;
    }

    private static int U32(byte[] bytes, int at) => (bytes[at] << 24) | (bytes[at + 1] << 16) | (bytes[at + 2] << 8) | bytes[at + 3];

    /// <summary>Whole-word hits of <paramref name="names"/> in <paramref name="text"/>, in file order.</summary>
    public static List<(string Name, int Line, string Text)> Hits(string text, IReadOnlySet<string> names)
    {
        var hits = new List<(string, int, string)>();
        var line = 1;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }
            if (!IsIdentStart(c))
            {
                i++;
                continue;
            }
            var start = i;
            i++;
            while (i < text.Length && IsIdentPart(text[i])) i++;
            var word = text.Substring(start, i - start);
            if (!names.Contains(word)) continue;
            var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
            var lineEnd = text.IndexOf('\n', start);
            if (lineEnd < 0) lineEnd = text.Length;
            var raw = text[lineStart..lineEnd].TrimEnd('\r').Trim();
            hits.Add((word, line, raw));
        }
        return hits;
    }

    public static Dictionary<string, LookupShard.Posting> Postings(IEnumerable<(string File, string Text)> files, IReadOnlySet<string> names)
    {
        var grouped = new Dictionary<string, List<LookupShard.Hit>>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (file, text) in files)
        {
            foreach (var (name, line, raw) in Hits(text, names))
            {
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (!grouped.TryGetValue(name, out var list)) grouped[name] = list = [];
                if (list.Count >= LookupShard.MaxHitsStored) continue;
                var clipped = Clip(raw);
                list.Add(new LookupShard.Hit(file.Replace('\\', '/'), line, clipped));
            }
        }
        return counts.ToDictionary(p => p.Key, p => new LookupShard.Posting(p.Value, grouped[p.Key]), StringComparer.Ordinal);
    }

    public static string Clip(string s)
    {
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= LookupShard.MaxLineChars ? clean : clean[..LookupShard.MaxLineChars];
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';

    private static bool IsIdentPart(char c) => char.IsLetter(c) || char.IsDigit(c) || c == '_';
}

namespace MudMaps.Server.Components;

/// <summary>
/// Recognises the licence of a repository version from its root LICENSE files (sentinel:02314 F10, design 1.7). Only
/// texts it knows are named; anything else is unknown, and an unknown or mismatched licence gives facts only.
/// </summary>
public static class LicenseDetector
{
    /// <summary>Licences whose copied prose is never returned (design 1.7, Q7).</summary>
    public static readonly IReadOnlySet<string> Copyleft = new HashSet<string>(StringComparer.Ordinal)
    {
        "GPL-2.0", "GPL-3.0", "LGPL-2.1", "LGPL-3.0", "AGPL-3.0", "MPL-2.0", "EPL-2.0",
    };

    /// <summary>Root-level file names read as licence files.</summary>
    public static bool IsLicenseFile(string relativePath)
    {
        if (relativePath.Contains('/')) return false;
        var name = relativePath.ToUpperInvariant();
        return name is "LICENSE" or "LICENSE.TXT" or "LICENSE.MD" or "LICENCE" or "LICENCE.TXT" or "LICENCE.MD" or "COPYING" or "COPYING.TXT";
    }

    /// <summary>
    /// The SPDX id of one licence text, or null when it is not recognised. The title lines decide: a GPL-2.0 text
    /// names the Lesser licence in its own preamble, so searching the whole body for "lesser" misreads it.
    /// Only the body is searched for the MIT wording, which is the one licence commonly shipped without a title.
    /// </summary>
    public static string? Detect(string text)
    {
        var clipped = text.Length > 64 * 1024 ? text[..(64 * 1024)] : text;
        var head = Head(clipped);
        if (head.StartsWith("gnu affero general public license", StringComparison.Ordinal))
            return head.Contains("version 3", StringComparison.Ordinal) ? "AGPL-3.0" : null;
        if (head.StartsWith("gnu lesser general public license", StringComparison.Ordinal))
        {
            if (head.Contains("version 3", StringComparison.Ordinal)) return "LGPL-3.0";
            return head.Contains("version 2.1", StringComparison.Ordinal) ? "LGPL-2.1" : null;
        }
        if (head.StartsWith("gnu general public license", StringComparison.Ordinal))
        {
            if (head.Contains("version 3", StringComparison.Ordinal)) return "GPL-3.0";
            return head.Contains("version 2", StringComparison.Ordinal) ? "GPL-2.0" : null;
        }
        if (head.StartsWith("mozilla public license version 2.0", StringComparison.Ordinal)) return "MPL-2.0";
        if (head.StartsWith("apache license version 2.0", StringComparison.Ordinal)) return "Apache-2.0";
        if (head.StartsWith("mit license", StringComparison.Ordinal)) return "MIT";
        var body = Normalize(clipped);
        if (body.Contains("permission is hereby granted, free of charge, to any person obtaining a copy", StringComparison.Ordinal)
            && body.Contains("the above copyright notice and this permission notice shall be included", StringComparison.Ordinal))
            return "MIT";
        return null;
    }

    /// <summary>
    /// The licence state of a version given all its root licence texts and the manifest's id: every text must be
    /// recognised and agree with the manifest, and a copyleft licence is facts-only even when it matches.
    /// </summary>
    public static (LicenseState State, string? Detected) Check(IReadOnlyList<string> licenseTexts, string manifest)
    {
        if (licenseTexts.Count == 0) return (LicenseState.Missing, null);
        string? detected = null;
        foreach (var text in licenseTexts)
        {
            var id = Detect(text);
            if (id is null) return (LicenseState.Unknown, null);
            if (detected is not null && detected != id) return (LicenseState.Unknown, null);
            detected = id;
        }
        if (detected != manifest) return (LicenseState.Mismatch, detected);
        return Copyleft.Contains(detected) ? (LicenseState.Copyleft, detected) : (LicenseState.Match, detected);
    }

    private static string Normalize(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        var space = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
            {
                sb.Append(' ');
                space = false;
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>The first two non-empty lines, each whitespace-collapsed and joined with one space, lowercased.</summary>
    private static string Head(string s)
    {
        var lines = new List<string>(2);
        foreach (var raw in s.Split('\n'))
        {
            var line = Normalize(raw.TrimEnd('\r'));
            if (line.Length == 0) continue;
            lines.Add(line);
            if (lines.Count == 2) break;
        }
        return string.Join(' ', lines);
    }
}

namespace MudMaps.Server.Components;

/// <summary>A file of one repository version: its path relative to the repository root ('/'-separated) and its text.</summary>
public sealed record SourceFile(string Path, string Text);

/// <summary>The file kinds the table builder reads (moved from the clone reader, which left with the branch tables).</summary>
public static class SourceKinds
{
    public static bool Kept(string name) =>
        name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".props", StringComparison.OrdinalIgnoreCase);
}

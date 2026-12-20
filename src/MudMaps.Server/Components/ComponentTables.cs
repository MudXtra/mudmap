namespace MudMaps.Server.Components;

/// <summary>
/// Configuration for the component tables in the server: whether they are on, and where the table generator's files are.
/// Off by default: it is its own kill switch (security review F15, 02395 T6). The generator's own
/// settings (release checks, archive fetch, retry, parse limits) are <c>TableGenOptions</c>, in the generator.
/// </summary>
public sealed class ComponentOptions
{
    public const string Section = "Maps:Components";

    /// <summary>Serve the component tables at all. Off: the loader reads nothing.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The table directory the generator writes and the server only reads. No place is built in: empty or missing means
    /// no tables, and the component tools give their not-ready answer (F9). The deployment sets it.
    /// </summary>
    public string? TableDirectory { get; set; }

    /// <summary>How often the loader looks at <c>index.json</c> (design 02394 section 2 item 6).</summary>
    public int LoadIntervalSeconds { get; set; } = 60;

    /// <summary>The longest one load of the files may take; past it the load is abandoned and the previous tables stay (F7).</summary>
    public int LoadTimeoutSeconds { get; set; } = 60;
}

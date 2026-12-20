using System.Text.Json.Nodes;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The displayed pin of a moved-pin marker (mm-external-pins, fix 4, review 760d0c42): when cleaning the pin
/// as written would turn a moved pin into one that names a recorded version exactly (<c>3.0.&#x200B;8</c> cleans to
/// <c>3.0.8</c>), the writer stores <see cref="ExternalPins.UnshownPin"/> instead, so the writer and the reader (which, with no
/// raw pins in the slot, resolves the stored pin) agree.
/// </summary>
public sealed partial class TableFileTests
{
    private const string HiddenPin = "3.0.​8";

    private static (string, string)[] AFilesWithUnreadableImport(string pin)
    {
        var a = TransitivePins.AFiles(pin);
        a[0] = (a[0].Item1, a[0].Item2.Replace("</Project>", """<Import Project="Missing.props" /></Project>""", StringComparison.Ordinal));
        return a;
    }

    /// <summary>The review's failing case, ported: the Partial table has no slot raw pins and the reader must accept what the writer wrote.</summary>
    [Theory]
    [InlineData("3.0.9", "3.0.9")]
    [InlineData(HiddenPin, ExternalPins.UnshownPin)]
    public async Task Round4_Generated_partial_moved_pin_round_trips(string pin, string written)
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), AFilesWithUnreadableImport(pin));
        var file = Path.Combine(r.Dir, TableFile.VersionFileName(TransitivePins.LibA.Repo, "1.0.0")!);
        var node = JsonNode.Parse(File.ReadAllText(file))!;
        Assert.NotNull(node["slot"]!["table"]);
        Assert.Null(node["slot"]!["pins"]);
        var marker = TableMarkers(node).Single()!;
        Assert.Equal("3.0.8", (string?)marker["recorded"]);
        Assert.Equal(written, (string?)marker["pin"]);
        Assert.Empty(LinkRefused(r, null));
    }

    /// <summary>
    /// The same pin with raw pins in the slot. A raw pin with a hidden character is refused by the writer (the slot's text check), so
    /// a file with such a pin and raw pins cannot exist; the rule with raw pins is checked at the shared function below.
    /// </summary>
    [Fact]
    public async Task An_ordinary_moved_pin_is_written_and_read_exactly_with_raw_pins_in_the_slot()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), TransitivePins.AFiles("3.0.9"));
        var file = Path.Combine(r.Dir, TableFile.VersionFileName(TransitivePins.LibA.Repo, "1.0.0")!);
        var node = JsonNode.Parse(File.ReadAllText(file))!;
        Assert.NotNull(node["slot"]!["pins"]);
        Assert.Equal("3.0.9", (string?)TableMarkers(node).Single()!["pin"]);
        Assert.Empty(LinkRefused(r, null));
        var (loader, tables) = Loader(r, manifest: TransitiveManifest);
        await loader.LoadAsync(CancellationToken.None);
        Assert.Empty(loader.LastRefused);
        Assert.Equal([new MovedPin("AuralizeBlazor", "3.0.9", "3.0.8")], tables.Snapshot.Repos[TransitivePins.LibA.Repo].ReleaseTable!.ExternalPinsMoved);
    }

    /// <summary>The shared function with raw pins: the hidden-character pin gets the placeholder, and the stored marker must be that.</summary>
    [Fact]
    public void The_shared_rule_with_raw_pins_writes_the_placeholder_and_refuses_the_cleaned_text()
    {
        var newer = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == "3.0.8").Table;
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["AuralizeBlazor"] = HiddenPin };
        var expected = new MovedPin("AuralizeBlazor", ExternalPins.UnshownPin, "3.0.8");
        Assert.Equal([expected], ExternalPins.Effective("test/LibA", pins, [newer]));
        // The reader's comparison of stored and effective markers (TableFile.Build) is on these tuples.
        Assert.NotEqual(expected, new MovedPin("AuralizeBlazor", "3.0.8", "3.0.8"));
    }

    /// <summary>A stored placeholder is a moved pin: it must still name the version the held table has.</summary>
    [Fact]
    public async Task A_stored_placeholder_marker_with_the_wrong_recorded_version_is_refused()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), AFilesWithUnreadableImport(HiddenPin));
        Assert.Empty(LinkRefused(r, null));
        Assert.Contains(LinkRefused(r, n => TableMarkers(n).Single()!["recorded"] = "3.0.7"), x => x.Entry == TransitivePins.LibA);
    }

    /// <summary>The cleaned text of a stored marker that now names a recorded version exactly stays refused: the placeholder is the only form.</summary>
    [Fact]
    public async Task A_stored_cleaned_pin_that_names_a_recorded_version_is_still_refused_without_raw_pins()
    {
        await using var r = await TransitiveTables(TransitivePins.BFiles("3.0.7"), AFilesWithUnreadableImport(HiddenPin));
        Assert.Contains(LinkRefused(r, n => TableMarkers(n).Single()!["pin"] = "3.0.8"), x => x.Entry == TransitivePins.LibA);
    }

    [Fact]
    public void The_formatter_changes_only_pins_whose_cleaned_text_resolves_differently()
    {
        string Show(string spec) => ExternalPins.MarkerPin("AuralizeBlazor", spec);
        Assert.Equal("3.0.9", Show("3.0.9"));
        Assert.Equal("[3.0.9]", Show("[3.0.9]"));
        Assert.Equal("[3.0.7, 3.0.9)", Show("[3.0.7, 3.0.9)"));
        Assert.Equal(ExternalPins.UnshownPin, Show(HiddenPin));
        Assert.Equal(ExternalPins.UnshownPin, Show("[3.0.​8]"));
        // An exact pin has no marker, so the formatter is never asked for one; a spec that cleans to nothing keeps the old text.
        Assert.Equal(UpstreamText.Withheld, Show("​"));
    }

    [Fact]
    public void The_placeholder_can_never_be_a_recorded_version_and_is_a_stable_clean_text()
    {
        Assert.Equal(ExternalPins.UnshownPin, UpstreamText.Clean(ExternalPins.UnshownPin, 40));
        foreach (var p in ExternalBases.Packages) Assert.False(ExternalBases.PinIsRecorded(p, ExternalPins.UnshownPin));
        var moved = ExternalBases.Resolve("AuralizeBlazor", ExternalPins.UnshownPin)!.Value;
        Assert.False(moved.Exact);
        Assert.Equal(ExternalBases.Find("AuralizeBlazor")!.Version, moved.Package.Version);
    }

    /// <summary>With no raw pins the reader resolves the stored placeholder to the fallback a moved pin gets.</summary>
    [Fact]
    public void The_shared_rule_accepts_a_stored_placeholder_only_for_the_fallback_version_held()
    {
        var older = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == "3.0.7").Table;
        var newer = ExternalBases.Versions("AuralizeBlazor").Single(p => p.Version == "3.0.8").Table;
        var ok = new MovedPin("AuralizeBlazor", ExternalPins.UnshownPin, "3.0.8");
        Assert.Equal([ok], ExternalPins.Effective("test/LibA", null, [newer], [ok]));
        Assert.Null(ExternalPins.Effective("test/LibA", null, [older], [ok with { Recorded = "3.0.7" }]));
        Assert.Null(ExternalPins.Effective("test/LibA", null, [newer], [ok with { Recorded = "3.0.7" }]));
    }
}

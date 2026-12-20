using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>Small synthetic repositories on disk for table-builder tests.</summary>
internal static class TestRepo
{
    public const string MitText = """
        MIT License

        Copyright (c) 2026 Test

        Permission is hereby granted, free of charge, to any person obtaining a copy
        of this software and associated documentation files (the "Software"), to deal
        in the Software without restriction.

        The above copyright notice and this permission notice shall be included in all
        copies or substantial portions of the Software.
        """;

    public const string Gpl2Text = """
                            GNU GENERAL PUBLIC LICENSE
                               Version 2, June 1991
        Everyone is permitted to copy and distribute verbatim copies.
        """;

    public static string Csproj(string tfms = "net8.0;net10.0", string extra = "") => $"""
        <Project Sdk="Microsoft.NET.Sdk.Razor">
          <PropertyGroup><TargetFrameworks>{tfms}</TargetFrameworks></PropertyGroup>
          {extra}
        </Project>
        """;

    public static string Create(params (string Path, string Text)[] files)
    {
        var dir = Directory.CreateTempSubdirectory("mudmaps-comp-").FullName;
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return dir;
    }

    public static ManifestEntry Entry(string repo, IReadOnlyList<string> paths, string license = "MIT", IReadOnlyList<string>? packages = null) =>
        new(repo, RepoKind.Library, paths, license, packages ?? []);

    public static ComponentTable Build(string dir, IReadOnlyList<string> paths, string license = "MIT", string repo = "test/Lib",
        IReadOnlyList<(string Package, ComponentTable Table)>? deps = null, ParseLimits? limits = null, string version = "1.0.0",
        IReadOnlySet<string>? packages = null, string? commit = null)
    {
        var entry = Entry(repo, paths, license);
        var failures = new List<FileFailure>();
        IEnumerable<SourceFile> Files() => WorkingTree.Files(dir, paths, 8 * 1024 * 1024, failures);
        // The facts read reports into the same failures as the service's does (cross-review M1, 02354 F4).
        var facts = ProjectFacts.Read(Files(), paths, packages ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "MudBlazor" }, failures);
        return TableBuilder.Build(new BuildInput
        {
            Entry = entry,
            Source = TableSource.Release,
            Version = version,
            Commit = commit ?? new string('a', 40),
            Files = Files,
            PreFailures = failures,
            Facts = facts,
            Dependencies = deps ?? [],
            Limits = limits ?? ParseLimits.Default,
        }, CancellationToken.None);
    }

    /// <summary>Builds on a large-stack thread, as the service does.</summary>
    public static Task<ComponentTable> BuildOnParseThread(string dir, IReadOnlyList<string> paths, ParseLimits? limits = null) =>
        ParseThread.RunAsync(() => Build(dir, paths, limits: limits), 64);
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

public sealed class TableVersionGuardTests
{
    [Fact]
    public void Python_guard_passes_and_compiled_identity_matches_pin()
    {
        var root = FindRepositoryRoot();
        var pin = File.ReadAllLines(Path.Combine(root, "src/MudMaps.Tables/table-version.txt"))
            .Last(line => line.StartsWith("version ", StringComparison.Ordinal) || line.StartsWith("same-format ", StringComparison.Ordinal));
        var match = Regex.Match(pin, @"^(?:version|same-format) ([1-9][0-9]*) code [0-9a-f]{64}(?: .+)?$");
        Assert.True(match.Success, $"Malformed final version pin: {pin}");
        Assert.Equal($"1/v{match.Groups[1].Value}", TableFileIo.BuildIdentity);
        Assert.Equal("t1-v" + match.Groups[1].Value, TableFileIo.IdentityDir);

        var start = new ProcessStartInfo("python3")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("tools/tablegen/table_version.py");
        start.ArgumentList.Add("check");
        start.ArgumentList.Add("--dev");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Python guard");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"Guard failed ({process.ExitCode}). stdout: {stdout} stderr: {stderr}");
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MudMaps.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Could not find repository root");
    }
}

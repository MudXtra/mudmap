using System.Runtime.CompilerServices;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Table folders for tests, under the rules the readers and the generator now hold (design r2 §12.2, §13.0): every path
/// component from <c>/</c> owned by root or this user and not writable by other, with no sticky exception, and writable by
/// group only in the process's own private group (§13.0 as amended).
/// <c>/tmp</c> is sticky and world-writable, so the test process's temporary directory is moved, once, to a private folder
/// under the user's cache that satisfies the rule (or <c>MUDMAPS_TEST_TMP</c> when set). A table folder is
/// <c>&lt;root&gt;/&lt;IdentityDir&gt;</c>: the generator writes only there, and the server is configured with the root.
/// </summary>
internal static class TestTables
{
    [ModuleInitializer]
    internal static void StrictTemp()
    {
        if (!OperatingSystem.IsLinux()) return;
        var baseDir = Environment.GetEnvironmentVariable("MUDMAPS_TEST_TMP") is { Length: > 0 } t
            ? t
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "mudmaps-tests");
        Directory.CreateDirectory(baseDir);
        File.SetUnixFileMode(baseDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var run = Path.Combine(baseDir, $"run-{Environment.ProcessId}");
        Directory.CreateDirectory(run);
        File.SetUnixFileMode(run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("TMPDIR", run);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(run, recursive: true);
            }
            catch (Exception)
            {
                // Best effort: a later run deletes nothing of another run's folder.
            }
        };
    }

    /// <summary>This build's identity folder name (t1-v3 on this branch).</summary>
    public static string IdentityDir => TableFileIo.IdentityDir ?? throw new InvalidOperationException("no identity");

    /// <summary>A new root with an empty identity folder, mode 0700; returns the identity folder.</summary>
    public static string NewFolder(string prefix)
    {
        var root = Directory.CreateTempSubdirectory(prefix).FullName;
        var dir = Path.Combine(root, IdentityDir);
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    /// <summary>The root the server is configured with, for an identity folder from <see cref="NewFolder"/>.</summary>
    public static string Root(string folder) => Path.GetDirectoryName(folder)!;

    /// <summary>An open handle on a table folder (the owner rule on), as the generator opens it.</summary>
    public static TableDirectoryHandle Open(string folder) => TableDirectoryHandle.Open(folder, ownerRule: true);
}

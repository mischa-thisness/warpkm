using System.IO;

namespace WarpKMWin.Tests;

/// <summary>Finds files of this repository (spec vectors, the Go peer, the example config) from the test output folder.</summary>
internal static class RepoFiles
{
    private static readonly Lazy<string> Root = new(FindRoot);

    public static string PathOf(params string[] parts) => Path.Combine([Root.Value, .. parts]);

    public static string ReadText(params string[] parts) => File.ReadAllText(PathOf(parts));

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "spec", "wkm1-vectors.json")) &&
                Directory.Exists(Path.Combine(dir.FullName, "peer")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("repository root (spec/wkm1-vectors.json) not found above " + AppContext.BaseDirectory);
    }
}

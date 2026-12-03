using System.IO;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>warp_diagnostics shows paths under the user profile as ~ so the user name is not returned (SEC-25).</summary>
public sealed class DiagnosticsPrivacyTests
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void PathsUnderTheProfileStartWithTilde()
    {
        string cfg = Path.Combine(Home, ".config", "warpkm", "config.json");
        Assert.Equal("~" + Path.DirectorySeparatorChar + Path.Combine(".config", "warpkm", "config.json"),
            WarpKMAgentServer.HomeRelativePath(cfg));
        Assert.Equal("~", WarpKMAgentServer.HomeRelativePath(Home));
        Assert.Equal("~" + Path.DirectorySeparatorChar + "x", WarpKMAgentServer.HomeRelativePath(Home.ToUpperInvariant() + Path.DirectorySeparatorChar + "x"));
    }

    [Fact]
    public void OtherPathsAreUnchanged()
    {
        string sibling = Home + "-other" + Path.DirectorySeparatorChar + "config.json";
        Assert.Equal(sibling, WarpKMAgentServer.HomeRelativePath(sibling));
        string programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WarpKM", "adb.exe");
        Assert.Equal(programFiles, WarpKMAgentServer.HomeRelativePath(programFiles));
        Assert.Equal("", WarpKMAgentServer.HomeRelativePath(""));
    }
}

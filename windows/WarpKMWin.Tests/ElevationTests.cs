using System.IO;
using System.Xml.Linq;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// An elevated WarpKMWin runs code only from admin-only folders, and the logon task runs elevated
/// only when installed there (SEC-9).
/// </summary>
public sealed class ElevationTests
{
    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void ProgramFilesIsAdminOnlyButTheProfileIsNot()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(SystemHelpers.IsInAdminOnlyLocation(Path.Combine(pf, "WarpKM", "WarpKMWin.exe")));
        Assert.False(SystemHelpers.IsInAdminOnlyLocation(Path.Combine(home, "warpkm", "windows", "WarpKMWin", "publish", "WarpKMWin.exe")));
        Assert.False(SystemHelpers.IsInAdminOnlyLocation(pf + "Evil\\adb.exe"));
        Assert.False(SystemHelpers.IsInAdminOnlyLocation(Path.Combine(pf, "..", "Users", "x", "adb.exe")));
        Assert.False(SystemHelpers.IsInAdminOnlyLocation(""));
        Assert.False(SystemHelpers.IsInAdminOnlyLocation("adb.exe"));
    }

    [Theory]
    [InlineData(true, "HighestAvailable")]
    [InlineData(false, "LeastPrivilege")]
    public void StartupTaskXmlCarriesRunLevelAndEscapesThePath(bool elevated, string runLevel)
    {
        const string exe = @"C:\Program Files\WarpKM & Co\<x>\WarpKMWin.exe";
        var doc = XDocument.Parse(SystemHelpers.BuildStartupTaskXml(exe, elevated));
        Assert.Equal(runLevel, doc.Descendants(TaskNs + "RunLevel").Single().Value);
        Assert.Equal(exe, doc.Descendants(TaskNs + "Command").Single().Value);
        Assert.Equal("--tray", doc.Descendants(TaskNs + "Arguments").Single().Value);
        Assert.Equal("3", doc.Descendants(TaskNs + "Count").Single().Value);
    }

    [Fact]
    public void AdbIsAlwaysAnAbsoluteExe()
    {
        string? adb = SystemHelpers.FindAdbExecutable(out string? refused);
        if (adb != null)
        {
            Assert.True(Path.IsPathFullyQualified(adb), adb);
            Assert.EndsWith("adb.exe", adb, StringComparison.OrdinalIgnoreCase);
            if (SystemHelpers.IsElevated()) Assert.True(SystemHelpers.IsInAdminOnlyLocation(adb), adb);
        }
        if (!SystemHelpers.IsElevated()) Assert.Null(refused);
    }
}

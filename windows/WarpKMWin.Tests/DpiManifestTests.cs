using System.Xml.Linq;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The low-level mouse hook reports physical pixels, so WarpKMWin must be per-monitor DPI aware
/// or monitor rectangles and cursor positions are virtualised on differently scaled monitors (COR-20).
/// </summary>
public sealed class DpiManifestTests
{
    private static readonly XNamespace Ws2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
    private static readonly XNamespace Asm3 = "urn:schemas-microsoft-com:asm.v3";

    [Fact]
    public void ManifestDeclaresPerMonitorV2AndNoElevation()
    {
        var doc = XDocument.Parse(RepoFiles.ReadText("windows", "WarpKMWin", "app.manifest"));
        string awareness = doc.Descendants(Ws2016 + "dpiAwareness").Single().Value;
        Assert.StartsWith("PerMonitorV2", awareness.Trim(), StringComparison.Ordinal);
        Assert.Equal("asInvoker", doc.Descendants(Asm3 + "requestedExecutionLevel").Single().Attribute("level")?.Value);
    }

    [Fact]
    public void ProjectEmbedsTheManifest()
    {
        var proj = XDocument.Parse(RepoFiles.ReadText("windows", "WarpKMWin", "WarpKMWin.csproj"));
        Assert.Equal("app.manifest", proj.Descendants("ApplicationManifest").Single().Value);
        Assert.Empty(proj.Descendants("ApplicationHighDpiMode"));
    }
}

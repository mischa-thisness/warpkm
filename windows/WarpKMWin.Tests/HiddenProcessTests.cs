using System.Diagnostics;
using System.IO;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The helper the start-at-login code runs schtasks through: it reports the real exit code and
/// output, and a process that outlives the timeout as null instead of throwing (COR-34). These
/// tests run cmd.exe only; they never touch Task Scheduler.
/// </summary>
public sealed class HiddenProcessTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    private static readonly string[] EchoAndExit3 = { "/d", "/c", "echo out& echo err 1>&2& exit 3" };
    // ping to the loopback address with one-second gaps: a harmless way to take ~5 s.
    private static readonly string[] SlowCommand = { "/d", "/c", "ping -n 6 127.0.0.1 >nul" };

    [Fact]
    public void ReturnsExitCodeAndOutput()
    {
        int? code = SystemHelpers.RunHiddenProcess(Cmd, EchoAndExit3, 10000, out string stdout, out string stderr);
        Assert.Equal(3, code);
        Assert.Contains("out", stdout);
        Assert.Contains("err", stderr);
    }

    [Fact]
    public void SlowProcessTimesOutAsNullWithoutThrowing()
    {
        var sw = Stopwatch.StartNew();
        int? code = SystemHelpers.RunHiddenProcess(Cmd, SlowCommand, 300, out _, out _);
        Assert.Null(code);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"took {sw.Elapsed}");
    }
}

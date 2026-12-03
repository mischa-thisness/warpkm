using System.Windows.Threading;
using WarpKMWin.Services;
using WarpKMWin.ViewModels;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// Settings edits are written to config.json once per burst, and the UDP engine is only
/// reconfigured (with its HELLO/PING burst) when a route setting changed (PERF-3).
/// </summary>
public sealed class SettingsSaveTests
{
    private static void OnDispatcherThread(Action<Dispatcher> body)
    {
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try { body(Dispatcher.CurrentDispatcher); }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void BurstOfRequestsRunsOnceOnFlush()
    {
        OnDispatcherThread(d =>
        {
            int runs = 0;
            var save = new DebouncedAction(d, TimeSpan.FromHours(1), () => runs++);
            for (int i = 0; i < 120; i++) save.Request();
            Assert.Equal(0, runs);
            Assert.True(save.IsPending);

            save.Flush();
            Assert.Equal(1, runs);
            Assert.False(save.IsPending);

            save.Flush();
            Assert.Equal(1, runs);
        });
    }

    [Fact]
    public void CancelDropsTheWaitingRun()
    {
        OnDispatcherThread(d =>
        {
            int runs = 0;
            var save = new DebouncedAction(d, TimeSpan.FromHours(1), () => runs++);
            save.Request();
            save.Cancel();
            save.Flush();
            Assert.Equal(0, runs);
        });
    }

    [Fact]
    public void RunsByItselfAfterTheDelay()
    {
        OnDispatcherThread(d =>
        {
            int runs = 0;
            var frame = new DispatcherFrame();
            var save = new DebouncedAction(d, TimeSpan.FromMilliseconds(20), () => { runs++; frame.Continue = false; });
            var guard = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Normal, (_, _) => frame.Continue = false, d);
            save.Request();
            save.Request();
            Dispatcher.PushFrame(frame);
            guard.Stop();
            Assert.Equal(1, runs);
            Assert.False(save.IsPending);
        });
    }

    [Fact]
    public void RouteSettingsIgnoreNonRouteChanges()
    {
        var cfg = new WarpConfig { LanPeerIp = "192.0.2.10" };
        var before = UdpRouteSettings.From(cfg);
        cfg.Sensitivity = 1.7;
        cfg.MacPortal = new EdgePortal(0.25, 0.5, 0);
        cfg.BarrierMs = 40;
        Assert.Equal(before, UdpRouteSettings.From(cfg));
    }

    [Fact]
    public void RouteSettingsSeeRouteChanges()
    {
        var cfg = new WarpConfig { LanPeerIp = "192.0.2.10" };
        var before = UdpRouteSettings.From(cfg);
        cfg.LanPeerIp = "192.0.2.11";
        Assert.NotEqual(before, UdpRouteSettings.From(cfg));

        cfg.LanPeerIp = "192.0.2.10";
        cfg.Role = cfg.Role == WarpRole.Host ? WarpRole.Client : WarpRole.Host;
        Assert.NotEqual(before, UdpRouteSettings.From(cfg));
    }
}

using System.Security.AccessControl;
using System.Security.Principal;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The single-instance mutex and wake event carry an ACL for the current user, and a second
/// instance wakes the first instead of throwing (COR-19).
/// </summary>
public sealed class SingleInstanceTests
{
    private static string UniqueName(string kind) => $@"Local\WarpKMWin_Test_{kind}_{Guid.NewGuid():N}";

    [Fact]
    public void SecondAcquireReportsAlreadyRunning()
    {
        string name = UniqueName("Mutex");
        using var first = SingleInstance.TryAcquire(name, out bool firstNew);
        Assert.NotNull(first);
        Assert.True(firstNew);

        bool secondNew = true;
        Mutex? second = null;
        // Another thread, as a second process would be: no ownership is inherited.
        var t = new Thread(() => second = SingleInstance.TryAcquire(name, out secondNew));
        t.Start();
        t.Join();
        second?.Dispose();
        Assert.False(secondNew);
        first!.ReleaseMutex();
    }

    [Fact]
    public void SignalWakeSetsTheEventAndNeverThrows()
    {
        string name = UniqueName("Wake");
        Assert.False(SingleInstance.SignalWake(name)); // nothing to wake yet
        using var wake = SingleInstance.CreateWakeEvent(name);
        Assert.True(SingleInstance.SignalWake(name));
        Assert.True(wake.WaitOne(1000));
    }

    [Fact]
    public void AclsGrantTheCurrentUserAndNotEveryone()
    {
        SecurityIdentifier me = SingleInstance.CurrentUser();
        var mutexRules = SingleInstance.BuildMutexSecurity(me).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<MutexAccessRule>().ToList();
        Assert.Contains(mutexRules, r => r.IdentityReference.Equals(me) && r.MutexRights.HasFlag(MutexRights.FullControl) && r.AccessControlType == AccessControlType.Allow);
        Assert.DoesNotContain(mutexRules, r => r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));

        var eventRules = SingleInstance.BuildEventSecurity(me).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<EventWaitHandleAccessRule>().ToList();
        Assert.Contains(eventRules, r => r.IdentityReference.Equals(me) && r.EventWaitHandleRights.HasFlag(EventWaitHandleRights.Modify) && r.AccessControlType == AccessControlType.Allow);
        Assert.DoesNotContain(eventRules, r => r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
    }
}

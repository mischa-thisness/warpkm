using System.Security.AccessControl;
using System.Security.Principal;

namespace WarpKMWin.Services;

/// <summary>
/// The single-instance mutex and the "show the flyout" wake event (COR-19). Both are created with
/// an explicit ACL that grants the current user (and SYSTEM) access, instead of the creating
/// token's default DACL: an elevated instance started by the logon task would otherwise create
/// them readable only by Administrators and SYSTEM, and a normal launch of WarpKMWin.exe would
/// crash with UnauthorizedAccessException instead of waking the running instance.
/// </summary>
internal static class SingleInstance
{
    /// <summary>
    /// Creates (and owns) the named mutex. <paramref name="createdNew"/> is false when another
    /// instance already holds it, including when that instance's mutex cannot be opened at all
    /// (for example one started elevated by an older build); the result is then null or a mutex
    /// this process does not own, and the caller should exit.
    /// </summary>
    internal static Mutex? TryAcquire(string name, out bool createdNew)
    {
        try
        {
            return MutexAcl.Create(true, name, out createdNew, BuildMutexSecurity(CurrentUser()));
        }
        catch (UnauthorizedAccessException)
        {
            SystemHelpers.Log("[startup] another WarpKMWin (probably elevated) owns the single-instance mutex; waking it instead");
            createdNew = false;
            return null;
        }
    }

    /// <summary>The auto-reset wake event the running instance waits on.</summary>
    internal static EventWaitHandle CreateWakeEvent(string name) =>
        EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, BuildEventSecurity(CurrentUser()));

    /// <summary>Signals the running instance's wake event. Never throws.</summary>
    internal static bool SignalWake(string name)
    {
        try
        {
            // Modify (EVENT_MODIFY_STATE) is all SetEvent needs; asking for no more keeps this
            // working against an ACL that grants only that.
            using var existing = EventWaitHandleAcl.OpenExisting(name, EventWaitHandleRights.Modify);
            return existing.Set();
        }
        catch (Exception ex)
        {
            SystemHelpers.Log($"[startup] could not wake the running WarpKMWin: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static SecurityIdentifier CurrentUser()
    {
        using var me = WindowsIdentity.GetCurrent();
        return me.User!;
    }

    internal static MutexSecurity BuildMutexSecurity(SecurityIdentifier user)
    {
        var sec = new MutexSecurity();
        sec.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    internal static EventWaitHandleSecurity BuildEventSecurity(SecurityIdentifier user)
    {
        var sec = new EventWaitHandleSecurity();
        sec.AddAccessRule(new EventWaitHandleAccessRule(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), EventWaitHandleRights.FullControl, AccessControlType.Allow));
        return sec;
    }
}

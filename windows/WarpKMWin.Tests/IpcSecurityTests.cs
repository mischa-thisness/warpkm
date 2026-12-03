using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>The CLI pipe is for the user running WarpKMWin only (SEC-10).</summary>
public sealed class IpcSecurityTests
{
    [Fact]
    public void PipeAclAllowsOnlyTheOwnerAndSystemAndDeniesNetwork()
    {
        using var me = WindowsIdentity.GetCurrent();
        var owner = me.User!;
        var rules = WarpIpcServer.BuildPipeSecurity(owner)
            .GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var allowed = rules.Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => (SecurityIdentifier)r.IdentityReference).ToHashSet();
        Assert.Equal(new HashSet<SecurityIdentifier> { owner, new(WellKnownSidType.LocalSystemSid, null) }, allowed);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), allowed);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.WorldSid, null), allowed);
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny
                                    && (SecurityIdentifier)r.IdentityReference == new SecurityIdentifier(WellKnownSidType.NetworkSid, null));
    }

    [Fact]
    public async Task ServesTheOwnerOnAPrivatePipe()
    {
        string name = "WarpKMWin_IPC_test_" + Guid.NewGuid().ToString("N");
        using var server = new WarpIpcServer(cmd => Task.FromResult("echo:" + cmd), name);
        string reply = await Task.Run(() => WarpIpcServer.SendCommand(name, "status", 3000));
        Assert.Equal("echo:status\n", reply);
        // A second command works too: the next instance was opened before the first was served.
        string again = await Task.Run(() => WarpIpcServer.SendCommand(name, "role host", 3000));
        Assert.Equal("echo:role host\n", again);
    }

    [Fact]
    public async Task RefusesToServeWhenTheNameIsAlreadyTaken()
    {
        string name = "WarpKMWin_IPC_test_" + Guid.NewGuid().ToString("N");
        await using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        bool handled = false;
        using var server = new WarpIpcServer(cmd => { handled = true; return Task.FromResult("x"); }, name);
        var done = await Task.WhenAny(server.LoopTask, Task.Delay(5000));
        Assert.Same(server.LoopTask, done);
        Assert.False(handled);
    }
}

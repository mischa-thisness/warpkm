using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace WarpKMWin.Services;

/// <summary>
/// Local Named Pipe control server (\\.\pipe\WarpKMWin_IPC_v1) for fast CLI commands
/// (--status, --bench, --compare, --role, --transport, --release, --jump, --bindings, --preset).
/// Uses raw UTF-8 byte reads/writes (no BOM, no FlushFileBuffers deadlocks).
/// Only the user running WarpKMWin can use it (SEC-10): the pipe's ACL grants access to that user
/// and SYSTEM only and denies network logons, this process creates the first instance and keeps
/// one listening instance open so the name cannot be taken over, and every client's token is
/// checked against the server's user before a command runs.
/// </summary>
public sealed class WarpIpcServer : IDisposable
{
    public const string PipeName = "WarpKMWin_IPC_v1";
    private const int MaxInstances = 2; // the connected instance plus the next listening one
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Func<string, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly SecurityIdentifier _owner;
    private readonly string _pipeName;
    private readonly Task _loopTask;

    public WarpIpcServer(Func<string, Task<string>> handler) : this(handler, PipeName) { }

    /// <summary>For tests: serve on another pipe name.</summary>
    internal WarpIpcServer(Func<string, Task<string>> handler, string pipeName)
    {
        _handler = handler;
        _pipeName = pipeName;
        using (var me = WindowsIdentity.GetCurrent()) _owner = me.User!;
        _loopTask = Task.Run(ListenLoopAsync);
    }

    internal static PipeSecurity BuildPipeSecurity(SecurityIdentifier owner)
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        ps.AddAccessRule(new PipeAccessRule(
            owner,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return ps;
    }

    private NamedPipeServerStream CreateSecuredPipe(bool first)
    {
        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            MaxInstances,
            PipeTransmissionMode.Byte,
            options,
            0,
            0,
            BuildPipeSecurity(_owner));
    }

    /// <summary>The user SID of the connected client, read from its (identification) token.</summary>
    private static SecurityIdentifier? ClientUser(NamedPipeServerStream pipe)
    {
        SecurityIdentifier? sid = null;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var id = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                sid = id.User;
            });
        }
        catch (Exception ex)
        {
            SystemHelpers.Log($"[ipc] could not identify the client: {ex.Message}");
            return null;
        }
        return sid;
    }

    private async Task ListenLoopAsync()
    {
        var reqBuf = new byte[1024];
        NamedPipeServerStream? next;
        try
        {
            next = CreateSecuredPipe(first: true);
        }
        catch (Exception ex)
        {
            // Another process already owns the name: do not serve CLI commands through its pipe.
            SystemHelpers.Log($"[ipc] {_pipeName} is already in use by another process; CLI commands are disabled ({ex.Message})");
            return;
        }

        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream pipe = next!;
            next = null;
            try
            {
                await using var _ = pipe;
                await pipe.WaitForConnectionAsync(_cts.Token);
                // Open the next instance before serving this client, so the name never lapses.
                next = CreateSecuredPipe(first: false);

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                readCts.CancelAfter(3000);

                int n = await pipe.ReadAsync(reqBuf, 0, reqBuf.Length, readCts.Token);
                if (n > 0)
                {
                    var client = ClientUser(pipe);
                    if (client == null || client != _owner)
                    {
                        SystemHelpers.Log($"[ipc] refused a client running as {client?.Value ?? "an unknown user"}");
                        continue;
                    }
                    string cmd = Utf8NoBom.GetString(reqBuf, 0, n).Trim();
                    if (!string.IsNullOrEmpty(cmd))
                    {
                        string reply = await _handler(cmd);
                        byte[] outBytes = Utf8NoBom.GetBytes(reply + "\n");
                        await pipe.WriteAsync(outBytes, 0, outBytes.Length, _cts.Token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (_cts.IsCancellationRequested) break;
            }
            catch (Exception ex)
            {
                SystemHelpers.Log($"[ipc] error: {ex.Message}");
                await Task.Delay(100);
            }
            finally
            {
                if (next == null && !_cts.IsCancellationRequested)
                {
                    // The previous instance is gone, so the name lapsed: claim it as first instance
                    // again rather than joining a pipe someone else may have created meanwhile.
                    try { next = CreateSecuredPipe(first: true); }
                    catch (Exception ex)
                    {
                        SystemHelpers.Log($"[ipc] could not reopen {_pipeName}: {ex.Message}");
                    }
                }
            }
            if (next == null) break;
        }
        if (next != null) await next.DisposeAsync();
    }

    public static bool IsCliInvocation(string[] args)
    {
        if (args.Length == 0) return false;
        string a = args[0].ToLowerInvariant();
        return a is "--status" or "--bench" or "--compare" or "--role" or "--transport"
                 or "--edge" or "--release" or "--jump" or "--bindings" or "--preset"
                 or "--pixel-edge" or "--mac-portal" or "--legion-portal" or "--pixel-portal" or "--pixel-start"
                 or "--enable" or "--disable" or "--pause" or "--rate" or "--barrier" or "--sensitivity" or "--help";
    }

    public static void AttachParentConsoleIfInteractive()
    {
        if (!Console.IsOutputRedirected)
            AttachConsole(ATTACH_PARENT_PROCESS);
    }

    /// <summary>Sends one command and returns the reply.</summary>
    internal static string SendCommand(string pipeName, string cmd, int connectTimeoutMs)
    {
        // Identification level lets the server check which user is calling (SEC-10) without
        // letting it act as that user.
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        client.Connect(connectTimeoutMs);
        byte[] req = Utf8NoBom.GetBytes(cmd + "\n");
        client.Write(req, 0, req.Length);

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int n;
        while ((n = client.Read(buf, 0, buf.Length)) > 0)
        {
            ms.Write(buf, 0, n);
        }
        return Utf8NoBom.GetString(ms.ToArray());
    }

    public static int RunCli(string[] args)
    {
        AttachParentConsoleIfInteractive();
        string cmd = string.Join(" ", args).TrimStart('-');
        try
        {
            string output = SendCommand(PipeName, cmd, 1500);
            if (Console.IsOutputRedirected)
            {
                using var stdout = Console.OpenStandardOutput();
                byte[] outBytes = Utf8NoBom.GetBytes(output);
                stdout.Write(outBytes, 0, outBytes.Length);
                stdout.Flush();
            }
            else
            {
                Console.Write(output);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{{\"error\":\"WarpKMWin is not running ({ex.Message})\"}}");
            return 1;
        }
    }

    /// <summary>For tests: completes when the server stops listening.</summary>
    internal Task LoopTask => _loopTask;

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            using var wake = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
            wake.Connect(100);
        }
        catch { }
        try { _loopTask.Wait(300); } catch { }
        _cts.Dispose();
    }

    private const int ATTACH_PARENT_PROCESS = -1;
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);
}

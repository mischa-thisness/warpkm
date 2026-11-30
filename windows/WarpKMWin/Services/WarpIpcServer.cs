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
/// </summary>
public sealed class WarpIpcServer : IDisposable
{
    public const string PipeName = "WarpKMWin_IPC_v1";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Func<string, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    public WarpIpcServer(Func<string, Task<string>> handler)
    {
        _handler = handler;
        _loopTask = Task.Run(ListenLoopAsync);
    }

    private static NamedPipeServerStream CreateSecuredPipe()
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            ps);
    }

    private async Task ListenLoopAsync()
    {
        var reqBuf = new byte[1024];
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var pipe = CreateSecuredPipe();

                await pipe.WaitForConnectionAsync(_cts.Token);

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                readCts.CancelAfter(3000);

                int n = await pipe.ReadAsync(reqBuf, 0, reqBuf.Length, readCts.Token);
                if (n > 0)
                {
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
        }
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

    public static int RunCli(string[] args)
    {
        AttachParentConsoleIfInteractive();
        string cmd = string.Join(" ", args).TrimStart('-');
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(1500);
            byte[] req = Utf8NoBom.GetBytes(cmd + "\n");
            client.Write(req, 0, req.Length);

            using var ms = new MemoryStream();
            var buf = new byte[4096];
            int n;
            while ((n = client.Read(buf, 0, buf.Length)) > 0)
            {
                ms.Write(buf, 0, n);
            }
            string output = Utf8NoBom.GetString(ms.ToArray());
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

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            using var wake = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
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

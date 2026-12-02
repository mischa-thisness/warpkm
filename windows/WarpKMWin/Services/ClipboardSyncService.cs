using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;

namespace WarpKMWin.Services;

/// <summary>
/// WKC1 — WarpKM Reliable Real-Time Clipboard Wire Protocol (TCP :48891).
/// Framing (Little-Endian):
///   Push/Ping Header (64 bytes):
///     [0..4]   Magic "WKC1" (0x57 0x4B 0x43 0x31)
///     [4]      Version (1)
///     [5]      MsgType (1=Push, 2=Ack, 3=Ping, 4=Pong)
///     [6]      MimeType (1=text/plain;charset=utf-8, 2=image/png)
///     [7]      Flags (bit0=Authenticated HMAC, bit1=ForceApply)
///     [8..16]  ContentHash (FNV-1a 64-bit over [MimeType] || Payload)
///     [16..20] SenderId (uint32)
///     [20..28] TimestampMs (int64 UTC epoch ms)
///     [28..32] PayloadLen (uint32, <= 16 MiB)
///     [32..64] AuthTag (32-byte HMAC-SHA256 over Header[0..32] || Payload when Authenticated)
///     [64..]   Payload bytes
///   Ack/Pong Frame (20 bytes):
///     [0..4]   Magic "WKC1"
///     [4]      Version (1)
///     [5]      MsgType (2=Ack, 4=Pong)
///     [6]      Status (0=Applied, 1=Duplicate, 2=RejectedAuth, 3=RejectedDisabled, 4=Error)
///     [7]      Reserved (0)
///     [8..16]  Echoed ContentHash
///     [16..20] Echoed PayloadLen
/// </summary>
public static class WkcProto
{
    public static readonly byte[] MagicBytes = { 0x57, 0x4B, 0x43, 0x31 }; // "WKC1"
    public const byte Version = 1;
    public const int DefaultPort = 48891;
    public const int HeaderSize = 64;
    public const int AckSize = 20;

    public const byte MsgPush = 1;
    public const byte MsgAck = 2;
    public const byte MsgPing = 3;
    public const byte MsgPong = 4;

    public const byte MimeTextUtf8 = 1;
    public const byte MimeImagePng = 2;

    public const byte FlagAuthenticated = 0x01;
    public const byte FlagForceApply = 0x02;

    public const byte AckApplied = 0;
    public const byte AckDuplicate = 1;
    public const byte AckRejectedAuth = 2;
    public const byte AckRejectedDisabled = 3;
    public const byte AckError = 4;

    public const int MaxTextBytes = 4 * 1024 * 1024;
    public const int MaxImageBytes = 16 * 1024 * 1024;

    public static ulong ComputeContentHash(byte mimeType, ReadOnlySpan<byte> payload)
    {
        const ulong OffsetBasis = 0xcbf29ce484222325UL;
        const ulong Prime = 0x100000001b3UL;
        ulong h = OffsetBasis;
        h ^= mimeType;
        h *= Prime;
        for (int i = 0; i < payload.Length; i++)
        {
            h ^= payload[i];
            h *= Prime;
        }
        return h;
    }

    public static void ComputeAuthTag(string token, ReadOnlySpan<byte> headerFirst32, ReadOnlySpan<byte> payload, Span<byte> dest32)
    {
        byte[] key = Encoding.UTF8.GetBytes(token);
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(headerFirst32);
        if (!payload.IsEmpty) hmac.AppendData(payload);
        hmac.GetHashAndReset(dest32);
    }

    public static byte[] BuildPushHeader(byte msgType, byte mimeType, byte flags, ulong contentHash, uint senderId, long timestampMs, ReadOnlySpan<byte> payload, string token)
    {
        var hdr = new byte[HeaderSize];
        MagicBytes.CopyTo(hdr, 0);
        hdr[4] = Version;
        hdr[5] = msgType;
        hdr[6] = mimeType;
        bool hasToken = !string.IsNullOrEmpty(token);
        hdr[7] = hasToken ? (byte)(flags | FlagAuthenticated) : (byte)(flags & ~FlagAuthenticated);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(8, 8), contentHash);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), senderId);
        BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(20, 8), timestampMs);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(28, 4), (uint)payload.Length);
        if (hasToken)
        {
            ComputeAuthTag(token, hdr.AsSpan(0, 32), payload, hdr.AsSpan(32, 32));
        }
        return hdr;
    }

    public static byte[] BuildAck(byte msgType, byte status, ulong contentHash, uint payloadLen)
    {
        var ack = new byte[AckSize];
        MagicBytes.CopyTo(ack, 0);
        ack[4] = Version;
        ack[5] = msgType;
        ack[6] = status;
        ack[7] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(ack.AsSpan(8, 8), contentHash);
        BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(16, 4), payloadLen);
        return ack;
    }

    public static string AckStatusName(byte status) => status switch
    {
        AckApplied => "applied",
        AckDuplicate => "duplicate",
        AckRejectedAuth => "rejected_auth",
        AckRejectedDisabled => "rejected_disabled",
        _ => "error"
    };
}

public sealed record ClipPushResult(
    bool Ok,
    string PeerKey,
    string PeerName,
    string Ip,
    string Transport,
    string AckStatus,
    int Bytes,
    double ElapsedMs,
    string? Error = null);

public sealed class ClipboardSyncService : IDisposable
{
    private readonly UdpEngine _udp;
    private readonly uint _senderId;
    private readonly object _cfgLock = new();
    private readonly object _stateLock = new();

    private WarpConfig _cfg = new();
    private int _port = WkcProto.DefaultPort;
    private string _token = "";
    private bool _enabled = true;

    // TCP listener
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private volatile bool _isListening;

    // Win32 STA clipboard watcher
    private Thread? _watcherThread;
    private IntPtr _watcherHwnd;
    private uint _watcherThreadId;
    private WndProcDelegate? _wndProcDelegate;
    private uint _cfPng;
    private System.Threading.Timer? _debounceTimer;
    private readonly ConcurrentQueue<Action> _staQueue = new();

    // Sync / loop prevention state
    private ulong _lastLocalHash;
    private byte _lastLocalMime;
    private byte[] _lastLocalBytes = Array.Empty<byte>();
    private uint _lastProcessedSeqNum;
    private ulong _lastAppliedRemoteHash;
    private DateTime _lastAppliedRemoteUtc = DateTime.MinValue;
    private long _suppressWatchUntilTicks;

    // Per-peer ACK tracking (NEVER poisoned before real ACK!)
    private readonly ConcurrentDictionary<string, ulong> _lastAckedHashByPeer = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastWkc1ActivityByPeer = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastGoodIpByPeer = new(StringComparer.OrdinalIgnoreCase);

    public bool IsListening => _isListening;
    public int BoundPort => _port;

    public ClipboardSyncService(UdpEngine udp)
    {
        _udp = udp;
        _senderId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    }

    public void UpdateConfig(WarpConfig cfg)
    {
        bool needRestartListener = false;
        lock (_cfgLock)
        {
            int newPort = cfg.ClipboardPort is > 0 and <= 65535 ? cfg.ClipboardPort : WkcProto.DefaultPort;
            needRestartListener = _isListening && newPort != _port;
            _cfg = cfg;
            _port = newPort;
            _token = (cfg.ClipboardToken ?? "").Trim();
            _enabled = cfg.Enabled && cfg.ClipboardSync;
        }
        if (needRestartListener)
        {
            StopListener();
            StartListener();
        }
    }

    public void Start(WarpConfig cfg)
    {
        UpdateConfig(cfg);
        StartListener();
        StartClipboardWatcher();
    }

    public void Stop()
    {
        StopClipboardWatcher();
        StopListener();
    }

    public bool HasRecentWkc1Peer(RemoteTarget target, int withinSeconds = 180)
    {
        string key = target == RemoteTarget.Pixel ? "pixel" : "mac";
        if (_lastWkc1ActivityByPeer.TryGetValue(key, out var ts))
        {
            return (DateTime.UtcNow - ts).TotalSeconds <= withinSeconds;
        }
        return false;
    }

    public bool MatchesCurrentOrPrefixText(string candidateText)
    {
        if (string.IsNullOrEmpty(candidateText)) return true;
        lock (_stateLock)
        {
            if (_lastLocalMime == WkcProto.MimeTextUtf8 && _lastLocalBytes.Length > 0)
            {
                string cur = Encoding.UTF8.GetString(_lastLocalBytes);
                if (string.Equals(cur, candidateText, StringComparison.Ordinal)) return true;
                if (cur.Length > candidateText.Length && cur.StartsWith(candidateText, StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Called on screen-edge ENTER/LEAVE as a safety net in case a peer was asleep/offline
    /// when the copy originally occurred. Only sends if not already ACKed by that peer!
    /// </summary>
    public void EnsureSyncedOnCrossAsync(RemoteTarget target)
    {
        bool enabled;
        lock (_cfgLock) enabled = _enabled;
        if (!enabled) return;

        ThreadPool.QueueUserWorkItem(async _ =>
        {
            try
            {
                var snap = ReadLocalClipboardSnapshot();
                if (snap == null) return;

                string peerKey = target == RemoteTarget.Pixel ? "pixel" : "mac";
                if (_lastAckedHashByPeer.TryGetValue(peerKey, out ulong acked) && acked == snap.Value.Hash)
                    return;

                var res = await PushPayloadToTargetAsync(target, snap.Value.Mime, snap.Value.Bytes, snap.Value.Hash, force: false).ConfigureAwait(false);
                if (!res.Ok && snap.Value.Mime == WkcProto.MimeTextUtf8)
                {
                    // Legacy fallback (3x redundant UDP for peers not yet running WKC1 :48891)
                    string txt = Encoding.UTF8.GetString(snap.Value.Bytes);
                    SendLegacyUdpRedundant(txt, target);
                }
            }
            catch { }
        });
    }

    public async Task<ClipPushResult> PushTextToPeerAsync(string peerQuery, string text, bool setLocal = false, bool force = true)
    {
        if (string.IsNullOrEmpty(text))
            return new ClipPushResult(false, peerQuery, peerQuery, "", "none", "error", 0, 0, "empty_clipboard_text");

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length > WkcProto.MaxTextBytes)
            return new ClipPushResult(false, peerQuery, peerQuery, "", "none", "error", utf8.Length, 0, "payload_too_large");

        ulong hash = WkcProto.ComputeContentHash(WkcProto.MimeTextUtf8, utf8);
        if (setLocal)
        {
            ApplyRemoteClipboardLocal(WkcProto.MimeTextUtf8, utf8, hash, sourcePeerKey: null);
        }

        WarpConfig cfg;
        lock (_cfgLock) cfg = _cfg;

        string q = (peerQuery ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q) || q is "mac" or "primary" or "macbook" || q == cfg.PrimaryPeerName.ToLowerInvariant())
        {
            var res = await PushPayloadToTargetAsync(RemoteTarget.Mac, WkcProto.MimeTextUtf8, utf8, hash, force).ConfigureAwait(false);
            if (!res.Ok)
            {
                SendLegacyUdpRedundant(text, RemoteTarget.Mac);
            }
            return res;
        }
        if (q is "pixel" or "android" or "phone" || q == cfg.PixelPeerName.ToLowerInvariant())
        {
            var res = await PushPayloadToTargetAsync(RemoteTarget.Pixel, WkcProto.MimeTextUtf8, utf8, hash, force).ConfigureAwait(false);
            if (!res.Ok)
            {
                SendLegacyUdpRedundant(text, RemoteTarget.Pixel);
            }
            return res;
        }
        foreach (var ep in cfg.ExtraPeers)
        {
            if (q == (ep.Id ?? "").ToLowerInvariant() || q == (ep.Name ?? "").ToLowerInvariant())
            {
                var routes = BuildExtraRoutes(ep);
                string peerKey = !string.IsNullOrWhiteSpace(ep.Id) ? ep.Id : (ep.Name ?? "extra");
                string peerName = !string.IsNullOrWhiteSpace(ep.Name) ? ep.Name : peerKey;
                return await PushPayloadViaRoutesAsync(peerKey, peerName, routes, WkcProto.MimeTextUtf8, utf8, hash, force).ConfigureAwait(false);
            }
        }
        return new ClipPushResult(false, peerQuery ?? "", peerQuery ?? "", "", "none", "error", utf8.Length, 0, "unknown_peer");
    }

    public async Task<List<ClipPushResult>> SyncTextAllAsync(string text, bool setLocal = false, bool force = true)
    {
        var results = new List<ClipPushResult>();
        if (string.IsNullOrEmpty(text)) return results;

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length > WkcProto.MaxTextBytes) return results;

        ulong hash = WkcProto.ComputeContentHash(WkcProto.MimeTextUtf8, utf8);
        if (setLocal)
        {
            ApplyRemoteClipboardLocal(WkcProto.MimeTextUtf8, utf8, hash, sourcePeerKey: null);
        }

        WarpConfig cfg;
        lock (_cfgLock) cfg = _cfg;

        var tasks = new List<Task<ClipPushResult>>
        {
            PushPayloadToTargetAsync(RemoteTarget.Mac, WkcProto.MimeTextUtf8, utf8, hash, force)
        };
        if (cfg.PixelEnabled)
        {
            tasks.Add(PushPayloadToTargetAsync(RemoteTarget.Pixel, WkcProto.MimeTextUtf8, utf8, hash, force));
        }
        foreach (var ep in cfg.ExtraPeers)
        {
            if (!ep.Enabled) continue;
            var routes = BuildExtraRoutes(ep);
            if (routes.Count > 0)
            {
                string key = string.IsNullOrWhiteSpace(ep.Id) ? ep.Name : ep.Id;
                tasks.Add(PushPayloadViaRoutesAsync(key, string.IsNullOrWhiteSpace(ep.Name) ? key : ep.Name, routes, WkcProto.MimeTextUtf8, utf8, hash, force));
            }
        }

        var done = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var r in done)
        {
            if (!r.Ok)
            {
                if (r.PeerKey == "mac") SendLegacyUdpRedundant(text, RemoteTarget.Mac);
                else if (r.PeerKey == "pixel") SendLegacyUdpRedundant(text, RemoteTarget.Pixel);
            }
            results.Add(r);
        }
        return results;
    }

    private void SendLegacyUdpRedundant(string text, RemoteTarget target)
    {
        if (string.IsNullOrEmpty(text)) return;
        _udp.SendClipboardText(text, target);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(2);
            _udp.SendClipboardText(text, target);
            Thread.Sleep(5);
            _udp.SendClipboardText(text, target);
        });
    }

    // MARK: - TCP Server (WKC1 Listener)

    private void StartListener()
    {
        if (_isListening) return;
        int port;
        lock (_cfgLock) port = _port;

        try
        {
            _cts = new CancellationTokenSource();
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start(16);
            _listener = listener;
            _isListening = true;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            SystemHelpers.Log($"[clip] WKC1 TCP server listening on 0.0.0.0:{port}");
        }
        catch (Exception ex)
        {
            _isListening = false;
            SystemHelpers.Log($"[clip] WKC1 TCP bind failed on port {port}: {ex.Message}");
        }
    }

    private void StopListener()
    {
        _isListening = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch
            {
                client?.Dispose();
                if (!ct.IsCancellationRequested) await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";

                WarpConfig cfg;
                string token;
                bool enabled;
                lock (_cfgLock)
                {
                    cfg = _cfg;
                    token = _token;
                    enabled = _enabled;
                }

                // If no shared token is configured, enforce strict configured peer IP allowlist immediately.
                if (string.IsNullOrEmpty(token) && !IsConfiguredPeerIp(cfg, remoteIp))
                {
                    SystemHelpers.Log($"[clip] RX rejected unknown IP {remoteIp} (no ClipboardToken configured)");
                    return;
                }

                using var stream = client.GetStream();
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(10));

                var hdr = new byte[WkcProto.HeaderSize];
                if (!await ReadExactAsync(stream, hdr, readCts.Token).ConfigureAwait(false))
                    return;

                if (hdr[0] != WkcProto.MagicBytes[0] || hdr[1] != WkcProto.MagicBytes[1] ||
                    hdr[2] != WkcProto.MagicBytes[2] || hdr[3] != WkcProto.MagicBytes[3] ||
                    hdr[4] != WkcProto.Version)
                {
                    return;
                }

                byte msgType = hdr[5];
                byte mimeType = hdr[6];
                byte flags = hdr[7];
                ulong contentHash = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(8, 8));
                uint senderId = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(16, 4));
                uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(28, 4));

                int maxAllowed = mimeType == WkcProto.MimeImagePng ? WkcProto.MaxImageBytes : WkcProto.MaxTextBytes;
                if (payloadLen > (uint)maxAllowed)
                {
                    var errAck = WkcProto.BuildAck(WkcProto.MsgAck, WkcProto.AckError, contentHash, payloadLen);
                    await stream.WriteAsync(errAck, readCts.Token).ConfigureAwait(false);
                    return;
                }

                byte[] payload = payloadLen > 0 ? new byte[payloadLen] : Array.Empty<byte>();
                if (payloadLen > 0)
                {
                    if (!await ReadExactAsync(stream, payload, readCts.Token).ConfigureAwait(false))
                        return;
                }

                // Verify HMAC-SHA256 when ClipboardToken is configured
                if (!string.IsNullOrEmpty(token))
                {
                    if (!VerifyAuthTag(token, hdr, payload, flags))
                    {
                        SystemHelpers.Log($"[clip] RX auth failed from {remoteIp}");
                        var rej = WkcProto.BuildAck(msgType == WkcProto.MsgPing ? WkcProto.MsgPong : WkcProto.MsgAck, WkcProto.AckRejectedAuth, contentHash, payloadLen);
                        await stream.WriteAsync(rej, readCts.Token).ConfigureAwait(false);
                        return;
                    }
                }

                string? peerKey = ResolvePeerKeyByIp(cfg, remoteIp);
                if (!string.IsNullOrEmpty(peerKey))
                {
                    _lastWkc1ActivityByPeer[peerKey] = DateTime.UtcNow;
                }

                if (msgType == WkcProto.MsgPing)
                {
                    var pong = WkcProto.BuildAck(WkcProto.MsgPong, WkcProto.AckApplied, contentHash, 0);
                    await stream.WriteAsync(pong, readCts.Token).ConfigureAwait(false);
                    return;
                }

                if (msgType != WkcProto.MsgPush) return;

                if (!enabled)
                {
                    var disAck = WkcProto.BuildAck(WkcProto.MsgAck, WkcProto.AckRejectedDisabled, contentHash, payloadLen);
                    await stream.WriteAsync(disAck, readCts.Token).ConfigureAwait(false);
                    return;
                }

                if (senderId == _senderId || payload.Length == 0)
                {
                    var dupAck = WkcProto.BuildAck(WkcProto.MsgAck, WkcProto.AckDuplicate, contentHash, payloadLen);
                    await stream.WriteAsync(dupAck, readCts.Token).ConfigureAwait(false);
                    return;
                }

                ulong computedHash = WkcProto.ComputeContentHash(mimeType, payload);
                if (contentHash != 0 && computedHash != contentHash)
                {
                    var errAck = WkcProto.BuildAck(WkcProto.MsgAck, WkcProto.AckError, computedHash, payloadLen);
                    await stream.WriteAsync(errAck, readCts.Token).ConfigureAwait(false);
                    return;
                }
                contentHash = computedHash;

                bool force = (flags & WkcProto.FlagForceApply) != 0;
                bool isDup;
                lock (_stateLock)
                {
                    isDup = !force && _lastLocalHash == contentHash && _lastLocalMime == mimeType;
                }

                if (!string.IsNullOrEmpty(peerKey))
                {
                    _lastAckedHashByPeer[peerKey] = contentHash;
                }

                byte ackStatus;
                if (isDup)
                {
                    ackStatus = WkcProto.AckDuplicate;
                }
                else
                {
                    bool ok = ApplyRemoteClipboardLocal(mimeType, payload, contentHash, peerKey);
                    ackStatus = ok ? WkcProto.AckApplied : WkcProto.AckError;
                    string mimeLabel = mimeType == WkcProto.MimeImagePng ? "image/png" : "text/utf8";
                    SystemHelpers.Log($"[clip] RX {mimeLabel} {payload.Length}B from {remoteIp} ({peerKey ?? "peer"}) -> {WkcProto.AckStatusName(ackStatus)}");
                }

                var ack = WkcProto.BuildAck(WkcProto.MsgAck, ackStatus, contentHash, payloadLen);
                await stream.WriteAsync(ack, readCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static bool VerifyAuthTag(string token, byte[] hdr, byte[] payload, byte flags)
    {
        if ((flags & WkcProto.FlagAuthenticated) == 0 || hdr.Length < WkcProto.HeaderSize)
            return false;
        Span<byte> expected = stackalloc byte[32];
        WkcProto.ComputeAuthTag(token, hdr.AsSpan(0, 32), payload, expected);
        return CryptographicOperations.FixedTimeEquals(expected, hdr.AsSpan(32, 32));
    }

    private static bool IsConfiguredPeerIp(WarpConfig cfg, string ip)
    {
        if (string.IsNullOrEmpty(ip)) return false;
        if (ip == "127.0.0.1") return true;
        if (IpEquals(ip, cfg.Usb4PeerIp) || IpEquals(ip, cfg.LanPeerIp) || IpEquals(ip, cfg.TailscalePeerIp)) return true;
        if (IpEquals(ip, cfg.PixelLanIp) || IpEquals(ip, cfg.PixelTailscaleIp)) return true;
        foreach (var ep in cfg.ExtraPeers)
        {
            if (IpEquals(ip, ep.Usb4Ip) || IpEquals(ip, ep.LanIp) || IpEquals(ip, ep.TailscaleIp)) return true;
        }
        return false;
    }

    private static string? ResolvePeerKeyByIp(WarpConfig cfg, string ip)
    {
        if (IpEquals(ip, cfg.Usb4PeerIp) || IpEquals(ip, cfg.LanPeerIp) || IpEquals(ip, cfg.TailscalePeerIp)) return "mac";
        if (IpEquals(ip, cfg.PixelLanIp) || IpEquals(ip, cfg.PixelTailscaleIp)) return "pixel";
        foreach (var ep in cfg.ExtraPeers)
        {
            if (IpEquals(ip, ep.Usb4Ip) || IpEquals(ip, ep.LanIp) || IpEquals(ip, ep.TailscaleIp))
                return string.IsNullOrWhiteSpace(ep.Id) ? ep.Name : ep.Id;
        }
        return null;
    }

    private static bool IpEquals(string a, string? b) =>
        !string.IsNullOrWhiteSpace(b) && string.Equals(a, b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    // MARK: - Multi-Route TCP Client Push

    private List<(string Transport, string Ip, int Port)> BuildTargetRoutes(RemoteTarget target)
    {
        WarpConfig cfg;
        int port;
        lock (_cfgLock)
        {
            cfg = _cfg;
            port = _port;
        }

        var routes = new List<(string Transport, string Ip, int Port)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRoute(string transport, string? ip)
        {
            string trimmed = (ip ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                routes.Add((transport, trimmed, port));
        }

        var activeTag = _udp.GetActiveTag(target);
        if (target == RemoteTarget.Pixel)
        {
            if (activeTag == TransportTag.Tailscale)
            {
                AddRoute("tailscale", cfg.PixelTailscaleIp);
                AddRoute("lan", cfg.PixelLanIp);
            }
            else
            {
                AddRoute("lan", cfg.PixelLanIp);
                AddRoute("tailscale", cfg.PixelTailscaleIp);
            }
        }
        else
        {
            if (activeTag == TransportTag.Usb4) AddRoute("usb4", cfg.Usb4PeerIp);
            else if (activeTag == TransportTag.Lan) AddRoute("lan", cfg.LanPeerIp);
            else if (activeTag == TransportTag.Tailscale) AddRoute("tailscale", cfg.TailscalePeerIp);

            AddRoute("usb4", cfg.Usb4PeerIp);
            AddRoute("lan", cfg.LanPeerIp);
            AddRoute("tailscale", cfg.TailscalePeerIp);
        }

        return routes;
    }

    private List<(string Transport, string Ip, int Port)> BuildExtraRoutes(ExtraPeerConfig ep)
    {
        int port;
        lock (_cfgLock) port = _port;
        var routes = new List<(string Transport, string Ip, int Port)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRoute(string t, string? ip)
        {
            string trimmed = (ip ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                routes.Add((t, trimmed, port));
        }
        AddRoute("usb4", ep.Usb4Ip);
        AddRoute("lan", ep.LanIp);
        AddRoute("tailscale", ep.TailscaleIp);
        return routes;
    }

    private Task<ClipPushResult> PushPayloadToTargetAsync(RemoteTarget target, byte mimeType, byte[] payload, ulong contentHash, bool force)
    {
        WarpConfig cfg;
        lock (_cfgLock) cfg = _cfg;
        string peerKey = target == RemoteTarget.Pixel ? "pixel" : "mac";
        string peerName = target == RemoteTarget.Pixel ? cfg.PixelPeerName : cfg.PrimaryPeerName;
        var routes = BuildTargetRoutes(target);
        return PushPayloadViaRoutesAsync(peerKey, peerName, routes, mimeType, payload, contentHash, force);
    }

    private async Task<ClipPushResult> PushPayloadViaRoutesAsync(
        string peerKey,
        string peerName,
        List<(string Transport, string Ip, int Port)> routes,
        byte mimeType,
        byte[] payload,
        ulong contentHash,
        bool force)
    {
        if (routes.Count == 0)
            return new ClipPushResult(false, peerKey, peerName, "", "none", "error", payload.Length, 0, "no_routes");

        string token;
        lock (_cfgLock) token = _token;

        byte flags = force ? WkcProto.FlagForceApply : (byte)0;
        long tsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        byte[] hdr = WkcProto.BuildPushHeader(WkcProto.MsgPush, mimeType, flags, contentHash, _senderId, tsMs, payload, token);

        var orderedRoutes = routes;
        if (_lastGoodIpByPeer.TryGetValue(peerKey, out var goodIp))
        {
            int idx = routes.FindIndex(r => string.Equals(r.Ip, goodIp, StringComparison.OrdinalIgnoreCase));
            if (idx > 0)
            {
                orderedRoutes = new List<(string Transport, string Ip, int Port)>(routes.Count) { routes[idx] };
                for (int i = 0; i < routes.Count; i++) if (i != idx) orderedRoutes.Add(routes[i]);
            }
        }

        string lastErr = "unreachable";
        foreach (var (transport, ip, port) in orderedRoutes)
        {
            var sw = Stopwatch.StartNew();
            int connectTimeoutMs = transport == "tailscale" ? 1300 : 500;
            int ioTimeoutMs = payload.Length > 262_144 ? 8000 : 3000;
            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork);
                tcp.NoDelay = true;
                using var connCts = new CancellationTokenSource(connectTimeoutMs);
                await tcp.ConnectAsync(ip, port, connCts.Token).ConfigureAwait(false);

                using var ioCts = new CancellationTokenSource(ioTimeoutMs);
                using var stream = tcp.GetStream();
                await stream.WriteAsync(hdr, ioCts.Token).ConfigureAwait(false);
                if (payload.Length > 0)
                    await stream.WriteAsync(payload, ioCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(ioCts.Token).ConfigureAwait(false);

                var ack = new byte[WkcProto.AckSize];
                if (!await ReadExactAsync(stream, ack, ioCts.Token).ConfigureAwait(false))
                {
                    lastErr = "eof_waiting_ack";
                    continue;
                }
                if (ack[0] != WkcProto.MagicBytes[0] || ack[1] != WkcProto.MagicBytes[1] ||
                    ack[2] != WkcProto.MagicBytes[2] || ack[3] != WkcProto.MagicBytes[3] ||
                    ack[5] != WkcProto.MsgAck)
                {
                    lastErr = "invalid_ack";
                    continue;
                }

                sw.Stop();
                byte status = ack[6];
                string statusName = WkcProto.AckStatusName(status);
                _lastWkc1ActivityByPeer[peerKey] = DateTime.UtcNow;

                if (status == WkcProto.AckApplied || status == WkcProto.AckDuplicate)
                {
                    _lastAckedHashByPeer[peerKey] = contentHash;
                    _lastGoodIpByPeer[peerKey] = ip;
                    string mimeLabel = mimeType == WkcProto.MimeImagePng ? "image/png" : "text/utf8";
                    SystemHelpers.Log($"[clip] TX {mimeLabel} {payload.Length}B -> {peerName} ({transport}:{ip}) ACK={statusName} ({sw.Elapsed.TotalMilliseconds:F1}ms)");
                    return new ClipPushResult(true, peerKey, peerName, ip, transport, statusName, payload.Length, Math.Round(sw.Elapsed.TotalMilliseconds, 1));
                }

                lastErr = statusName;
                if (status == WkcProto.AckRejectedAuth || status == WkcProto.AckRejectedDisabled)
                {
                    SystemHelpers.Log($"[clip] TX -> {peerName} ({ip}) rejected: {statusName}");
                    return new ClipPushResult(false, peerKey, peerName, ip, transport, statusName, payload.Length, Math.Round(sw.Elapsed.TotalMilliseconds, 1), statusName);
                }
            }
            catch (Exception ex)
            {
                lastErr = ex.GetType().Name;
            }
        }

        return new ClipPushResult(false, peerKey, peerName, routes[0].Ip, routes[0].Transport, "error", payload.Length, 0, lastErr);
    }

    // MARK: - Live Windows Clipboard Watcher (WM_CLIPBOARDUPDATE on dedicated STA thread)

    private void StartClipboardWatcher()
    {
        if (_watcherThread != null) return;
        _watcherThread = new Thread(WatcherThreadMain)
        {
            IsBackground = true,
            Name = "WarpKM-ClipWatcher"
        };
        _watcherThread.SetApartmentState(ApartmentState.STA);
        _watcherThread.Start();
    }

    private void StopClipboardWatcher()
    {
        try { _debounceTimer?.Dispose(); } catch { }
        _debounceTimer = null;

        uint tid = _watcherThreadId;
        if (tid != 0)
        {
            PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        try { _watcherThread?.Join(800); } catch { }
        _watcherThread = null;
        _watcherThreadId = 0;
        _watcherHwnd = IntPtr.Zero;
    }

    private void WatcherThreadMain()
    {
        _watcherThreadId = GetCurrentThreadId();
        _cfPng = RegisterClipboardFormatW("PNG");
        _wndProcDelegate = WatcherWndProc;
        const string className = "WarpKM_ClipWatcher_v1";
        IntPtr hInst = GetModuleHandleW(null);
        bool classReg = false;
        bool listenerAdded = false;

        try
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = hInst,
                lpszClassName = className
            };
            classReg = RegisterClassExW(ref wc) != 0;
            if (classReg)
            {
                _watcherHwnd = CreateWindowExW(0, className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
                if (_watcherHwnd != IntPtr.Zero)
                {
                    listenerAdded = AddClipboardFormatListener(_watcherHwnd);
                    _lastProcessedSeqNum = GetClipboardSequenceNumber();
                    // Seed current clipboard hash quietly without broadcasting on startup
                    var initSnap = ReadClipboardOnStaThread();
                    if (initSnap != null)
                    {
                        lock (_stateLock)
                        {
                            _lastLocalMime = initSnap.Value.Mime;
                            _lastLocalBytes = initSnap.Value.Bytes;
                            _lastLocalHash = initSnap.Value.Hash;
                        }
                    }
                    SystemHelpers.Log($"[clip] Win32 WM_CLIPBOARDUPDATE listener active={listenerAdded}");
                }
            }

            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero && msg.message == WM_WARPKM_STA_RUN)
                {
                    DrainStaQueue();
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            SystemHelpers.Log($"[clip] Watcher thread error: {ex.Message}");
        }
        finally
        {
            if (listenerAdded && _watcherHwnd != IntPtr.Zero)
                RemoveClipboardFormatListener(_watcherHwnd);
            if (_watcherHwnd != IntPtr.Zero)
            {
                DestroyWindow(_watcherHwnd);
                _watcherHwnd = IntPtr.Zero;
            }
            if (classReg) UnregisterClassW(className, hInst);
            _watcherThreadId = 0;
        }
    }

    private IntPtr WatcherWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            if (Environment.TickCount64 >= Volatile.Read(ref _suppressWatchUntilTicks))
            {
                ScheduleClipboardDebounce();
            }
            return IntPtr.Zero;
        }
        if (msg == WM_WARPKM_STA_RUN)
        {
            DrainStaQueue();
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ScheduleClipboardDebounce()
    {
        if (_debounceTimer == null)
        {
            _debounceTimer = new System.Threading.Timer(_ => OnLocalClipboardDebounced(), null, 45, Timeout.Infinite);
        }
        else
        {
            try { _debounceTimer.Change(45, Timeout.Infinite); } catch { }
        }
    }

    private void OnLocalClipboardDebounced()
    {
        bool enabled;
        lock (_cfgLock) enabled = _enabled;
        if (!enabled) return;
        if (Environment.TickCount64 < Volatile.Read(ref _suppressWatchUntilTicks)) return;

        var snap = ReadLocalClipboardSnapshot();
        if (snap == null) return;

        var (mime, bytes, hash) = snap.Value;

        lock (_stateLock)
        {
            if (hash == _lastAppliedRemoteHash && (DateTime.UtcNow - _lastAppliedRemoteUtc).TotalSeconds < 4.0)
            {
                _lastLocalMime = mime;
                _lastLocalBytes = bytes;
                _lastLocalHash = hash;
                return;
            }
            if (hash == _lastLocalHash && mime == _lastLocalMime)
                return;

            _lastLocalMime = mime;
            _lastLocalBytes = bytes;
            _lastLocalHash = hash;
        }

        BroadcastLocalClipboardAsync(mime, bytes, hash);
    }

    private void BroadcastLocalClipboardAsync(byte mimeType, byte[] bytes, ulong hash)
    {
        WarpConfig cfg;
        lock (_cfgLock) cfg = _cfg;

        var targets = new List<(string Key, Func<Task<ClipPushResult>> PushFn, RemoteTarget? UdpFallback)>();
        targets.Add(("mac", () => PushPayloadToTargetAsync(RemoteTarget.Mac, mimeType, bytes, hash, force: false), RemoteTarget.Mac));
        if (cfg.PixelEnabled)
        {
            // Pixel Android clipboard sync currently handles UTF-8 text reliably
            if (mimeType == WkcProto.MimeTextUtf8)
            {
                targets.Add(("pixel", () => PushPayloadToTargetAsync(RemoteTarget.Pixel, mimeType, bytes, hash, force: false), RemoteTarget.Pixel));
            }
        }
        foreach (var ep in cfg.ExtraPeers)
        {
            if (!ep.Enabled) continue;
            var routes = BuildExtraRoutes(ep);
            if (routes.Count > 0)
            {
                string key = string.IsNullOrWhiteSpace(ep.Id) ? ep.Name : ep.Id;
                string name = string.IsNullOrWhiteSpace(ep.Name) ? key : ep.Name;
                targets.Add((key, () => PushPayloadViaRoutesAsync(key, name, routes, mimeType, bytes, hash, force: false), null));
            }
        }

        foreach (var (key, pushFn, udpFallback) in targets)
        {
            _ = Task.Run(async () =>
            {
                var res = await pushFn().ConfigureAwait(false);
                if (!res.Ok && res.AckStatus != "rejected_auth" && res.AckStatus != "rejected_disabled")
                {
                    // One clean retry after 650ms if clipboard hasn't changed since
                    await Task.Delay(650).ConfigureAwait(false);
                    bool stillSame;
                    lock (_stateLock) stillSame = _lastLocalHash == hash;
                    if (stillSame && (!_lastAckedHashByPeer.TryGetValue(key, out ulong acked) || acked != hash))
                    {
                        res = await pushFn().ConfigureAwait(false);
                    }
                }
                if (!res.Ok && udpFallback.HasValue && mimeType == WkcProto.MimeTextUtf8)
                {
                    // Backwards-compatible legacy UDP fallback (3x redundant) for peers without WKC1
                    SendLegacyUdpRedundant(Encoding.UTF8.GetString(bytes), udpFallback.Value);
                }
            });
        }
    }

    private void DrainStaQueue()
    {
        while (_staQueue.TryDequeue(out var act))
        {
            try { act(); } catch { }
        }
    }

    private T? RunOnStaThread<T>(Func<T?> func, int timeoutMs = 2000) where T : struct
    {
        if (GetCurrentThreadId() == _watcherThreadId && _watcherThreadId != 0)
        {
            return func();
        }
        if (_watcherHwnd == IntPtr.Zero && _watcherThreadId == 0)
        {
            return null;
        }
        T? result = null;
        using var done = new ManualResetEventSlim(false);
        _staQueue.Enqueue(() =>
        {
            try { result = func(); }
            finally { done.Set(); }
        });
        if (_watcherHwnd != IntPtr.Zero)
            PostMessageW(_watcherHwnd, WM_WARPKM_STA_RUN, IntPtr.Zero, IntPtr.Zero);
        else
            PostThreadMessageW(_watcherThreadId, WM_WARPKM_STA_RUN, IntPtr.Zero, IntPtr.Zero);
        done.Wait(timeoutMs);
        return result;
    }

    private (byte Mime, byte[] Bytes, ulong Hash)? ReadLocalClipboardSnapshot()
    {
        return RunOnStaThread<(byte Mime, byte[] Bytes, ulong Hash)>(ReadClipboardOnStaThread, timeoutMs: 1500);
    }

    private (byte Mime, byte[] Bytes, ulong Hash)? ReadClipboardOnStaThread()
    {
        // Prefer plain UTF-8 text whenever present (avoids turning Excel/HTML cells into PNGs)
        if (IsClipboardFormatAvailable(CF_UNICODETEXT))
        {
            string txt = ReadWin32UnicodeText();
            if (!string.IsNullOrEmpty(txt))
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(txt);
                if (utf8.Length > 0 && utf8.Length <= WkcProto.MaxTextBytes)
                {
                    _lastProcessedSeqNum = GetClipboardSequenceNumber();
                    return (WkcProto.MimeTextUtf8, utf8, WkcProto.ComputeContentHash(WkcProto.MimeTextUtf8, utf8));
                }
            }
        }

        // Otherwise check PNG / DIB image (e.g. Win+Shift+S screenshots or Copy Image)
        if (_cfPng != 0 && IsClipboardFormatAvailable(_cfPng))
        {
            byte[]? png = ReadWin32RawFormat(_cfPng, WkcProto.MaxImageBytes);
            if (png is { Length: > 8 })
            {
                _lastProcessedSeqNum = GetClipboardSequenceNumber();
                return (WkcProto.MimeImagePng, png, WkcProto.ComputeContentHash(WkcProto.MimeImagePng, png));
            }
        }

        if (IsClipboardFormatAvailable(CF_DIB) || IsClipboardFormatAvailable(CF_DIBV5))
        {
            try
            {
                var img = System.Windows.Clipboard.GetImage();
                if (img != null)
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(img));
                    using var ms = new MemoryStream();
                    enc.Save(ms);
                    if (ms.Length > 8 && ms.Length <= WkcProto.MaxImageBytes)
                    {
                        byte[] png = ms.ToArray();
                        _lastProcessedSeqNum = GetClipboardSequenceNumber();
                        return (WkcProto.MimeImagePng, png, WkcProto.ComputeContentHash(WkcProto.MimeImagePng, png));
                    }
                }
            }
            catch { }
        }

        return null;
    }

    private bool ApplyRemoteClipboardLocal(byte mimeType, byte[] payload, ulong contentHash, string? sourcePeerKey)
    {
        lock (_stateLock)
        {
            _lastAppliedRemoteHash = contentHash;
            _lastAppliedRemoteUtc = DateTime.UtcNow;
            _lastLocalMime = mimeType;
            _lastLocalBytes = payload;
            _lastLocalHash = contentHash;
        }
        Volatile.Write(ref _suppressWatchUntilTicks, Environment.TickCount64 + 800);

        bool ok;
        if (mimeType == WkcProto.MimeTextUtf8)
        {
            string txt = Encoding.UTF8.GetString(payload);
            ok = WriteWin32UnicodeText(txt);
        }
        else if (mimeType == WkcProto.MimeImagePng)
        {
            var r = RunOnStaThread<bool>(() => WritePngOnStaThread(payload), timeoutMs: 3000);
            ok = r == true;
        }
        else
        {
            return false;
        }

        _lastProcessedSeqNum = GetClipboardSequenceNumber();
        Volatile.Write(ref _suppressWatchUntilTicks, Environment.TickCount64 + 450);

        if (ok && !string.IsNullOrEmpty(sourcePeerKey))
        {
            _lastAckedHashByPeer[sourcePeerKey] = contentHash;
        }
        return ok;
    }

    private bool WritePngOnStaThread(byte[] pngBytes)
    {
        try
        {
            using var decodeStream = new MemoryStream(pngBytes, writable: false);
            var decoder = new PngBitmapDecoder(decodeStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame == null) return false;
            frame.Freeze();

            var dataObj = new System.Windows.DataObject();
            dataObj.SetData("PNG", new MemoryStream(pngBytes, writable: false), autoConvert: false);
            dataObj.SetImage(frame);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(dataObj, copy: true);
                    return true;
                }
                catch (COMException)
                {
                    Thread.Sleep(20);
                }
            }
        }
        catch { }
        return false;
    }

    public static bool TryOpenClipboardRobust()
    {
        for (int i = 0; i < 15; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    public static string ReadWin32UnicodeText()
    {
        if (!TryOpenClipboardRobust()) return "";
        try
        {
            IntPtr hMem = GetClipboardData(CF_UNICODETEXT);
            if (hMem == IntPtr.Zero) return "";
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringUni(ptr) ?? ""; }
            finally { GlobalUnlock(hMem); }
        }
        finally { CloseClipboard(); }
    }

    public static bool WriteWin32UnicodeText(string text)
    {
        if (!TryOpenClipboardRobust()) return false;
        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hMem == IntPtr.Zero) return false;
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * 2, 0);
            }
            finally { GlobalUnlock(hMem); }
            if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            return true;
        }
        finally { CloseClipboard(); }
    }

    private static byte[]? ReadWin32RawFormat(uint format, int maxBytes)
    {
        if (!TryOpenClipboardRobust()) return null;
        try
        {
            IntPtr hMem = GetClipboardData(format);
            if (hMem == IntPtr.Zero) return null;
            ulong sz = GlobalSize(hMem).ToUInt64();
            if (sz == 0 || sz > (ulong)maxBytes) return null;
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                var buf = new byte[(int)sz];
                Marshal.Copy(ptr, buf, 0, (int)sz);
                return buf;
            }
            finally { GlobalUnlock(hMem); }
        }
        finally { CloseClipboard(); }
    }

    public void Dispose()
    {
        Stop();
    }

    // MARK: - Win32 P/Invoke

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const uint WM_QUIT = 0x0012;
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const uint WM_WARPKM_STA_RUN = 0x8000 + 11; // WM_APP + 11
    private const uint CF_DIB = 8;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIBV5 = 17;
    private const uint GMEM_MOVEABLE = 0x0002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}

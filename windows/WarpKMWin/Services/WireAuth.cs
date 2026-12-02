using System.Buffers.Binary;
using System.Security.Cryptography;

namespace WarpKMWin.Services;

/// <summary>
/// Authenticated WKM1 framing, byte-for-byte identical to peer/wireauth.go, macos WireAuth.swift
/// and mcp/warpkm_mcp.py. With a PairingSecret configured every datagram is sent as the WKM1 header
/// with version byte 2, the unchanged version-1 payload, the sender wall clock (u64 LE, Unix ms) and
/// the first 16 bytes of HMAC-SHA256(secret, every preceding byte). Receivers with a secret drop
/// anything else, including stale clocks and replays; receivers without one accept version 1 only.
/// </summary>
public static class WireAuth
{
    public const byte VersionAuth = 2;
    public const int TagSize = 16;
    public const int TrailerSize = 8 + TagSize;
    public const long MaxSkewMs = 30_000;

    public enum OpenResult
    {
        Ok,
        BadMagic,
        WrongVersion,
        Truncated,
        BadTag,
        ClockSkew
    }

    /// <summary>Parses a PairingSecret: true with a null key when unset, false when malformed.</summary>
    public static bool TryParseSecret(string? raw, out byte[]? key)
    {
        key = null;
        string s = raw?.Trim() ?? "";
        if (s.Length == 0) return true;
        if (s.Length != 64) return false;
        try
        {
            key = Convert.FromHexString(s);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// The key to use for a PairingSecret value. A malformed value fails closed: a random key that no
    /// peer shares, so nothing is accepted until it is fixed.
    /// </summary>
    public static byte[]? KeyFromSecret(string? raw, out bool malformed)
    {
        malformed = !TryParseSecret(raw, out var key);
        return malformed ? RandomNumberGenerator.GetBytes(32) : key;
    }

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Writes the authenticated form of <paramref name="pkt"/> to <paramref name="dest"/>; returns its length.</summary>
    public static int Seal(ReadOnlySpan<byte> pkt, ReadOnlySpan<byte> key, long nowMs, Span<byte> dest)
    {
        int bodyLen = pkt.Length + 8;
        pkt.CopyTo(dest);
        dest[2] = VersionAuth;
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(pkt.Length, 8), nowMs);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, dest[..bodyLen], mac);
        mac[..TagSize].CopyTo(dest.Slice(bodyLen, TagSize));
        return bodyLen + TagSize;
    }

    /// <summary>Returns the datagram to put on the wire: <paramref name="pkt"/> itself without a key.</summary>
    public static byte[] Seal(byte[] pkt, byte[]? key)
    {
        if (key == null || pkt.Length < WkmProto.HeaderSize) return pkt;
        var dest = new byte[pkt.Length + TrailerSize];
        Seal(pkt, key, NowMs(), dest);
        return dest;
    }

    /// <summary>
    /// Verifies a received datagram. On success the version byte is rewritten to 1 in place and
    /// <paramref name="plainLength"/> is the length of the version-1 datagram (trailer removed).
    /// </summary>
    public static OpenResult Open(Span<byte> buf, byte[]? key, long nowMs, out int plainLength)
    {
        plainLength = 0;
        if (buf.Length < WkmProto.HeaderSize) return OpenResult.Truncated;
        if (BinaryPrimitives.ReadUInt16LittleEndian(buf[0..2]) != WkmProto.Magic) return OpenResult.BadMagic;
        if (key == null)
        {
            if (buf[2] != WkmProto.Version) return OpenResult.WrongVersion;
            plainLength = buf.Length;
            return OpenResult.Ok;
        }
        if (buf[2] != VersionAuth) return OpenResult.WrongVersion;
        if (buf.Length < WkmProto.HeaderSize + TrailerSize) return OpenResult.Truncated;

        int bodyLen = buf.Length - TagSize;
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, buf[..bodyLen], mac);
        if (!CryptographicOperations.FixedTimeEquals(mac[..TagSize], buf[bodyLen..])) return OpenResult.BadTag;

        long wallMs = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(bodyLen - 8, 8));
        long skew = nowMs - wallMs;
        if (skew > MaxSkewMs || skew < -MaxSkewMs) return OpenResult.ClockSkew;

        buf[2] = WkmProto.Version;
        plainLength = bodyLen - 8;
        return OpenResult.Ok;
    }

    public static string Describe(OpenResult result) => result switch
    {
        OpenResult.BadMagic => "not a WKM1 datagram",
        OpenResult.WrongVersion => "protocol version does not match the pairing mode (PairingSecret set on one side only?)",
        OpenResult.Truncated => "truncated datagram",
        OpenResult.BadTag => "authentication tag mismatch (different PairingSecret?)",
        OpenResult.ClockSkew => "sender clock differs by more than 30 s (check time sync)",
        _ => "ok"
    };
}

/// <summary>
/// Remembers the last 64 sequence numbers of each sender session and rejects any (session, seq)
/// pair already accepted or older than that window. Not thread-safe: used by the receive thread only.
/// </summary>
public sealed class ReplayGuard
{
    private const int WindowBits = 64;
    private const int MaxSessions = 256;

    private sealed class Entry
    {
        public uint MaxSeq;
        public ulong Bitmap;
        public long LastSeenMs;
    }

    private readonly Dictionary<uint, Entry> _entries = new();

    public int SessionCount => _entries.Count;

    public bool Accept(uint session, uint seq, long nowMs)
    {
        if (!_entries.TryGetValue(session, out var e))
        {
            if (_entries.Count >= MaxSessions) Prune(nowMs);
            _entries[session] = new Entry { MaxSeq = seq, Bitmap = 1, LastSeenMs = nowMs };
            return true;
        }

        long diff = unchecked((int)(seq - e.MaxSeq));
        if (diff > 0)
        {
            e.Bitmap = diff >= WindowBits ? 1UL : (e.Bitmap << (int)diff) | 1UL;
            e.MaxSeq = seq;
            e.LastSeenMs = nowMs;
            return true;
        }

        long off = -diff;
        if (off >= WindowBits) return false;
        ulong bit = 1UL << (int)off;
        if ((e.Bitmap & bit) != 0) return false;
        e.Bitmap |= bit;
        e.LastSeenMs = nowMs;
        return true;
    }

    // Forgets sessions idle for longer than any accepted clock skew allows a replay, then the least
    // recently seen session if the table is still full.
    private void Prune(long nowMs)
    {
        uint oldestKey = 0;
        long oldest = long.MaxValue;
        foreach (var (k, e) in _entries.ToList())
        {
            if (nowMs - e.LastSeenMs > 2 * WireAuth.MaxSkewMs)
            {
                _entries.Remove(k);
                continue;
            }
            if (e.LastSeenMs < oldest)
            {
                oldest = e.LastSeenMs;
                oldestKey = k;
            }
        }
        if (_entries.Count >= MaxSessions) _entries.Remove(oldestKey);
    }
}

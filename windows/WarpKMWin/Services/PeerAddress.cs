using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace WarpKMWin.Services;

/// <summary>
/// Strict checks for values that end up on an adb command line or in the shell command adb runs
/// on the phone (SEC-5). Peer IP fields must be plain IP literals; anything else is refused when it
/// is written and again just before adb is launched.
/// </summary>
public static partial class PeerAddress
{
    /// <summary>
    /// Returns the canonical text of an IPv4 or IPv6 literal, "" for blank input, or null when the
    /// value is not an IP literal. IPv4 must round-trip exactly (no "010.1.1.1" or "1" shorthand);
    /// IPv6 may not carry a scope id. Only hex digits, '.' and ':' are ever accepted.
    /// </summary>
    public static string? Normalize(string? value)
    {
        string v = (value ?? "").Trim();
        if (v.Length == 0) return "";
        if (v.Length > 45) return null;
        foreach (char c in v)
            if (!(char.IsAsciiHexDigit(c) || c == '.' || c == ':')) return null;
        if (!IPAddress.TryParse(v, out var ip)) return null;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return string.Equals(ip.ToString(), v, StringComparison.Ordinal) ? v : null;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId == 0)
            return ip.ToString();
        return null;
    }

    /// <summary>True for "" (route not set) and for a valid IP literal.</summary>
    public static bool IsValidOrEmpty(string? value) => Normalize(value) != null;

    /// <summary>adb device serials: USB serials, "ip:port" and mDNS service names.</summary>
    public static bool IsSafeAdbSerial(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 128 && SerialRegex().IsMatch(value);

    /// <summary>
    /// A SHA-256 digest written as 64 hex digits (AndroidBinarySha256), returned in lower case, or
    /// null for anything else. The value is placed in the shell command adb runs on the phone.
    /// </summary>
    public static string? NormalizeSha256(string? value)
    {
        string v = (value ?? "").Trim();
        if (v.Length != 64) return null;
        foreach (char c in v)
            if (!char.IsAsciiHexDigit(c)) return null;
        return v.ToLowerInvariant();
    }

    /// <summary>An mDNS host or IP literal as printed by "adb mdns services".</summary>
    public static bool IsSafeHost(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 253 && HostRegex().IsMatch(value);

    /// <summary>The -peers value passed to warpkm-android: "lan:1.2.3.4:48890,ts:...".</summary>
    public static bool IsSafePeersArg(string? value) =>
        value != null && value.Length <= 1024 && PeersRegex().IsMatch(value);

    [GeneratedRegex(@"^[0-9a-z.:,]*$")]
    private static partial Regex PeersRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._:\-]+$")]
    private static partial Regex SerialRegex();

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+$")]
    private static partial Regex HostRegex();
}

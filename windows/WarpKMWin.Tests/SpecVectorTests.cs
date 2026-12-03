using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// WKM1 against the shared vectors in spec/wkm1-vectors.json, which the Go peer, the Swift app and the
/// Python server check too (spec/wkm1.md).
/// </summary>
public sealed class SpecVectorTests
{
    private static readonly JsonElement Vectors = JsonDocument.Parse(RepoFiles.ReadText("spec", "wkm1-vectors.json")).RootElement;

    private static byte[] Hex(string hex) => Convert.FromHexString(hex);

    [Fact]
    public void ConstantsMatchSpec()
    {
        var c = Vectors.GetProperty("constants");
        Assert.Equal(WkmProto.Magic, c.GetProperty("magic").GetInt32());
        Assert.Equal(WkmProto.Version, c.GetProperty("version").GetInt32());
        Assert.Equal(WireAuth.VersionAuth, c.GetProperty("version_sealed").GetInt32());
        Assert.Equal(WkmProto.HeaderSize, c.GetProperty("header_size").GetInt32());
        Assert.Equal(WkmProto.DefaultPort, c.GetProperty("default_port").GetInt32());
        Assert.Equal(WireAuth.NonceSize, c.GetProperty("sealed_nonce_size").GetInt32());
        Assert.Equal(WireAuth.TagSize, c.GetProperty("sealed_tag_size").GetInt32());
        Assert.Equal(WireAuth.TrailerSize, c.GetProperty("sealed_trailer_size").GetInt32());
        Assert.Equal(WireAuth.MaxSkewMs, c.GetProperty("sealed_max_skew_ms").GetInt64());

        var types = new Dictionary<string, byte>
        {
            ["HELLO"] = WkmProto.MsgHello, ["HELLO_ACK"] = WkmProto.MsgHelloAck, ["ENTER"] = WkmProto.MsgEnter,
            ["LEAVE"] = WkmProto.MsgLeave, ["MOUSE_REL"] = WkmProto.MsgMouseRel, ["MOUSE_BTN"] = WkmProto.MsgMouseBtn,
            ["MOUSE_WHEEL"] = WkmProto.MsgMouseWheel, ["KEY"] = WkmProto.MsgKey, ["RELEASE_ALL"] = WkmProto.MsgReleaseAll,
            ["PING"] = WkmProto.MsgPing, ["PONG"] = WkmProto.MsgPong, ["CLIPBOARD_TEXT"] = WkmProto.MsgClipboardText,
            ["ROLE_SYNC"] = WkmProto.MsgRoleSync, ["ENTER_ACK"] = WkmProto.MsgEnterAck,
        };
        foreach (var t in c.GetProperty("message_types").EnumerateObject())
        {
            Assert.True(types.TryGetValue(t.Name, out byte code), $"message type {t.Name} is not defined in WkmProto");
            Assert.Equal(t.Value.GetInt32(), code);
        }
    }

    [Fact]
    public void MessageHeadersDecodeAndEncode()
    {
        foreach (var m in Vectors.GetProperty("messages").EnumerateArray())
        {
            string name = m.GetProperty("name").GetString()!;
            byte[] wire = Hex(m.GetProperty("hex").GetString()!);
            var f = m.GetProperty("fields");
            Assert.Equal(m.GetProperty("size").GetInt32(), wire.Length);

            Assert.True(WkmProto.TryDecodeHeader(wire, out byte type, out uint seq, out ulong ts, out uint session), name);
            Assert.Equal(m.GetProperty("type_code").GetInt32(), type);
            Assert.Equal(f.GetProperty("seq").GetUInt32(), seq);
            Assert.Equal(f.GetProperty("timestamp_ns").GetUInt64(), ts);
            Assert.Equal(f.GetProperty("session_id").GetUInt32(), session);

            var header = new byte[WkmProto.HeaderSize];
            WkmProto.EncodeHeader(header, type, seq, ts, session);
            Assert.Equal(wire[..WkmProto.HeaderSize], header);
        }
    }

    [Fact]
    public void HeaderErrorsAreRejected()
    {
        foreach (var e in Vectors.GetProperty("header_errors").EnumerateArray())
        {
            byte[] wire = Hex(e.GetProperty("hex").GetString()!);
            Assert.False(WkmProto.TryDecodeHeader(wire, out _, out _, out _, out _), e.GetProperty("name").GetString());
        }
    }

    [Fact]
    public void SealMatchesVectorsAndOpensBack()
    {
        var s = Vectors.GetProperty("sealed");
        byte[] key = Hex(s.GetProperty("key_hex").GetString()!);
        byte[] nonce = Hex(s.GetProperty("nonce_hex").GetString()!);
        long wallMs = s.GetProperty("wall_ms").GetInt64();
        foreach (var c in s.GetProperty("cases").EnumerateArray())
        {
            string name = c.GetProperty("name").GetString()!;
            byte[] plain = Hex(c.GetProperty("plain_hex").GetString()!);
            byte[] want = Hex(c.GetProperty("sealed_hex").GetString()!);

            var dest = new byte[plain.Length + WireAuth.TrailerSize];
            int n = WireAuth.Seal(plain, key, wallMs, nonce, dest);
            Assert.Equal(want.Length, n);
            Assert.True(want.AsSpan().SequenceEqual(dest.AsSpan(0, n)), name);

            Assert.Equal(WireAuth.OpenResult.Ok, WireAuth.Open(dest.AsSpan(0, n), key, wallMs, out int plainLen));
            Assert.Equal(plain, dest[..plainLen]);
        }
    }

    [Fact]
    public void OpenAcceptsAndRejectsLikeTheSpec()
    {
        var s = Vectors.GetProperty("sealed");
        byte[] vectorKey = Hex(s.GetProperty("key_hex").GetString()!);
        byte[]? KeyFor(string which) => which switch
        {
            "vector" => vectorKey,
            "zero" => new byte[32],
            _ => null,
        };

        foreach (var ok in s.GetProperty("open_ok").EnumerateArray())
        {
            byte[] buf = Hex(ok.GetProperty("hex").GetString()!);
            var r = WireAuth.Open(buf, KeyFor(ok.GetProperty("key").GetString()!), ok.GetProperty("now_ms").GetInt64(), out int len);
            Assert.True(r == WireAuth.OpenResult.Ok, ok.GetProperty("name").GetString());
            Assert.Equal(Hex(ok.GetProperty("plain_hex").GetString()!), buf[..len]);
        }

        var errors = new Dictionary<string, WireAuth.OpenResult>
        {
            ["bad_magic"] = WireAuth.OpenResult.BadMagic,
            ["bad_tag"] = WireAuth.OpenResult.BadTag,
            ["clock_skew"] = WireAuth.OpenResult.ClockSkew,
            ["truncated"] = WireAuth.OpenResult.Truncated,
            ["wrong_version"] = WireAuth.OpenResult.WrongVersion,
        };
        foreach (var bad in s.GetProperty("open_errors").EnumerateArray())
        {
            string name = bad.GetProperty("name").GetString()!;
            byte[] buf = Hex(bad.GetProperty("hex").GetString()!);
            var r = WireAuth.Open(buf, KeyFor(bad.GetProperty("key").GetString()!), bad.GetProperty("now_ms").GetInt64(), out _);
            Assert.True(errors[bad.GetProperty("error").GetString()!] == r, $"{name}: got {r}");
        }
    }

    [Fact]
    public void ReplayWindow()
    {
        foreach (var scenario in Vectors.GetProperty("replay").EnumerateArray())
        {
            var guard = new ReplayGuard();
            int step = 0;
            foreach (var st in scenario.GetProperty("steps").EnumerateArray())
            {
                bool got = guard.Accept(st.GetProperty("session").GetUInt32(), st.GetProperty("seq").GetUInt32(), 1_000);
                Assert.True(st.GetProperty("accept").GetBoolean() == got,
                    $"{scenario.GetProperty("name").GetString()} step {step}: accept={got}");
                step++;
            }
        }
    }

    [Fact]
    public void ClipboardTruncationKeepsWholeCharacters()
    {
        foreach (var c in Vectors.GetProperty("clipboard_truncation").EnumerateArray())
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(c.GetProperty("text").GetString()!);
            int len = UdpEngine.Utf8SafePrefixLength(utf8, c.GetProperty("max_bytes").GetInt32());
            string name = c.GetProperty("name").GetString()!;
            Assert.True(c.GetProperty("prefix_len").GetInt32() == len, $"{name}: prefix {len}");
            string sha = Convert.ToHexString(SHA256.HashData(utf8.AsSpan(0, len))).ToLowerInvariant();
            Assert.Equal(c.GetProperty("prefix_sha256").GetString(), sha);
        }
    }

    [Fact]
    public void HelloFlags()
    {
        foreach (var h in Vectors.GetProperty("hello_flags").EnumerateArray())
        {
            byte flags = (byte)h.GetProperty("flags").GetInt32();
            Assert.Equal(h.GetProperty("accepts_control").GetBoolean(), WkmProto.PeerAcceptsControl(flags));
            Assert.Equal(h.GetProperty("acks_enter").GetBoolean(), WkmProto.PeerAcksEnter(flags));
        }
        Assert.Equal(0x81, WkmProto.HelloFlags(true));
        Assert.Equal(0x80, WkmProto.HelloFlags(false));
    }

    [Fact]
    public void ClampNormSpansTheFullRange()
    {
        Assert.Equal(0, WkmProto.ClampNorm(-5, 1080));
        Assert.Equal(0, WkmProto.ClampNorm(0, 1080));
        Assert.Equal(65535, WkmProto.ClampNorm(1079, 1080));
        Assert.Equal(65535, WkmProto.ClampNorm(5000, 1080));
        Assert.Equal(32768, WkmProto.ClampNorm(0, 1));
        Assert.Equal(32767, WkmProto.ClampNorm(539, 1079));
    }
}

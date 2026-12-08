using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WarpKMWin.Services;

public sealed class ExtraPeerConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Os { get; set; } = "unknown";
    public bool Enabled { get; set; } = true;
    public string Edge { get; set; } = "off";
    public string Usb4Ip { get; set; } = "";
    public string LanIp { get; set; } = "";
    public string TailscaleIp { get; set; } = "";
    public int Port { get; set; } = WkmProto.DefaultPort;
    public EdgePortal Portal { get; set; } = new(0.5, 0.5, 0);
}

public sealed class WarpConfig
{
    public string LocalName { get; set; } = Environment.MachineName;
    public string PrimaryPeerName { get; set; } = "studio-mac";
    public string PixelPeerName { get; set; } = "phone-peer";

    public bool Enabled { get; set; } = true;
    public WarpRole Role { get; set; } = WarpRole.Dual;
    public TransportPreference Transport { get; set; } = TransportPreference.Auto;
    public CrossingEdge CrossingEdge { get; set; } = CrossingEdge.Right;
    public EdgePortal MacPortal { get; set; } = EdgePortal.DefaultMac;
    public int PollingRateHz { get; set; } = 500; // 250, 500, 1000, or 0 (Raw)
    public double Sensitivity { get; set; } = 1.0;
    public int BarrierMs { get; set; } = 40;
    public bool SwapCmdCtrl { get; set; } = true;
    public bool ClipboardSync { get; set; } = true;
    public int ClipboardPort { get; set; } = WkcProto.DefaultPort;
    public string ClipboardToken { get; set; } = "";
    public bool LockToCurrent { get; set; } = false;
    public bool ScrollNatural { get; set; } = false;
    public string HotkeyToggle { get; set; } = "Ctrl+Alt+W";
    public string HotkeyPanic { get; set; } = "Ctrl+Alt+Win+Esc";
    public KeyBindingsConfig Bindings { get; set; } = KeyBindingsConfig.Preset(WinBindingPreset.WinToMacSmart);

    // Primary Peer endpoints (loaded from ~/.config/warpkm/config.json or ~/.warpkm/config.json)
    public string Usb4PeerIp { get; set; } = "10.99.99.1";
    public string LanPeerIp { get; set; } = "";
    public string TailscalePeerIp { get; set; } = "";

    // Secondary Peer (Android UHID)
    public bool PixelEnabled { get; set; } = true;
    public OptionalCrossingEdge PixelEdge { get; set; } = OptionalCrossingEdge.Bottom;
    public EdgePortal PixelPortal { get; set; } = EdgePortal.DefaultPixel;
    public string PixelLanIp { get; set; } = "";
    public string PixelTailscaleIp { get; set; } = "";

    // Optional additional peers configured via MCP/config
    public List<ExtraPeerConfig> ExtraPeers { get; set; } = new();

    // AI Agent & Embedded MCP Guardrails
    [JsonPropertyName("agent_mcp_enabled")]
    public bool AgentMcpEnabled { get; set; } = true;

    [JsonPropertyName("agent_mcp_port")]
    public int AgentMcpPort { get; set; } = 18433;

    [JsonPropertyName("agent_remote_token")]
    public string AgentRemoteToken { get; set; } = "";

    [JsonPropertyName("agent_allow_input_injection")]
    public bool AgentAllowInputInjection { get; set; } = false;

    public static string XdgConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "warpkm");

    public static string LegacyConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".warpkm");

    public static string ConfigDir => LegacyConfigDir;

    public static string ConfigPath
    {
        get
        {
            var envPath = Environment.GetEnvironmentVariable("WARPKM_CONFIG_PATH")?.Trim();
            if (!string.IsNullOrEmpty(envPath)) return envPath;
            var xdg = Path.Combine(XdgConfigDir, "config.json");
            if (File.Exists(xdg)) return xdg;
            var legacy = Path.Combine(LegacyConfigDir, "config.json");
            if (File.Exists(legacy)) return legacy;
            return xdg;
        }
    }

    public static string LogPath => Path.Combine(LegacyConfigDir, "warpkm-win.log");
    public static string AndroidBinaryPath => Path.Combine(LegacyConfigDir, "warpkm-android");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static WarpConfig Load()
    {
        try
        {
            string path = ConfigPath;
            if (File.Exists(path))
            {
                var cfg = JsonSerializer.Deserialize<WarpConfig>(File.ReadAllText(path), JsonOpts);
                if (cfg != null)
                {
                    cfg.Bindings ??= KeyBindingsConfig.Preset(cfg.SwapCmdCtrl ? WinBindingPreset.WinToMacSmart : WinBindingPreset.Passthrough);
                    cfg.MacPortal ??= EdgePortal.DefaultMac;
                    cfg.PixelPortal ??= EdgePortal.DefaultPixel;
                    cfg.ExtraPeers ??= new List<ExtraPeerConfig>();
                    if (string.IsNullOrWhiteSpace(cfg.LocalName)) cfg.LocalName = Environment.MachineName;
                    if (string.IsNullOrWhiteSpace(cfg.PrimaryPeerName)) cfg.PrimaryPeerName = "studio-mac";
                    if (string.IsNullOrWhiteSpace(cfg.PixelPeerName)) cfg.PixelPeerName = "phone-peer";
                    if (cfg.AgentMcpPort <= 0 || cfg.AgentMcpPort > 65535) cfg.AgentMcpPort = 18433;
                    if (cfg.ClipboardPort <= 0 || cfg.ClipboardPort > 65535) cfg.ClipboardPort = WkcProto.DefaultPort;
                    cfg.ClipboardToken ??= "";
                    return cfg;
                }
            }
        }
        catch { }
        return new WarpConfig();
    }

    public void Save()
    {
        try
        {
            string path = ConfigPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(this, JsonOpts);
            string tmpPath = path + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);

            // Keep legacy ~/.warpkm/config.json in sync when not running under explicit WARPKM_CONFIG_PATH
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WARPKM_CONFIG_PATH")))
            {
                string legacyPath = Path.Combine(LegacyConfigDir, "config.json");
                if (!string.Equals(path, legacyPath, StringComparison.OrdinalIgnoreCase) && File.Exists(legacyPath))
                {
                    string legTmp = legacyPath + ".tmp";
                    File.WriteAllText(legTmp, json);
                    File.Move(legTmp, legacyPath, overwrite: true);
                }
            }
        }
        catch { }
    }
}

public sealed record Usb4AdapterStatus(
    bool BridgeUp,
    string? LocalIp,
    string InterfaceName,
    bool CableLinked = false,
    bool NeedsIpConfig = false);

public static class SystemHelpers
{
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private static readonly object LogLock = new();
    private static long _lastUsb4ProvisionTicks;
    private static int _usb4ProvisionInFlight;

    public static void Log(string msg)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(WarpConfig.ConfigDir);
                if (File.Exists(WarpConfig.LogPath))
                {
                    var fi = new FileInfo(WarpConfig.LogPath);
                    if (fi.Length >= MaxLogBytes)
                    {
                        string oldPath = WarpConfig.LogPath + ".old";
                        File.Move(WarpConfig.LogPath, oldPath, overwrite: true);
                    }
                }
                File.AppendAllText(WarpConfig.LogPath, $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var p = new WindowsPrincipal(id);
            return p.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool TryComputeLocalUsb4IpForPeer(string? peerIpStr, out string localIp)
    {
        localIp = "10.99.99.2";
        if (string.IsNullOrWhiteSpace(peerIpStr) || !System.Net.IPAddress.TryParse(peerIpStr.Trim(), out var ip))
            return true;
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        int hostPart = b[3] & 0x03;
        if (hostPart == 1) b[3] = (byte)((b[3] & 0xFC) | 2);
        else if (hostPart == 2) b[3] = (byte)((b[3] & 0xFC) | 1);
        else return false;
        localIp = new System.Net.IPAddress(b).ToString();
        return true;
    }

    public static bool IsSameSlash30(string? ipA, string? ipB)
    {
        if (string.IsNullOrWhiteSpace(ipA) || string.IsNullOrWhiteSpace(ipB)) return false;
        if (!System.Net.IPAddress.TryParse(ipA.Trim(), out var a) || !System.Net.IPAddress.TryParse(ipB.Trim(), out var b))
            return false;
        var ab = a.GetAddressBytes();
        var bb = b.GetAddressBytes();
        if (ab.Length != 4 || bb.Length != 4) return false;
        return ab[0] == bb[0] && ab[1] == bb[1] && ab[2] == bb[2] && (ab[3] & 0xFC) == (bb[3] & 0xFC);
    }

    public static Usb4AdapterStatus DetectUsb4Status(string? expectedPeerIp = null)
    {
        Usb4AdapterStatus? best = null;
        int bestScore = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                bool isUsb4 = nic.Description.Contains("USB4", StringComparison.OrdinalIgnoreCase)
                           || nic.Description.Contains("Thunderbolt", StringComparison.OrdinalIgnoreCase)
                           || nic.Description.Contains("P2P Network", StringComparison.OrdinalIgnoreCase)
                           || nic.Name.Contains("USB4", StringComparison.OrdinalIgnoreCase)
                           || nic.Name.Contains("Thunderbolt", StringComparison.OrdinalIgnoreCase);
                if (!isUsb4) continue;

                string? bestIp = null;
                int nicScore = 1; // Cable physically linked (OperationalStatus.Up)
                bool nicConfigured = false;
                bool nicNeedsIp = true;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("127.", StringComparison.Ordinal)) continue;

                    if (!string.IsNullOrWhiteSpace(expectedPeerIp) && IsSameSlash30(ip, expectedPeerIp) && !string.Equals(ip, expectedPeerIp.Trim(), StringComparison.Ordinal))
                    {
                        bestIp = ip;
                        nicScore = 5;
                        nicConfigured = true;
                        nicNeedsIp = false;
                        break;
                    }
                    if (ip.StartsWith("10.99.99.", StringComparison.Ordinal))
                    {
                        if (nicScore < 4)
                        {
                            bestIp = ip;
                            nicScore = 4;
                            nicConfigured = true;
                            nicNeedsIp = !string.IsNullOrWhiteSpace(expectedPeerIp) && !IsSameSlash30(ip, expectedPeerIp);
                        }
                    }
                    else if (!ip.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        if (nicScore < 3)
                        {
                            bestIp = ip;
                            nicScore = 3;
                            nicConfigured = true;
                            nicNeedsIp = !string.IsNullOrWhiteSpace(expectedPeerIp) && !IsSameSlash30(ip, expectedPeerIp);
                        }
                    }
                    else if (nicScore < 2)
                    {
                        // APIPA link-local: cable is linked, static /30 IPv4 still needed for peer
                        bestIp = ip;
                        nicScore = 2;
                        nicConfigured = false;
                        nicNeedsIp = true;
                    }
                }

                if (nicScore > bestScore)
                {
                    bestScore = nicScore;
                    best = new Usb4AdapterStatus(nicConfigured, bestIp, nic.Name, CableLinked: true, NeedsIpConfig: nicNeedsIp);
                }
            }
        }
        catch { }
        return best ?? new Usb4AdapterStatus(false, null, "USB4 P2P", CableLinked: false, NeedsIpConfig: false);
    }

    public static Task<bool> TryEnsureUsb4IpAsync(string? expectedPeerIp)
    {
        if (!IsElevated()) return Task.FromResult(false);
        long nowTicks = DateTime.UtcNow.Ticks;
        long prevTicks = Interlocked.Read(ref _lastUsb4ProvisionTicks);
        if (prevTicks > 0 && TimeSpan.FromTicks(nowTicks - prevTicks).TotalSeconds < 10.0)
            return Task.FromResult(false);
        if (Interlocked.Exchange(ref _usb4ProvisionInFlight, 1) != 0)
            return Task.FromResult(false);
        Interlocked.Exchange(ref _lastUsb4ProvisionTicks, nowTicks);

        string peerIp = string.IsNullOrWhiteSpace(expectedPeerIp) ? "10.99.99.1" : expectedPeerIp.Trim();
        if (!TryComputeLocalUsb4IpForPeer(peerIp, out string localIp))
        {
            Volatile.Write(ref _usb4ProvisionInFlight, 0);
            return Task.FromResult(false);
        }

        return Task.Run(() =>
        {
            try
            {
                string[] scriptCandidates =
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WarpKM", "scripts", "warpkm-usb4-autoip.ps1"),
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "scripts", "warpkm-usb4-autoip.ps1")),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "warpkm-usb4-autoip.ps1")
                };
                string? scriptPath = scriptCandidates.FirstOrDefault(File.Exists);
                bool ok;
                if (!string.IsNullOrEmpty(scriptPath))
                {
                    var psi = new ProcessStartInfo("powershell.exe",
                        $"-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{scriptPath}\" -LocalIp \"{localIp}\" -PrefixLength 30 -PeerIp \"{peerIp}\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using var p = Process.Start(psi);
                    ok = p != null && p.WaitForExit(8000) && p.ExitCode == 0;
                }
                else
                {
                    string inlinePs = $@"
$nic = Get-NetAdapter | Where-Object {{ $_.Status -eq 'Up' -and (($_.InterfaceDescription -match 'USB4|Thunderbolt|P2P Network') -or ($_.Name -match 'USB4|Thunderbolt')) }} | Select-Object -First 1
if ($nic) {{
  Get-NetIPAddress -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue
  Set-NetIPInterface -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -Dhcp Disabled -InterfaceMetric 15 -ErrorAction SilentlyContinue | Out-Null
  New-NetIPAddress -InterfaceIndex $nic.ifIndex -IPAddress '{localIp}' -PrefixLength 30 -ErrorAction SilentlyContinue | Out-Null
  $prof = Get-NetConnectionProfile -InterfaceIndex $nic.ifIndex -ErrorAction SilentlyContinue
  if ($prof -and $prof.NetworkCategory -ne 'Private') {{ Set-NetConnectionProfile -InterfaceIndex $nic.ifIndex -NetworkCategory Private -ErrorAction SilentlyContinue }}
}}";
                    ok = RunHiddenPowerShell(inlinePs);
                }
                Log($"[usb4] Auto-provision {localIp}/30 (peer={peerIp}, script={scriptPath ?? "inline"}) -> {(ok ? "ok" : "failed")}");
                return ok;
            }
            catch (Exception ex)
            {
                Log($"[usb4] Auto-provision error: {ex.Message}");
                return false;
            }
            finally
            {
                Volatile.Write(ref _usb4ProvisionInFlight, 0);
            }
        });
    }

    public static bool IsScheduledTaskInstalled()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", "/Query /TN WarpKM-Peer")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(2000);
            return proc.ExitCode == 0;
        }
        catch { return false; }
    }

    public static bool SetStartAtLogin(bool enable)
    {
        try
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WarpKMWin.exe");
            if (enable)
            {
                string ps = $@"
$action = New-ScheduledTaskAction -Execute '{exePath.Replace("'", "''")}' -Argument '--tray'
$trigger = New-ScheduledTaskTrigger -AtLogOn -User ""$env:COMPUTERNAME\$env:USERNAME""
$principal = New-ScheduledTaskPrincipal -UserId ""$env:COMPUTERNAME\$env:USERNAME"" -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName 'WarpKM-Peer' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null";
                return RunHiddenPowerShell(ps);
            }
            else
            {
                return RunHiddenPowerShell("Unregister-ScheduledTask -TaskName 'WarpKM-Peer' -Confirm:$false -ErrorAction SilentlyContinue");
            }
        }
        catch { return false; }
    }

    public static string? FindAdbExecutable()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        {
            Path.Combine(home, ".local", "bin", "adb.cmd"),
            Path.Combine(home, "AppData", "Local", "Microsoft", "WinGet", "Packages", "Google.PlatformTools_Microsoft.Winget.Source_8wekyb3d8bbwe", "platform-tools", "adb.exe"),
            Path.Combine(home, "AppData", "Local", "Android", "Sdk", "platform-tools", "adb.exe"),
            "adb.exe",
            "adb"
        };
        foreach (var c in candidates)
        {
            if (c.Contains('\\') && File.Exists(c)) return c;
        }
        return "adb";
    }

    public static Task<bool> StartPixelPeerDaemonAsync(string pixelLanIp, string pixelTsIp, string macLanIp, string macTsIp, int clipPort = WkcProto.DefaultPort, string clipToken = "")
    {
        return Task.Run(() =>
        {
            try
            {
                string? adb = FindAdbExecutable();
                if (string.IsNullOrEmpty(adb)) return false;

                string serial = FindFirstOnlineAdbDevice(adb);
                if (string.IsNullOrEmpty(serial))
                {
                    // Try ADB mDNS discovery for wireless debugging (_adb-tls-connect._tcp)
                    string mdns = RunProcessCapture(adb, "mdns services", 3000);
                    var m = Regex.Match(mdns, @"_adb-tls-connect\._tcp\s+([^\s:]+):(\d+)");
                    if (m.Success)
                    {
                        string host = m.Groups[1].Value;
                        string port = m.Groups[2].Value;
                        RunProcessCapture(adb, $"connect {host}:{port}", 3000);
                        serial = FindFirstOnlineAdbDevice(adb);
                        if (string.IsNullOrEmpty(serial) && !string.IsNullOrWhiteSpace(pixelTsIp))
                        {
                            RunProcessCapture(adb, $"connect {pixelTsIp}:{port}", 3000);
                            serial = FindFirstOnlineAdbDevice(adb);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(pixelLanIp))
                    {
                        RunProcessCapture(adb, $"connect {pixelLanIp}:5555", 2000);
                        serial = FindFirstOnlineAdbDevice(adb);
                    }
                }

                if (string.IsNullOrEmpty(serial))
                {
                    Log("[pixel] StartPeer: no online ADB device found");
                    return false;
                }

                string localBin = WarpConfig.AndroidBinaryPath;
                if (!File.Exists(localBin))
                {
                    string[] binCandidates =
                    {
                        Path.Combine(AppContext.BaseDirectory, "Assets", "warpkm-android"),
                        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "dist", "warpkm-android")),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects", "warpkm", "dist", "warpkm-android"),
                    };
                    foreach (var cand in binCandidates)
                    {
                        if (File.Exists(cand)) { localBin = cand; break; }
                    }
                }

                RunProcessCapture(adb, $"-s {serial} shell \"pkill -x warpkm-android 2>/dev/null || true\"", 4000);
                if (File.Exists(localBin))
                {
                    RunProcessCapture(adb, $"-s {serial} push \"{localBin}\" /data/local/tmp/warpkm-android", 15000);
                }

                if (!string.IsNullOrWhiteSpace(clipToken))
                {
                    string tokTmp = Path.Combine(Path.GetTempPath(), $"warpkm_clip_tok_{Environment.ProcessId}.tmp");
                    try
                    {
                        File.WriteAllText(tokTmp, clipToken.Trim(), new System.Text.UTF8Encoding(false));
                        RunProcessCapture(adb, $"-s {serial} push \"{tokTmp}\" /data/local/tmp/warpkm-clip.token", 5000);
                        RunProcessCapture(adb, $"-s {serial} shell \"chmod 600 /data/local/tmp/warpkm-clip.token\"", 3000);
                    }
                    finally { try { File.Delete(tokTmp); } catch { } }
                }

                string localLan = GetLocalLanIpv4() ?? "";
                string localTs = GetLocalTailscaleIpv4() ?? "";
                var peerList = new List<string>();
                if (!string.IsNullOrWhiteSpace(macLanIp)) peerList.Add($"lan:{macLanIp.Trim()}:48890");
                if (!string.IsNullOrWhiteSpace(macTsIp)) peerList.Add($"ts:{macTsIp.Trim()}:48890");
                if (!string.IsNullOrWhiteSpace(localLan)) peerList.Add($"lan:{localLan}:48890");
                if (!string.IsNullOrWhiteSpace(localTs)) peerList.Add($"ts:{localTs}:48890");
                string peersArg = string.Join(",", peerList.Distinct(StringComparer.OrdinalIgnoreCase));

                int cp = clipPort is > 0 and <= 65535 ? clipPort : WkcProto.DefaultPort;
                var clipGroups = new List<string>();
                var macClip = new[] { macLanIp?.Trim(), macTsIp?.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var winClip = new[] { localLan, localTs }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (macClip.Count > 0) clipGroups.Add("mac=" + string.Join("|", macClip));
                if (winClip.Count > 0) clipGroups.Add("desk=" + string.Join("|", winClip));
                string clipPeersFlag = clipGroups.Count > 0 ? $" -clip-peers '{string.Join(",", clipGroups)}'" : "";
                string tokFlag = !string.IsNullOrWhiteSpace(clipToken) ? " -clip-token-file /data/local/tmp/warpkm-clip.token" : "";
                string launchCmd = $"-s {serial} shell \"chmod 755 /data/local/tmp/warpkm-android && setsid /data/local/tmp/warpkm-android -listen :48890 -clip-listen :{cp}{clipPeersFlag}{tokFlag} -peers {peersArg} -role client -log /data/local/tmp/warpkm-android.log </dev/null >/dev/null 2>&1 &\"";
                RunProcessCapture(adb, launchCmd, 5000);
                Log($"[pixel] StartPeer launched on {serial} (peers={peersArg}, clipPort={cp})");
                return true;
            }
            catch (Exception ex)
            {
                Log($"[pixel] StartPeer error: {ex.Message}");
                return false;
            }
        });
    }

    private static string FindFirstOnlineAdbDevice(string adb)
    {
        string outText = RunProcessCapture(adb, "devices", 3000);
        foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
            var cols = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length >= 2 && cols[1].Equals("device", StringComparison.OrdinalIgnoreCase))
                return cols[0];
        }
        return "";
    }

    private static string? GetLocalLanIpv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("192.168.") || (ip.StartsWith("10.") && !ip.StartsWith("10.99.99.")))
                        return ip;
                }
            }
        }
        catch { }
        return null;
    }

    private static string? GetLocalTailscaleIpv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("100.")) return ip;
                }
            }
        }
        catch { }
        return null;
    }

    private static string RunProcessCapture(string exe, string args, int timeoutMs)
    {
        try
        {
            bool isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                      || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo(isCmd ? "cmd.exe" : exe, isCmd ? $"/c \"\"{exe}\" {args}\"" : args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
            }
            return stdoutTask.Wait(250) ? stdoutTask.Result : "";
        }
        catch { return ""; }
    }

    private static bool RunHiddenPowerShell(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi);
        if (p == null) return false;
        p.WaitForExit(5000);
        return p.ExitCode == 0;
    }
}

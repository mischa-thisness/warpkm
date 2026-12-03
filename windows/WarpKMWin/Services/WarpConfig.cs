using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    // The adb serial the Android daemon is deployed to (as "adb devices" prints it) and the SHA-256 of
    // the warpkm-android build to push. Both are required; the bootstrap refuses to run without them.
    public string AndroidSerial { get; set; } = "";
    public string AndroidBinarySha256 { get; set; } = "";

    // Lets the Android daemon hand synced clipboard text to the third-party Mobilerun/Droidrun Portal
    // app's content provider (the only way to set Android's clipboard from a shell). Off by default.
    public bool AndroidClipboardBridge { get; set; }

    // Optional additional peers configured via MCP/config
    public List<ExtraPeerConfig> ExtraPeers { get; set; } = new();

    // Shared WKM1 pairing key: 64 hex characters, identical on every peer (see SECURITY.md).
    // Empty keeps the unauthenticated protocol, limited to the configured peer addresses.
    public string PairingSecret { get; set; } = "";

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

    /// <summary>The app log; WARPKM_LOG_PATH overrides it (the tests use this to stay out of the user's profile).</summary>
    public static string LogPath
    {
        get
        {
            var envPath = Environment.GetEnvironmentVariable("WARPKM_LOG_PATH")?.Trim();
            return string.IsNullOrEmpty(envPath) ? Path.Combine(LegacyConfigDir, "warpkm-win.log") : envPath;
        }
    }
    public static string AndroidBinaryPath => Path.Combine(LegacyConfigDir, "warpkm-android");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    /// <summary>Schema version this build writes (config/schema.json, docs/config.md).</summary>
    public const int CurrentConfigVersion = 1;

    private static readonly object ProblemLock = new();
    private static string? _configProblem;

    /// <summary>
    /// Why config.json could not be read or written, or null when the last load and save worked.
    /// Reported by warp_diagnostics.
    /// </summary>
    public static string? ConfigProblem
    {
        get { lock (ProblemLock) return _configProblem; }
        private set { lock (ProblemLock) _configProblem = value; }
    }

    /// <summary>
    /// True when config.json existed but could not be read. This instance then holds defaults, and
    /// Save refuses to write them over the user's file (docs/config.md, rule 4).
    /// </summary>
    [JsonIgnore]
    public bool LoadFailed { get; private set; }

    public static WarpConfig Load()
    {
        string path = ConfigPath;
        try
        {
            if (!File.Exists(path))
            {
                ConfigProblem = null;
                return new WarpConfig();
            }
            var warnings = new List<string>();
            var cfg = Parse(File.ReadAllText(path), warnings);
            foreach (var w in warnings) SystemHelpers.Log($"[config] {path}: {w}");
            cfg.Bindings ??= KeyBindingsConfig.Preset(cfg.SwapCmdCtrl ? WinBindingPreset.WinToMacSmart : WinBindingPreset.Passthrough);
            cfg.MacPortal ??= EdgePortal.DefaultMac;
            cfg.PixelPortal ??= EdgePortal.DefaultPixel;
            cfg.ExtraPeers ??= new List<ExtraPeerConfig>();
            if (string.IsNullOrWhiteSpace(cfg.LocalName)) cfg.LocalName = Environment.MachineName;
            if (string.IsNullOrWhiteSpace(cfg.PrimaryPeerName)) cfg.PrimaryPeerName = "studio-mac";
            if (string.IsNullOrWhiteSpace(cfg.PixelPeerName)) cfg.PixelPeerName = "phone-peer";
            if (cfg.AgentMcpPort <= 0 || cfg.AgentMcpPort > 65535) cfg.AgentMcpPort = 18433;
            ConfigProblem = null;
            return cfg;
        }
        catch (Exception ex)
        {
            ConfigProblem = $"config.json could not be read ({path}: {ex.Message}). Running on defaults; " +
                            "settings are not saved until the file is fixed and WarpKMWin is restarted.";
            SystemHelpers.Log($"[config] {ConfigProblem}");
            return new WarpConfig { LoadFailed = true };
        }
    }

    /// <summary>
    /// Parses config.json text. Throws when it is not a JSON object or a known key holds the wrong
    /// JSON type. Enum values this build does not know are dropped (the key keeps its default) and
    /// reported in <paramref name="warnings"/>.
    /// </summary>
    internal static WarpConfig Parse(string text, List<string> warnings)
    {
        if (JsonNode.Parse(text) is not JsonObject root)
            throw new JsonException("the top level is not a JSON object");
        if (root["config_version"] is JsonValue vv && vv.TryGetValue<int>(out int ver) && ver > CurrentConfigVersion)
            warnings.Add($"config_version {ver} is newer than this build ({CurrentConfigVersion}); unknown keys are kept as they are");
        DropUnknownEnumValues(root, typeof(WarpConfig), "", warnings);
        return root.Deserialize<WarpConfig>(JsonOpts) ?? throw new JsonException("the file is null");
    }

    private static void DropUnknownEnumValues(JsonObject obj, Type type, string prefix, List<string> warnings)
    {
        foreach (var prop in type.GetProperties())
        {
            if (!prop.CanWrite || prop.GetCustomAttributes(typeof(JsonIgnoreAttribute), true).Length > 0) continue;
            string name = (prop.GetCustomAttributes(typeof(JsonPropertyNameAttribute), true).FirstOrDefault() as JsonPropertyNameAttribute)?.Name ?? prop.Name;
            string? key = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key == null) continue;
            var node = obj[key];
            Type pt = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (pt.IsEnum)
            {
                if (node is JsonValue v && v.TryGetValue<string>(out string? str) && !IsKnownEnumName(pt, str))
                {
                    obj.Remove(key);
                    warnings.Add($"{prefix}{key} has unknown value \"{str}\"; using the default");
                }
            }
            else if (node is JsonObject child && pt.IsClass && pt != typeof(string))
            {
                DropUnknownEnumValues(child, pt, $"{prefix}{key}.", warnings);
            }
            else if (node is JsonArray arr && pt.IsGenericType && pt.GetGenericTypeDefinition() == typeof(List<>))
            {
                Type et = pt.GetGenericArguments()[0];
                for (int i = 0; i < arr.Count; i++)
                    if (arr[i] is JsonObject item) DropUnknownEnumValues(item, et, $"{prefix}{key}[{i}].", warnings);
            }
        }
    }

    private static bool IsKnownEnumName(Type enumType, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string v = value.Trim();
        // Numbers are accepted by the converter but are not names; only names are canonical.
        if (v.Length > 0 && (char.IsDigit(v[0]) || v[0] == '-')) return false;
        return Enum.GetNames(enumType).Any(n => string.Equals(n, v, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Writes this config into config.json (and the legacy mirror). The file is re-read under
    /// config.json.lock and only the keys this class models are replaced, so keys written by other
    /// components or newer releases survive. Nothing is written when this instance came from a
    /// failed load or when the file on disk cannot be read. Returns false when nothing was saved.
    /// </summary>
    public bool Save()
    {
        string path = ConfigPath;
        if (LoadFailed)
        {
            SystemHelpers.Log($"[config] not saving {path}: it could not be read when WarpKMWin started; fix it and restart");
            return false;
        }
        try
        {
            if (JsonSerializer.SerializeToNode(this, JsonOpts) is not JsonObject ours) return false;
            if (!WriteMerged(path, ours)) return false;

            // Keep legacy ~/.warpkm/config.json in sync when not running under explicit WARPKM_CONFIG_PATH
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WARPKM_CONFIG_PATH")))
            {
                string legacyPath = Path.Combine(LegacyConfigDir, "config.json");
                if (!string.Equals(path, legacyPath, StringComparison.OrdinalIgnoreCase) && File.Exists(legacyPath))
                    WriteMerged(legacyPath, ours);
            }
            ConfigProblem = null;
            return true;
        }
        catch (Exception ex)
        {
            ConfigProblem = $"config.json was not saved ({path}: {ex.Message})";
            SystemHelpers.Log($"[config] {ConfigProblem}");
            return false;
        }
    }

    private static bool WriteMerged(string path, JsonObject ours)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var _ = ConfigFileLock.Acquire(path);

        string? previous = File.Exists(path) ? File.ReadAllText(path) : null;
        JsonObject merged;
        if (previous == null)
        {
            merged = new JsonObject();
        }
        else
        {
            try
            {
                Parse(previous, new List<string>());
                merged = (JsonObject)JsonNode.Parse(previous)!;
            }
            catch (Exception ex)
            {
                ConfigProblem = $"config.json could not be read ({path}: {ex.Message}); it was left unchanged and this change was not saved.";
                SystemHelpers.Log($"[config] {ConfigProblem}");
                return false;
            }
        }

        foreach (var (key, value) in ours)
        {
            foreach (var stale in merged.Select(p => p.Key)
                         .Where(k => !string.Equals(k, key, StringComparison.Ordinal) && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                         .ToList())
                merged.Remove(stale);
            merged[key] = value?.DeepClone();
        }
        if (!merged.ContainsKey("config_version")) merged["config_version"] = CurrentConfigVersion;

        string json = merged.ToJsonString(WriteOpts) + Environment.NewLine;
        if (previous != null) File.WriteAllText(path + ".bak", previous);
        string tmpPath = path + ".tmp";
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, path, overwrite: true);
        return true;
    }
}

/// <summary>
/// Advisory lock shared by every config.json writer (docs/config.md, rule 7): config.json.lock is
/// created exclusively, waited for up to 2 s, and treated as stale after 10 s.
/// </summary>
internal sealed class ConfigFileLock : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(10);
    private readonly FileStream _stream;

    private ConfigFileLock(FileStream stream) => _stream = stream;

    public static ConfigFileLock Acquire(string configPath)
    {
        string lockPath = configPath + ".lock";
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var fs = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                fs.Write(System.Text.Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                fs.Flush();
                return new ConfigFileLock(fs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    if (File.Exists(lockPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath) > Stale)
                    {
                        File.Delete(lockPath);
                        continue;
                    }
                }
                catch { }
                if (sw.Elapsed > Wait) throw new IOException($"{lockPath} is held by another writer");
                Thread.Sleep(50);
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}

public sealed record Usb4AdapterStatus(bool BridgeUp, string? LocalIp, string InterfaceName);

public static class SystemHelpers
{
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private static readonly object LogLock = new();

    public static void Log(string msg)
    {
        try
        {
            lock (LogLock)
            {
                string logPath = WarpConfig.LogPath;
                string? logDir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(logDir)) Directory.CreateDirectory(logDir);
                if (File.Exists(logPath))
                {
                    var fi = new FileInfo(logPath);
                    if (fi.Length >= MaxLogBytes)
                    {
                        string oldPath = logPath + ".old";
                        File.Move(logPath, oldPath, overwrite: true);
                    }
                }
                File.AppendAllText(logPath, $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} {msg}{Environment.NewLine}");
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

    public static Usb4AdapterStatus DetectUsb4Status()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                bool isUsb4 = nic.Description.Contains("USB4", StringComparison.OrdinalIgnoreCase)
                           || nic.Description.Contains("Thunderbolt", StringComparison.OrdinalIgnoreCase)
                           || nic.Name.Contains("USB4", StringComparison.OrdinalIgnoreCase)
                           || nic.Name.Contains("Thunderbolt", StringComparison.OrdinalIgnoreCase);
                if (!isUsb4) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var ip = ua.Address.ToString();
                        if (!ip.StartsWith("127."))
                            return new Usb4AdapterStatus(true, ip, nic.Name);
                    }
                }
            }
        }
        catch { }
        return new Usb4AdapterStatus(false, null, "USB4 P2P");
    }

    public static bool IsScheduledTaskInstalled()
    {
        try
        {
            return RunSchtasks(new[] { "/Query", "/TN", StartupTaskName }, 2000);
        }
        catch { return false; }
    }

    /// <summary>The running WarpKMWin.exe.</summary>
    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WarpKMWin.exe");

    /// <summary>
    /// True when <paramref name="path"/> lies under %ProgramFiles% or %ProgramFiles(x86)%, which only
    /// administrators can write by default. An elevated WarpKMWin runs code only from there (SEC-9):
    /// anything in the user's profile or clone can be replaced by any program the user runs.
    /// </summary>
    public static bool IsInAdminOnlyLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            string root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root)) continue;
            root = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Why this elevated process is a privilege-escalation risk, or null. Elevated from a folder the
    /// user can write (the default publish folder inside the clone), any program running as the user
    /// can swap WarpKMWin.exe or its DLLs and get administrator rights at the next start.
    /// </summary>
    public static string? ElevationLocationProblem()
    {
        if (!IsElevated() || IsInAdminOnlyLocation(ExecutablePath)) return null;
        return $"WarpKMWin is elevated but runs from a user-writable folder ({ExecutablePath}). Copy the publish " +
               "folder to %ProgramFiles%\\WarpKM from an elevated shell and start it from there, or run it without elevation.";
    }

    private const string StartupTaskName = "WarpKM-Peer";

    /// <summary>
    /// Registers (or removes) the WarpKM-Peer logon task. The task runs elevated (RunLevel Highest)
    /// only when this process is elevated and WarpKMWin.exe is installed under %ProgramFiles%;
    /// otherwise it runs with the user's normal rights (RunLevel Limited), see SEC-9. The task is
    /// written with %SystemRoot%\System32\schtasks.exe and a task XML file, not through PowerShell,
    /// so no module or profile from the user's folders is loaded into an elevated process.
    /// </summary>
    public static bool SetStartAtLogin(bool enable)
    {
        try
        {
            if (!enable)
                return RunSchtasks(new[] { "/Delete", "/TN", StartupTaskName, "/F" }, SchtasksChangeTimeoutMs);

            string exePath = ExecutablePath;
            bool elevated = IsElevated();
            bool runElevated = elevated && IsInAdminOnlyLocation(exePath);
            if (elevated && !runElevated)
                Log($"[startup] registering {StartupTaskName} without elevation: {exePath} is in a user-writable folder. " +
                    "Install WarpKMWin under %ProgramFiles%\\WarpKM to start it elevated at logon.");

            string xml = BuildStartupTaskXml(exePath, runElevated);
            string xmlPath = Path.Combine(Path.GetTempPath(), $"warpkm-task-{Guid.NewGuid():N}.xml");
            byte[] body = System.Text.Encoding.Unicode.GetPreamble().Concat(System.Text.Encoding.Unicode.GetBytes(xml)).ToArray();
            File.WriteAllBytes(xmlPath, body);
            try
            {
                // Reopened read-only without write or delete sharing and compared with what was
                // written, then held while schtasks reads it: nothing can swap the command line in
                // between.
                using var hold = new FileStream(xmlPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var check = new byte[body.Length + 1];
                int n = hold.ReadAtLeast(check, check.Length, throwOnEndOfStream: false);
                if (n != body.Length || !check.AsSpan(0, n).SequenceEqual(body))
                {
                    Log($"[startup] {StartupTaskName} not registered: the task file changed before it was read");
                    return false;
                }
                return RunSchtasks(new[] { "/Create", "/TN", StartupTaskName, "/XML", xmlPath, "/F" }, SchtasksChangeTimeoutMs);
            }
            finally
            {
                try { File.Delete(xmlPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log($"[startup] {StartupTaskName} not changed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Task Scheduler XML for the logon task: the same settings the PowerShell registration used
    /// (logon trigger for this user, no battery limits, no time limit, ignore a second instance,
    /// three restarts one minute apart).
    /// </summary>
    internal static string BuildStartupTaskXml(string exePath, bool runElevated)
    {
        string user;
        using (var id = WindowsIdentity.GetCurrent())
            user = id.User?.Value ?? id.Name;
        static string Esc(string v) => System.Security.SecurityElement.Escape(v) ?? "";
        return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Description>WarpKM tray at logon</Description></RegistrationInfo>
  <Triggers>
    <LogonTrigger><Enabled>true</Enabled><UserId>{Esc(user)}</UserId></LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{Esc(user)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>{(runElevated ? "HighestAvailable" : "LeastPrivilege")}</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Author"">
    <Exec><Command>{Esc(exePath)}</Command><Arguments>--tray</Arguments></Exec>
  </Actions>
</Task>
";
    }

    /// <summary>
    /// How long a task registration or removal may take. schtasks usually answers in well under a
    /// second, but the Task Scheduler service can stall for many seconds right after logon or under
    /// load, and a too-short cap reported failure for a task that was registered anyway (COR-34).
    /// </summary>
    private const int SchtasksChangeTimeoutMs = 30000;

    /// <summary>
    /// Registers or removes the logon task off the calling thread (the flyout must not freeze while
    /// schtasks runs) and returns whether the task is now installed.
    /// </summary>
    public static Task<bool> ApplyStartAtLoginAsync(bool enable) => Task.Run(() =>
    {
        bool ok = SetStartAtLogin(enable);
        return ok ? enable : IsScheduledTaskInstalled();
    });

    private static bool RunSchtasks(IList<string> args, int timeoutMs)
    {
        int? code = RunHiddenProcess(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args, timeoutMs, out string stdout, out string stderr);
        string verb = args.Count > 0 ? args[0] : "";
        if (code == null)
        {
            Log($"[startup] schtasks {verb} did not finish within {timeoutMs / 1000} s and was stopped");
            return false;
        }
        // /Query failing just means "not installed"; anything else is worth a log line.
        if (code != 0 && !verb.Equals("/Query", StringComparison.OrdinalIgnoreCase))
        {
            string detail = (stderr.Trim().Length > 0 ? stderr : stdout).Trim().ReplaceLineEndings(" ");
            Log($"[startup] schtasks {verb} failed (exit {code}): {detail}");
        }
        return code == 0;
    }

    /// <summary>
    /// Runs <paramref name="exe"/> without a window and returns its exit code, or null when it could
    /// not be started or did not exit within <paramref name="timeoutMs"/> (it is then killed).
    /// The exit code is only read after the process has exited, so a slow process never surfaces
    /// as an InvalidOperationException.
    /// </summary>
    internal static int? RunHiddenProcess(string exe, IEnumerable<string> args, int timeoutMs, out string stdout, out string stderr)
    {
        stdout = "";
        stderr = "";
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p == null) return null;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            try { p.WaitForExit(2000); } catch { }
            return null;
        }
        p.WaitForExit(); // drains the redirected streams
        stdout = outTask.Wait(1000) ? outTask.Result : "";
        stderr = errTask.Wait(1000) ? errTask.Result : "";
        return p.ExitCode;
    }

    private const string WinGetPlatformTools = "Google.PlatformTools_Microsoft.Winget.Source_8wekyb3d8bbwe";

    public static string? FindAdbExecutable() => FindAdbExecutable(out _);

    /// <summary>
    /// The absolute path of adb.exe, or null. Never a bare name (which Windows would resolve from
    /// the application and current directories) and never a .cmd/.bat wrapper. An elevated
    /// WarpKMWin only accepts an adb.exe under %ProgramFiles% (SEC-9); <paramref name="refused"/>
    /// then names the user-writable copy it skipped, if any.
    /// </summary>
    public static string? FindAdbExecutable(out string? refused)
    {
        refused = null;
        bool elevated = IsElevated();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new List<string>
        {
            Path.Combine(programFiles, "WinGet", "Packages", WinGetPlatformTools, "platform-tools", "adb.exe"),
            Path.Combine(programFiles, "Android", "platform-tools", "adb.exe"),
            Path.Combine(home, "AppData", "Local", "Microsoft", "WinGet", "Packages", WinGetPlatformTools, "platform-tools", "adb.exe"),
            Path.Combine(home, "AppData", "Local", "Android", "Sdk", "platform-tools", "adb.exe"),
        };
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = entry.Trim().Trim('"');
            // Relative PATH entries would resolve against the current directory.
            if (dir.Length == 0 || !Path.IsPathFullyQualified(dir)) continue;
            candidates.Add(Path.Combine(dir, "adb.exe"));
        }
        foreach (var c in candidates)
        {
            string full;
            try { full = Path.GetFullPath(c); }
            catch { continue; }
            if (!File.Exists(full)) continue;
            if (elevated && !IsInAdminOnlyLocation(full))
            {
                refused ??= full;
                continue;
            }
            return full;
        }
        return null;
    }

    /// <summary>
    /// Bootstraps warpkm-android over adb (SEC-5, SEC-16). Every peer IP must be an IP literal
    /// (PeerAddress); the launch is refused otherwise, because the peer list ends up in the shell
    /// command adb runs on the phone. adb is always started directly with an argument list, never
    /// through cmd.exe. Only the device named by AndroidSerial is used, WarpKMWin never opens a
    /// legacy (unencrypted) adb-over-TCP connection, and only a warpkm-android whose SHA-256 equals
    /// AndroidBinarySha256 is pushed and started; the hash is checked again on the phone.
    /// </summary>
    public static Task<bool> StartPixelPeerDaemonAsync(string macLanIp, string macTsIp, string pairingSecret, string androidSerial, string androidBinarySha256, bool clipboardBridge = false)
    {
        return Task.Run(() =>
        {
            try
            {
                var ips = new[] { ("LanPeerIp", macLanIp), ("TailscalePeerIp", macTsIp) };
                foreach (var (field, value) in ips)
                {
                    if (!PeerAddress.IsValidOrEmpty(value))
                    {
                        Log($"[pixel] StartPeer refused: {field} is not an IP address");
                        return false;
                    }
                }
                macLanIp = PeerAddress.Normalize(macLanIp)!;
                macTsIp = PeerAddress.Normalize(macTsIp)!;

                string wantSerial = (androidSerial ?? "").Trim();
                if (!PeerAddress.IsSafeAdbSerial(wantSerial))
                {
                    Log(wantSerial.Length == 0
                        ? "[pixel] StartPeer refused: AndroidSerial is not set in config.json. Run \"adb devices\" and set AndroidSerial to the phone's serial."
                        : "[pixel] StartPeer refused: AndroidSerial holds characters other than [A-Za-z0-9._:-]");
                    return false;
                }
                string? wantHash = PeerAddress.NormalizeSha256(androidBinarySha256);
                if (wantHash == null)
                {
                    Log("[pixel] StartPeer refused: AndroidBinarySha256 is not set to 64 hex digits in config.json. " +
                        $"Set it to the SHA-256 of the warpkm-android build you trust (Get-FileHash -Algorithm SHA256 {AndroidBinaryCandidates()[0]}).");
                    return false;
                }

                string? adb = FindAdbExecutable(out string? refusedAdb);
                if (string.IsNullOrEmpty(adb))
                {
                    Log(refusedAdb != null
                        ? $"[pixel] StartPeer: WarpKMWin is elevated and only runs adb.exe from %ProgramFiles%; {refusedAdb} is in a user-writable folder. " +
                          "Install Android Platform-Tools under %ProgramFiles% (for example winget install Google.PlatformTools --scope machine) or run WarpKMWin without elevation."
                        : "[pixel] StartPeer: adb.exe not found (Android Platform-Tools)");
                    return false;
                }

                string serial = ResolveAdbSerial(adb, wantSerial);
                if (string.IsNullOrEmpty(serial))
                {
                    Log("[pixel] StartPeer: the AndroidSerial device is not online in adb. Connect it over USB or paired " +
                        "wireless debugging (adb pair); WarpKMWin does not use legacy adb tcpip connections.");
                    return false;
                }

                string? localBin = null;
                foreach (var cand in AndroidBinaryCandidates())
                {
                    if (!File.Exists(cand)) continue;
                    string got = ComputeFileSha256(cand);
                    if (got == wantHash) { localBin = cand; break; }
                    Log($"[pixel] StartPeer: skipping {cand}: its SHA-256 {got} does not match AndroidBinarySha256");
                }

                RunProcessCapture(adb, new[] { "-s", serial, "shell", "pkill -x warpkm-android 2>/dev/null || true" }, 4000);
                if (localBin != null)
                {
                    RunProcessCapture(adb, new[] { "-s", serial, "push", localBin, RemoteAndroidBinary }, 15000);
                }
                string remoteHash = ParseSha256Output(RunProcessCapture(adb, new[] { "-s", serial, "shell", $"sha256sum {RemoteAndroidBinary} 2>/dev/null" }, 8000)) ?? "";
                if (remoteHash != wantHash)
                {
                    RunProcessCapture(adb, new[] { "-s", serial, "shell", $"rm -f {RemoteAndroidBinary}" }, 4000);
                    Log(localBin == null
                        ? "[pixel] StartPeer refused: no warpkm-android matching AndroidBinarySha256 was found to push, and the copy on the phone does not match it"
                        : "[pixel] StartPeer refused: the warpkm-android on the phone does not match AndroidBinarySha256 after the push; it was removed");
                    return false;
                }

                string localLan = GetLocalLanIpv4() ?? "";
                string localTs = GetLocalTailscaleIpv4() ?? "";
                var peerList = new List<string>();
                if (!string.IsNullOrWhiteSpace(macLanIp)) peerList.Add($"lan:{macLanIp}:48890");
                if (!string.IsNullOrWhiteSpace(macTsIp)) peerList.Add($"ts:{macTsIp}:48890");
                if (!string.IsNullOrWhiteSpace(localLan)) peerList.Add($"lan:{localLan}:48890");
                if (!string.IsNullOrWhiteSpace(localTs)) peerList.Add($"ts:{localTs}:48890");
                string peersArg = string.Join(",", peerList.Distinct(StringComparer.OrdinalIgnoreCase));
                if (!PeerAddress.IsSafePeersArg(peersArg))
                {
                    Log("[pixel] StartPeer refused: the peer list holds characters other than [0-9a-z.:,]");
                    return false;
                }

                // The pairing secret travels as a file (pushed, then chmod 600) rather than on a command
                // line, where other processes on either device could read it.
                const string remoteSecret = "/data/local/tmp/warpkm-pairing.secret";
                string secretArg = "";
                if (!string.IsNullOrWhiteSpace(pairingSecret))
                {
                    string tmpSecret = Path.GetTempFileName();
                    try
                    {
                        File.WriteAllText(tmpSecret, pairingSecret.Trim());
                        RunProcessCapture(adb, new[] { "-s", serial, "push", tmpSecret, remoteSecret }, 15000);
                    }
                    finally
                    {
                        try { File.Delete(tmpSecret); } catch { }
                    }
                    RunProcessCapture(adb, new[] { "-s", serial, "shell", $"chmod 600 {remoteSecret}" }, 4000);
                    secretArg = $"-pairing-secret-file {remoteSecret} ";
                }
                else
                {
                    RunProcessCapture(adb, new[] { "-s", serial, "shell", $"rm -f {remoteSecret}" }, 4000);
                }

                // The clipboard bridge hands synced text to a third-party app, so it is opt-in (SEC-18).
                string clipEnv = clipboardBridge ? "WARPKM_ANDROID_CLIPBOARD_BRIDGE=1 " : "";
                // The hash is checked once more in the same shell command that starts the daemon.
                string launchCmd = $"[ \"$(sha256sum {RemoteAndroidBinary} 2>/dev/null | cut -d ' ' -f 1)\" = {wantHash} ] && " +
                                   $"chmod 755 {RemoteAndroidBinary} && {clipEnv}setsid {RemoteAndroidBinary} -listen :48890 -peers {peersArg} -role client {secretArg}-log /data/local/tmp/warpkm-android.log </dev/null >/dev/null 2>&1 &";
                RunProcessCapture(adb, new[] { "-s", serial, "shell", launchCmd }, 5000);
                // The shell returns as soon as the daemon is backgrounded, even when it dies at once
                // (for example when /dev/uhid cannot be opened), so check that it is still running.
                string pids = RunProcessCapture(adb, new[] { "-s", serial, "shell", DaemonRunningCheck }, 8000);
                if (!IsDaemonRunningOutput(pids))
                {
                    Log($"[pixel] StartPeer: warpkm-android exited right after it was started on {serial}; see /data/local/tmp/warpkm-android.log on the phone");
                    return false;
                }
                Log($"[pixel] StartPeer launched on {serial} (peers={peersArg})");
                return true;
            }
            catch (Exception ex)
            {
                Log($"[pixel] StartPeer error: {ex.Message}");
                return false;
            }
        });
    }

    private const string RemoteAndroidBinary = "/data/local/tmp/warpkm-android";
    private const string AdbTlsService = "_adb-tls-connect._tcp";

    /// <summary>Prints "running" once warpkm-android has been up for a second, "stopped" otherwise.</summary>
    private const string DaemonRunningCheck = "sleep 1; if pidof warpkm-android >/dev/null 2>&1; then echo running; else echo stopped; fi";

    internal static bool IsDaemonRunningOutput(string output) =>
        (output ?? "").Split('\n').Any(l => l.Trim() == "running");

    /// <summary>
    /// Where a warpkm-android build is looked for, in order: the per-user install location
    /// (~/.warpkm/warpkm-android), next to WarpKMWin.exe, then the repo's dist/ when WarpKMWin runs
    /// from windows/WarpKMWin/publish of a clone (wherever that clone lives). Each is used only if
    /// its hash matches AndroidBinarySha256 (COR-11: no fixed source-tree path in the profile).
    /// </summary>
    internal static string[] AndroidBinaryCandidates() => new[]
    {
        WarpConfig.AndroidBinaryPath,
        Path.Combine(AppContext.BaseDirectory, "warpkm-android"),
        Path.Combine(AppContext.BaseDirectory, "Assets", "warpkm-android"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "dist", "warpkm-android")),
    };

    internal static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>The digest from "sha256sum FILE" output ("&lt;hex&gt;  FILE"), or null.</summary>
    internal static string? ParseSha256Output(string output)
    {
        var first = (output ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return PeerAddress.NormalizeSha256(first);
    }

    /// <summary>
    /// The serial to pass to adb -s for the configured device, or "" when it is not online. A paired
    /// wireless-debugging device configured by its mDNS name ("adb-XXXX._adb-tls-connect._tcp") is
    /// connected through the matching _adb-tls-connect advertisement, which is TLS-only. Nothing else
    /// is ever connected: no other device and no legacy adb tcpip port.
    /// </summary>
    private static string ResolveAdbSerial(string adb, string wantSerial)
    {
        if (IsAdbDeviceOnline(RunProcessCapture(adb, new[] { "devices" }, 3000), wantSerial)) return wantSerial;
        string? endpoint = FindTlsEndpointForSerial(RunProcessCapture(adb, new[] { "mdns", "services" }, 3000), wantSerial);
        if (endpoint == null) return "";
        RunProcessCapture(adb, new[] { "connect", endpoint }, 3000);
        string devices = RunProcessCapture(adb, new[] { "devices" }, 3000);
        if (IsAdbDeviceOnline(devices, wantSerial)) return wantSerial;
        return IsAdbDeviceOnline(devices, endpoint) ? endpoint : "";
    }

    /// <summary>True when "adb devices" output lists <paramref name="serial"/> in the "device" state.</summary>
    internal static bool IsAdbDeviceOnline(string devicesOutput, string serial)
    {
        foreach (var line in (devicesOutput ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
            var cols = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length >= 2 && string.Equals(cols[0], serial, StringComparison.Ordinal) && cols[1].Equals("device", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// For a serial of the form "INSTANCE._adb-tls-connect._tcp", the "host:port" that the
    /// _adb-tls-connect advertisement with that instance name points at in "adb mdns services"
    /// output; null for any other serial or when no such advertisement exists.
    /// </summary>
    internal static string? FindTlsEndpointForSerial(string mdnsOutput, string serial)
    {
        string suffix = "." + AdbTlsService;
        if (string.IsNullOrEmpty(serial) || !serial.EndsWith(suffix, StringComparison.Ordinal)) return null;
        string instance = serial[..^suffix.Length];
        if (instance.Length == 0) return null;
        foreach (var line in (mdnsOutput ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 3 || !string.Equals(cols[0], instance, StringComparison.Ordinal)) continue;
            if (!cols[1].TrimEnd('.').Equals(AdbTlsService, StringComparison.Ordinal)) continue;
            int colon = cols[2].LastIndexOf(':');
            if (colon <= 0) continue;
            string host = cols[2][..colon];
            string port = cols[2][(colon + 1)..];
            if (!PeerAddress.IsSafeHost(host) || !int.TryParse(port, System.Globalization.NumberStyles.None, null, out int p) || p < 1 || p > 65535) continue;
            return $"{host}:{p}";
        }
        return null;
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

    /// <summary>
    /// Runs <paramref name="exe"/> directly with an argument list (no shell, no cmd.exe), so no
    /// argument is ever re-parsed on this machine.
    /// </summary>
    private static string RunProcessCapture(string exe, IEnumerable<string> args, int timeoutMs)
    {
        try
        {
            if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                Log($"[adb] refusing to run a batch file: {exe}");
                return "";
            }
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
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
}

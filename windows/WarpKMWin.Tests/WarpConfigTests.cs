using System.IO;
using System.Text.Json.Nodes;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Tests that change process-wide environment variables; they never run in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvironmentSerial
{
    public const string Name = "environment";
}

/// <summary>
/// config.json round trips (docs/config.md). Every test points WARPKM_CONFIG_PATH and WARPKM_LOG_PATH
/// into a fresh temporary folder, so the user's real config and log are never touched.
/// </summary>
[Collection(EnvironmentSerial.Name)]
public sealed class WarpConfigTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;
    private readonly string? _oldConfig;
    private readonly string? _oldLog;

    public WarpConfigTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "warpkm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "config.json");
        _oldConfig = Environment.GetEnvironmentVariable("WARPKM_CONFIG_PATH");
        _oldLog = Environment.GetEnvironmentVariable("WARPKM_LOG_PATH");
        Environment.SetEnvironmentVariable("WARPKM_CONFIG_PATH", _path);
        Environment.SetEnvironmentVariable("WARPKM_LOG_PATH", Path.Combine(_dir, "warpkm-win.log"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("WARPKM_CONFIG_PATH", _oldConfig);
        Environment.SetEnvironmentVariable("WARPKM_LOG_PATH", _oldLog);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void PathsFollowTheEnvironment()
    {
        Assert.Equal(_path, WarpConfig.ConfigPath);
        Assert.Equal(Path.Combine(_dir, "warpkm-win.log"), WarpConfig.LogPath);
    }

    [Fact]
    public void ExampleConfigLoadsAndSavesWithoutLosingKeys()
    {
        string example = RepoFiles.ReadText("config", "config.example.json");
        var original = JsonNode.Parse(example)!.AsObject();
        original["FutureKey"] = new JsonObject { ["nested"] = 42 };
        File.WriteAllText(_path, original.ToJsonString());

        var cfg = WarpConfig.Load();
        Assert.False(cfg.LoadFailed);
        Assert.Equal((string)original["LocalName"]!, cfg.LocalName);
        Assert.Equal((bool)original["ClipboardSync"]!, cfg.ClipboardSync);
        Assert.Equal(EdgePortal.DefaultMac, cfg.MacPortal);

        cfg.ClipboardSync = !cfg.ClipboardSync;
        Assert.True(cfg.Save());

        var saved = JsonNode.Parse(File.ReadAllText(_path))!.AsObject();
        Assert.Equal(42, (int)saved["FutureKey"]!["nested"]!);
        Assert.Equal(cfg.ClipboardSync, (bool)saved["ClipboardSync"]!);
        Assert.Equal(1, (int)saved["config_version"]!);
        foreach (var (key, _) in original)
        {
            Assert.True(saved.Any(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)),
                $"key {key} was dropped by Save");
        }
        Assert.True(File.Exists(_path + ".bak"), "the previous file was not kept as config.json.bak");

        var again = WarpConfig.Load();
        Assert.Equal(cfg.ClipboardSync, again.ClipboardSync);
        Assert.Equal(cfg.LocalName, again.LocalName);
    }

    [Fact]
    public void CorruptFileIsNeverOverwritten()
    {
        const string broken = "{ \"LocalName\": \"desk-pc\", ";
        File.WriteAllText(_path, broken);

        var cfg = WarpConfig.Load();
        Assert.True(cfg.LoadFailed);
        Assert.NotNull(WarpConfig.ConfigProblem);
        cfg.ClipboardSync = false;
        Assert.False(cfg.Save());
        Assert.Equal(broken, File.ReadAllText(_path));

        // A config loaded while the file was fine is not written over a file broken since.
        File.WriteAllText(_path, "{}");
        var good = WarpConfig.Load();
        Assert.False(good.LoadFailed);
        File.WriteAllText(_path, broken);
        Assert.False(good.Save());
        Assert.Equal(broken, File.ReadAllText(_path));
    }

    [Fact]
    public void UnknownEnumValueFallsBackToDefault()
    {
        File.WriteAllText(_path, "{ \"Role\": \"Overlord\", \"Transport\": \"Usb4\" }");
        var cfg = WarpConfig.Load();
        Assert.False(cfg.LoadFailed);
        Assert.Equal(new WarpConfig().Role, cfg.Role);
        Assert.Equal(TransportPreference.Usb4, cfg.Transport);
    }

    [Fact]
    public void MissingFileGivesDefaultsAndSaveCreatesIt()
    {
        var cfg = WarpConfig.Load();
        Assert.False(cfg.LoadFailed);
        Assert.True(cfg.Save());
        var saved = JsonNode.Parse(File.ReadAllText(_path))!.AsObject();
        Assert.Equal(1, (int)saved["config_version"]!);
        Assert.False(File.Exists(_path + ".bak"));
    }
}

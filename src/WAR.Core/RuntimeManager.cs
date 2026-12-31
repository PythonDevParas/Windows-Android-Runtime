using System.Text.Json;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Core;

/// <summary>
/// Loads WAR configuration, selects the active IAndroidRuntime adapter,
/// checks host resources, and manages runtime lifecycle health.
/// </summary>
public sealed class RuntimeManager
{
    private readonly Logger _logger;
    private readonly WarConfig _config;
    private readonly IAndroidRuntime _runtime;

    public WarConfig Config => _config;
    public IAndroidRuntime ActiveRuntime => _runtime;

    public RuntimeManager(Logger logger, WarConfig? config = null, IAndroidRuntime? customAdapter = null)
    {
        _logger = logger;
        _config = config ?? LoadConfig(logger);
        _runtime = customAdapter ?? CreateAdapter(_config, logger);
    }

    public HostSystemInfo QueryHostInfo()
    {
        var det = _runtime.DetectRuntime();
        var probePath = det.DataDirectoryPath
                        ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return NativeBridge.GetHostSystemInfo(probePath);
    }

    public RuntimeStatusSnapshot GetStatus() => _runtime.GetRuntimeStatus();

    public static string GetConfigPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAR", "config.json");

    public static WarConfig LoadConfig(Logger logger)
    {
        var path = GetConfigPath();
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<WarConfig>(json);
                if (cfg is not null) return cfg;
            }
        }
        catch (Exception ex)
        {
            logger.Warn("RuntimeManager", $"Could not load config from '{path}', using defaults: {ex.Message}");
        }
        return new WarConfig();
    }

    public static void SaveConfig(WarConfig config)
    {
        var path = GetConfigPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    public static void SaveDefaultConfigIfMissing(WarConfig config)
    {
        if (File.Exists(GetConfigPath())) return;
        SaveConfig(config);
    }

    private static IAndroidRuntime CreateAdapter(WarConfig config, Logger logger) =>
        config.RuntimeId.ToLowerInvariant() switch
        {
            "tinydroid" => new TinydroidRuntimeAdapter(config, logger),
            _ => throw new NotSupportedException($"Unsupported runtime adapter '{config.RuntimeId}'.")
        };
}

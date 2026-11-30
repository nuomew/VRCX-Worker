using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace VRCX.Desktop.Shared;

/// <summary>
/// Persists shared Desktop + SyncPlugin configuration encrypted at rest via Windows DPAPI
/// (`DataProtectionScope.CurrentUser`) under `%LocalAppData%\VRCX-Desktop\`.
/// </summary>
public sealed class DesktopConfigStore
{
    public const string PluginMutexName = @"Local\VRCX.SyncPlugin.Singleton";
    public const string PluginSyncNowEventName = @"Local\VRCX.SyncPlugin.SyncNow";
    public const string PluginConfigReloadEventName = @"Local\VRCX.SyncPlugin.ConfigReload";
    public const string PluginShutdownEventName = @"Local\VRCX.SyncPlugin.Shutdown";
    public const string DesktopMutexName = @"Local\VRCX.Desktop.Singleton";
    public const string DesktopShowWindowEventName = @"Local\VRCX.Desktop.ShowWindow";

    public string DataDirectory { get; }
    public string RssCacheDirectory { get; }
    public string PluginStateDirectory { get; }

    private readonly string _configPath;
    private readonly string _statusPath;
    private readonly object _ioLock = new();

    public DesktopConfigStore(string? customDataDir = null)
    {
        DataDirectory = string.IsNullOrWhiteSpace(customDataDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRCX-Desktop")
            : customDataDir;
        Directory.CreateDirectory(DataDirectory);
        RssCacheDirectory = Path.Combine(DataDirectory, "rss-cache");
        PluginStateDirectory = Path.Combine(DataDirectory, "sync-state");
        Directory.CreateDirectory(RssCacheDirectory);
        Directory.CreateDirectory(PluginStateDirectory);
        _configPath = Path.Combine(DataDirectory, "desktop-config.dpapi");
        _statusPath = Path.Combine(DataDirectory, "plugin-status.json");
    }

    public DesktopConfig LoadConfig()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(_configPath))
                {
                    return new DesktopConfig();
                }
                byte[] raw = File.ReadAllBytes(_configPath);
                byte[] plain = UnprotectBytes(raw);
                DesktopConfig cfg = JsonConvert.DeserializeObject<DesktopConfig>(Encoding.UTF8.GetString(plain)) ?? new DesktopConfig();
                cfg.SyncMode = DesktopSyncModes.Normalize(cfg.SyncMode);
                cfg.GameLogViewMode = string.Equals(cfg.GameLogViewMode?.Trim(), "sessions", StringComparison.OrdinalIgnoreCase) ? "sessions" : "table";
                return cfg;
            }
            catch
            {
                return new DesktopConfig();
            }
        }
    }

    public void SaveConfig(DesktopConfig config)
    {
        config.SyncMode = DesktopSyncModes.Normalize(config.SyncMode);
        config.GameLogViewMode = string.Equals(config.GameLogViewMode?.Trim(), "sessions", StringComparison.OrdinalIgnoreCase) ? "sessions" : "table";
        config.EnsureDeviceId();
        string json = JsonConvert.SerializeObject(config, Formatting.Indented);
        byte[] cipher = ProtectBytes(Encoding.UTF8.GetBytes(json));
        AtomicWriteBytes(_configPath, cipher);
    }

    public SyncPluginRuntimeStatus LoadPluginStatus()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(_statusPath))
                {
                    return new SyncPluginRuntimeStatus();
                }
                string text = File.ReadAllText(_statusPath, Encoding.UTF8);
                return JsonConvert.DeserializeObject<SyncPluginRuntimeStatus>(text) ?? new SyncPluginRuntimeStatus();
            }
            catch
            {
                return new SyncPluginRuntimeStatus();
            }
        }
    }

    public void SavePluginStatus(SyncPluginRuntimeStatus status)
    {
        status.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
        string json = JsonConvert.SerializeObject(status, Formatting.Indented);
        AtomicWriteBytes(_statusPath, Encoding.UTF8.GetBytes(json));
    }

    private void AtomicWriteBytes(string targetPath, byte[] bytes)
    {
        lock (_ioLock)
        {
            string tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, targetPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
                throw;
            }
        }
    }

    private static byte[] ProtectBytes(byte[] plain)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        return plain;
    }

    private static byte[] UnprotectBytes(byte[] protectedBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        return protectedBytes;
    }
}

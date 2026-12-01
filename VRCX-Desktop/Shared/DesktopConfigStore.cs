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
    public const string StandaloneAgentMutexName = @"Local\VRCX.CloudAgent.SingleInstance";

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

    public DateTime GetConfigLastWriteTimeUtc()
    {
        try
        {
            return File.Exists(_configPath) ? File.GetLastWriteTimeUtc(_configPath) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    public DateTime GetStatusLastWriteTimeUtc()
    {
        try
        {
            return File.Exists(_statusPath) ? File.GetLastWriteTimeUtc(_statusPath) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>
    /// Detects whether the standalone VRCXD companion (`VRCX-Agent`) is currently active on this machine.
    /// </summary>
    public static bool IsStandaloneAgentRunning()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            if (System.Threading.Mutex.TryOpenExisting(StandaloneAgentMutexName, out System.Threading.Mutex? existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch
        {
            // Ignore restricted desktop session errors
        }
        return false;
    }

    private static readonly object StandaloneSummaryCacheLock = new();
    private static DateTime _cachedAgentCfgWriteUtc = DateTime.MinValue;
    private static string _cachedAgentCloudUrl = string.Empty;
    private static string _cachedAgentDeviceId = string.Empty;
    private static bool _cachedAgentSummaryOk;

    /// <summary>
    /// Best-effort read-only lookup of the standalone VRCXD companion's CloudUrl &amp; DeviceId under the
    /// same Windows user profile so Desktop/SyncPlugin can identify the local PC and yield cleanly without
    /// duplicating log uploads, WebSocket sessions, or OSC port bindings. Never exposes secrets.
    /// Cached by file LastWriteTimeUtc so 3s loops do not repeatedly invoke DPAPI decryption.
    /// </summary>
    public static bool TryReadStandaloneAgentSummary(out string cloudUrl, out string deviceId)
    {
        cloudUrl = string.Empty;
        deviceId = string.Empty;
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return false;
            }
            string agentCfgPath = Path.Combine(localAppData, "VRCX-Agent", "agent-config.dpapi");
            if (!File.Exists(agentCfgPath))
            {
                lock (StandaloneSummaryCacheLock)
                {
                    _cachedAgentCfgWriteUtc = DateTime.MinValue;
                    _cachedAgentCloudUrl = string.Empty;
                    _cachedAgentDeviceId = string.Empty;
                    _cachedAgentSummaryOk = false;
                }
                return false;
            }
            DateTime writeUtc = File.GetLastWriteTimeUtc(agentCfgPath);
            lock (StandaloneSummaryCacheLock)
            {
                if (writeUtc != DateTime.MinValue && writeUtc == _cachedAgentCfgWriteUtc)
                {
                    cloudUrl = _cachedAgentCloudUrl;
                    deviceId = _cachedAgentDeviceId;
                    return _cachedAgentSummaryOk;
                }
            }
            byte[] cipher = File.ReadAllBytes(agentCfgPath);
            byte[] plain = UnprotectBytes(cipher);
            var obj = Newtonsoft.Json.Linq.JObject.Parse(Encoding.UTF8.GetString(plain));
            string parsedUrl = (obj.Value<string>("CloudUrl") ?? string.Empty).Trim();
            string parsedDevId = (obj.Value<string>("DeviceId") ?? string.Empty).Trim();
            bool ok = !string.IsNullOrWhiteSpace(parsedUrl) || !string.IsNullOrWhiteSpace(parsedDevId);
            lock (StandaloneSummaryCacheLock)
            {
                _cachedAgentCfgWriteUtc = writeUtc;
                _cachedAgentCloudUrl = parsedUrl;
                _cachedAgentDeviceId = parsedDevId;
                _cachedAgentSummaryOk = ok;
            }
            cloudUrl = parsedUrl;
            deviceId = parsedDevId;
            return ok;
        }
        catch
        {
            cloudUrl = string.Empty;
            deviceId = string.Empty;
            return false;
        }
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

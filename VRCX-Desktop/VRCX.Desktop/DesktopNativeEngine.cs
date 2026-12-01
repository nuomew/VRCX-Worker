using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Agent.Platform;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop;

/// <summary>
/// True native Windows desktop capabilities for `VRCX.Desktop`:
/// - Local Discord Rich Presence (reusing upstream `desktop/Dotnet/Discord.cs`)
/// - Instant local VRChat / SteamVR process monitoring & direct `vrchat://launch?...` execution
/// - Local VRChat cache size calculation & safe cache cleanup
/// - Direct Windows Explorer folder opening (VRChat logs, photos, cache, VRCX Desktop data)
/// </summary>
public sealed class DesktopNativeEngine : IDisposable
{
    private static readonly Regex SafeVrcLaunchRegex = new(
        @"^vrchat://launch\?[A-Za-z0-9_~().&=%:-]{5,480}$",
        RegexOptions.Compiled);
    private static readonly Regex SafeCacheSegmentRegex = new(
        @"^[A-Za-z0-9_.-]{1,128}$",
        RegexOptions.Compiled);

    private readonly DesktopConfigStore _configStore;
    private Action<string, object?>? _windowActionCallback;
    private readonly object _procLock = new();
    private readonly Dictionary<int, DateTimeOffset> _pidStartCache = new();
    private DateTimeOffset? _vrcStartedAtUtc;
    private DateTimeOffset? _steamStartedAtUtc;
    private long _cachedCacheBytes;
    private DateTimeOffset _lastCacheScanUtc = DateTimeOffset.MinValue;
    private int _disposed;
#if HAS_DESKTOP_DISCORD
    private bool _discordInitialized;
#endif

    public DesktopNativeEngine(DesktopConfigStore configStore, Action<string, object?>? windowActionCallback = null)
    {
        _configStore = configStore;
        _windowActionCallback = windowActionCallback;
    }

    public void SetWindowActionCallback(Action<string, object?>? callback)
    {
        _windowActionCallback = callback;
    }

    public JObject ProbeLocalGameState(bool forceCacheScan = false, CancellationToken ct = default)
    {
        bool vrcRunning = false;
        bool steamRunning = false;
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        DateTimeOffset? vrcStartedSnap;
        DateTimeOffset? steamStartedSnap;

        if (!ct.IsCancellationRequested && OperatingSystem.IsWindows())
        {
            // Single Win32 CreateToolhelp32Snapshot scan replaces 3 repeated Process.GetProcessesByName allocations.
            (List<int> vrcPids, List<int> steamPids) = LocalProcessMonitor.ScanTargetProcessIds();
            vrcRunning = vrcPids.Count > 0;
            steamRunning = steamPids.Count > 0;

            List<DateTimeOffset> vrcStarts = ResolveCachedPidStartTimes(vrcPids, ct);
            List<DateTimeOffset> steamStarts = ResolveCachedPidStartTimes(steamPids, ct);

            lock (_procLock)
            {
                if (_pidStartCache.Count > 0)
                {
                    var activePids = new HashSet<int>(vrcPids);
                    foreach (int pid in steamPids) activePids.Add(pid);
                    var stalePids = new List<int>();
                    foreach (int pid in _pidStartCache.Keys)
                    {
                        if (!activePids.Contains(pid)) stalePids.Add(pid);
                    }
                    foreach (int pid in stalePids) _pidStartCache.Remove(pid);
                }

                _vrcStartedAtUtc = vrcRunning
                    ? LiveAgentState.SelectEarliestStartTimeUtc(vrcStarts, _vrcStartedAtUtc, nowUtc)
                    : null;
                _steamStartedAtUtc = steamRunning
                    ? LiveAgentState.SelectEarliestStartTimeUtc(steamStarts, _steamStartedAtUtc, nowUtc)
                    : null;
                vrcStartedSnap = _vrcStartedAtUtc;
                steamStartedSnap = _steamStartedAtUtc;
            }
        }
        else
        {
            lock (_procLock)
            {
                vrcStartedSnap = _vrcStartedAtUtc;
                steamStartedSnap = _steamStartedAtUtc;
            }
        }

        long cacheBytes = ct.IsCancellationRequested
            ? _cachedCacheBytes
            : GetVrchatCacheSizeBytes(forceCacheScan, ct);
        return new JObject
        {
            ["vrcRunning"] = vrcRunning,
            ["vrcStartedAt"] = vrcStartedSnap?.ToString("O") ?? string.Empty,
            ["steamVrRunning"] = steamRunning,
            ["steamVrStartedAt"] = steamStartedSnap?.ToString("O") ?? string.Empty,
            ["cacheSizeBytes"] = cacheBytes,
            ["cacheLocation"] = ResolveVrchatCacheDirectory()
        };
    }

    public (bool Ok, string Message) LaunchVrchat(string? rawLaunchUrl, bool desktopMode, string? extraLaunchArgs = null)
    {
        string launchUrl = (rawLaunchUrl ?? string.Empty).Trim();
        if (!SafeVrcLaunchRegex.IsMatch(launchUrl) || !launchUrl.Contains("id=wrld_", StringComparison.Ordinal))
        {
            return (false, "Invalid vrchat://launch URL.");
        }
        if (!OperatingSystem.IsWindows())
        {
            return (true, "Non-Windows stub launch accepted.");
        }
        try
        {
            string extra = (extraLaunchArgs ?? string.Empty).Trim();
            if (desktopMode || !string.IsNullOrEmpty(extra))
            {
                string? exePath = ResolveVrchatExeFromRegistry();
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        UseShellExecute = false
                    };
                    psi.ArgumentList.Add(launchUrl);
                    if (desktopMode)
                    {
                        psi.ArgumentList.Add("--no-vr");
                    }
                    if (!string.IsNullOrEmpty(extra))
                    {
                        foreach (string arg in SplitSafeArgs(extra))
                        {
                            psi.ArgumentList.Add(arg);
                        }
                    }
                    Process.Start(psi);
                    return (true, desktopMode ? "Launched VRChat in Desktop mode (--no-vr)." : "Launched VRChat with custom launch options.");
                }
            }

            Process.Start(new ProcessStartInfo(launchUrl) { UseShellExecute = true });
            return (true, "Launched VRChat URI.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static IEnumerable<string> SplitSafeArgs(string raw)
    {
        foreach (string token in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string clean = token.Trim();
            if (clean.Length > 0 && clean.Length <= 128 && !clean.Contains('\r') && !clean.Contains('\n'))
            {
                yield return clean;
            }
        }
    }

    private List<DateTimeOffset> ResolveCachedPidStartTimes(List<int> pids, CancellationToken ct)
    {
        var starts = new List<DateTimeOffset>(pids.Count);
        foreach (int pid in pids)
        {
            if (ct.IsCancellationRequested) break;
            DateTimeOffset? cached;
            lock (_procLock)
            {
                cached = _pidStartCache.TryGetValue(pid, out DateTimeOffset dt) ? dt : null;
            }
            if (cached.HasValue)
            {
                starts.Add(cached.Value);
                continue;
            }
            try
            {
                using Process p = Process.GetProcessById(pid);
                var startUtc = new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero);
                lock (_procLock)
                {
                    _pidStartCache[pid] = startUtc;
                }
                starts.Add(startUtc);
            }
            catch { /* ignore exited or restricted process */ }
        }
        return starts;
    }

    public (bool Ok, int ClosedCount) QuitVrchat()
    {
        if (!OperatingSystem.IsWindows()) return (true, 0);
        int closed = 0;
        (List<int> vrcPids, _) = LocalProcessMonitor.ScanTargetProcessIds();
        foreach (int pid in vrcPids)
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                if (p.CloseMainWindow()) closed++;
            }
            catch { /* ignore */ }
        }
        return (true, closed);
    }

    public long GetVrchatCacheSizeBytes(bool forceRefresh = false, CancellationToken ct = default)
    {
        lock (_procLock)
        {
            if (!forceRefresh && (DateTimeOffset.UtcNow - _lastCacheScanUtc) < TimeSpan.FromMinutes(5))
            {
                return _cachedCacheBytes;
            }
        }
        long total = ComputeDirectorySizeSafe(ResolveVrchatCacheDirectory(), ct);
        if (!ct.IsCancellationRequested)
        {
            lock (_procLock)
            {
                _cachedCacheBytes = total;
                _lastCacheScanUtc = DateTimeOffset.UtcNow;
            }
        }
        return total;
    }

    public (bool Ok, string Message, long RemainingBytes) ClearVrchatCache(string? scope, string? itemId, string? variant)
    {
        string cacheRoot = ResolveVrchatCacheDirectory();
        if (string.IsNullOrWhiteSpace(cacheRoot) || !Directory.Exists(cacheRoot))
        {
            return (true, "VRChat cache directory does not exist.", 0);
        }

        string normalizedScope = string.Equals(scope?.Trim(), "single", StringComparison.OrdinalIgnoreCase)
            ? "single"
            : "all";

        try
        {
            if (normalizedScope == "single")
            {
                string cleanId = (itemId ?? string.Empty).Trim();
                if (!SafeCacheSegmentRegex.IsMatch(cleanId) || cleanId.Contains("..", StringComparison.Ordinal))
                {
                    return (false, "Invalid cache folder identifier.", GetVrchatCacheSizeBytes());
                }
                string target = Path.GetFullPath(Path.Combine(cacheRoot, cleanId));
                string cleanVariant = (variant ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(cleanVariant))
                {
                    if (!SafeCacheSegmentRegex.IsMatch(cleanVariant) || cleanVariant.Contains("..", StringComparison.Ordinal))
                    {
                        return (false, "Invalid cache variant identifier.", GetVrchatCacheSizeBytes());
                    }
                    target = Path.GetFullPath(Path.Combine(target, cleanVariant));
                }
                if (!target.StartsWith(Path.GetFullPath(cacheRoot), StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "Blocked path traversal outside VRChat cache directory.", GetVrchatCacheSizeBytes());
                }
                if (Directory.Exists(target))
                {
                    Directory.Delete(target, recursive: true);
                }
            }
            else
            {
                foreach (string subDir in Directory.EnumerateDirectories(cacheRoot))
                {
                    try { Directory.Delete(subDir, recursive: true); } catch { /* ignore locked file */ }
                }
                foreach (string file in Directory.EnumerateFiles(cacheRoot))
                {
                    try { File.Delete(file); } catch { /* ignore locked file */ }
                }
            }
            long after = GetVrchatCacheSizeBytes(forceRefresh: true);
            return (true, "Cache cleared.", after);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, GetVrchatCacheSizeBytes(forceRefresh: true));
        }
    }

    public string ResolveLocalFolderPath(string? kind)
    {
        return (kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "vrchat_logs" or "logs" or "vrchat_appdata" or "vrchat_data" => LogTailCollector.ResolveDefaultVrChatLogDirectory(),
            "vrchat_photos" or "photos" => ResolveVrchatPhotosDirectory(),
            "steam_screenshots" => ResolveSteamScreenshotsDirectory(),
            "crash_dumps" => ResolveVrchatCrashDumpsDirectory(),
            "vrchat_cache" or "cache" => ResolveVrchatCacheDirectory(),
            "vrcx_data" or "desktop_data" or "data" => _configStore.DataDirectory,
            _ => _configStore.DataDirectory
        };
    }

    public (bool Ok, string PathOpened, string Message) OpenLocalFolder(string? kind)
    {
        string targetDir = ResolveLocalFolderPath(kind);

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return (false, string.Empty, "Target folder path could not be resolved.");
        }

        try
        {
            Directory.CreateDirectory(targetDir);
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{targetDir}\"") { UseShellExecute = true });
            }
            return (true, targetDir, "Opened folder.");
        }
        catch (Exception ex)
        {
            return (false, targetDir, ex.Message);
        }
    }

    public static string ResolveVrchatConfigFilePath()
    {
        string dir = LogTailCollector.ResolveDefaultVrChatLogDirectory();
        return string.IsNullOrWhiteSpace(dir) ? string.Empty : Path.Combine(dir, "config.json");
    }

    public (bool Exists, string FilePath, string FormattedJson) ReadVrchatConfigJson()
    {
        string path = ResolveVrchatConfigFilePath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            string template = new JObject
            {
                ["cache_size"] = 30,
                ["cache_expiry_delay"] = 30,
                ["camera_res_width"] = 1920,
                ["camera_res_height"] = 1080,
                ["screenshot_res_width"] = 1920,
                ["screenshot_res_height"] = 1080,
                ["picture_output_split_by_date"] = true,
                ["fpv_steadycam_fov"] = 50
            }.ToString(Newtonsoft.Json.Formatting.Indented);
            return (false, path, template);
        }
        try
        {
            string raw = File.ReadAllText(path);
            JObject parsed = JObject.Parse(raw);
            return (true, path, parsed.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        catch
        {
            return (true, path, File.ReadAllText(path));
        }
    }

    public (bool Ok, string Message) SaveVrchatConfigJson(string rawJson)
    {
        string path = ResolveVrchatConfigFilePath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, "无法解析 VRChat config.json 路径");
        }
        try
        {
            JObject validated = JObject.Parse(rawJson);
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, validated.ToString(Newtonsoft.Json.Formatting.Indented));
            File.Move(tmp, path, overwrite: true);
            return (true, $"已保存 VRChat config.json：{path}");
        }
        catch (Exception ex)
        {
            return (false, $"JSON 格式校验失败或保存失败：{ex.Message}");
        }
    }

    public string ResolveRegistryBackupDirectory() => Path.Combine(_configStore.DataDirectory, "registry-backups");

    public List<Models.RegistryBackupRecord> ListRegistryBackups()
    {
        var list = new List<Models.RegistryBackupRecord>();
        string dir = ResolveRegistryBackupDirectory();
        if (!Directory.Exists(dir)) return list;
        foreach (string file in Directory.EnumerateFiles(dir, "vrc-reg-*.json"))
        {
            try
            {
                var fi = new FileInfo(file);
                int count = 0;
                try
                {
                    JObject obj = JObject.Parse(File.ReadAllText(file));
                    count = (obj["values"] as JObject)?.Count ?? 0;
                }
                catch { /* ignore */ }
                list.Add(new Models.RegistryBackupRecord
                {
                    FileName = fi.Name,
                    FilePath = fi.FullName,
                    CreatedAtText = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    ValueCount = count
                });
            }
            catch { /* ignore */ }
        }
        list.Sort((a, b) => string.CompareOrdinal(b.FileName, a.FileName));
        return list;
    }

    public (bool Ok, string Message) BackupVrchatRegistry()
    {
        string dir = ResolveRegistryBackupDirectory();
        Directory.CreateDirectory(dir);
        var values = new JObject();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\VRChat\VRChat");
                if (key != null)
                {
                    foreach (string name in key.GetValueNames())
                    {
                        object? val = key.GetValue(name);
                        RegistryValueKind kind = key.GetValueKind(name);
                        values[name] = new JObject
                        {
                            ["kind"] = kind.ToString(),
                            ["value"] = val is byte[] bytes ? Convert.ToBase64String(bytes) : JToken.FromObject(val ?? string.Empty)
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                return (false, $"读取 VRChat 注册表失败：{ex.Message}");
            }
        }
        string file = Path.Combine(dir, $"vrc-reg-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        var snapshot = new JObject
        {
            ["createdAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["registryPath"] = @"HKCU\Software\VRChat\VRChat",
            ["values"] = values
        };
        File.WriteAllText(file, snapshot.ToString(Newtonsoft.Json.Formatting.Indented));
        return (true, $"已备份 {values.Count} 项 VRChat 注册表键值至 {Path.GetFileName(file)}");
    }

    public (bool Ok, string Message) RestoreVrchatRegistry(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, "备份文件不存在");
        }
        if (!OperatingSystem.IsWindows())
        {
            return (true, "非 Windows 环境已校验备份快照有效");
        }
        try
        {
            JObject snapshot = JObject.Parse(File.ReadAllText(filePath));
            JObject? values = snapshot["values"] as JObject;
            if (values == null) return (false, "备份快照缺少 values 字段");
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(@"Software\VRChat\VRChat", writable: true);
            if (key == null) return (false, "无法打开写入 HKCU\\Software\\VRChat\\VRChat");
            int restored = 0;
            foreach (JProperty prop in values.Properties())
            {
                if (prop.Value is not JObject entry) continue;
                string kindStr = entry.Value<string>("kind") ?? "String";
                JToken? valTok = entry["value"];
                if (valTok == null) continue;
                if (Enum.TryParse<RegistryValueKind>(kindStr, out var kind))
                {
                    if (kind == RegistryValueKind.Binary)
                    {
                        key.SetValue(prop.Name, Convert.FromBase64String(valTok.Value<string>() ?? string.Empty), kind);
                    }
                    else if (kind == RegistryValueKind.DWord)
                    {
                        key.SetValue(prop.Name, valTok.Value<int>(), kind);
                    }
                    else if (kind == RegistryValueKind.QWord)
                    {
                        key.SetValue(prop.Name, valTok.Value<long>(), kind);
                    }
                    else
                    {
                        key.SetValue(prop.Name, valTok.ToString(), RegistryValueKind.String);
                    }
                    restored++;
                }
            }
            return (true, $"已成功恢复 {restored} 项 VRChat 注册表键值");
        }
        catch (Exception ex)
        {
            return (false, $"恢复注册表失败：{ex.Message}");
        }
    }

    public (bool Ok, string Message) UpdateLocalDiscordPresence(JObject body)
    {
#if HAS_DESKTOP_DISCORD
        try
        {
            if (!_discordInitialized)
            {
                VRCX.Discord.Instance.Init();
                _discordInitialized = true;
            }
            bool active = body.Value<bool?>("active") == true;
            VRCX.Discord.Instance.SetActive(active);
            if (active)
            {
                VRCX.Discord.Instance.SetAssets(
                    body.Value<string>("details") ?? string.Empty,
                    body.Value<string>("stateText") ?? string.Empty,
                    body.Value<string>("detailsUrl") ?? string.Empty,
                    body.Value<string>("largeImage") ?? string.Empty,
                    body.Value<string>("largeText") ?? string.Empty,
                    body.Value<string>("smallImage") ?? string.Empty,
                    body.Value<string>("smallText") ?? string.Empty,
                    body.Value<double?>("startUnixMilliseconds") ?? 0,
                    body.Value<double?>("endUnixMilliseconds") ?? 0,
                    body.Value<string>("partyId") ?? string.Empty,
                    body.Value<int?>("partySize") ?? 0,
                    body.Value<int?>("partyMax") ?? 0,
                    body.Value<string>("buttonText") ?? string.Empty,
                    body.Value<string>("buttonUrl") ?? string.Empty,
                    body.Value<string>("appId") ?? string.Empty,
                    body.Value<int?>("activityType") ?? 0,
                    body.Value<int?>("statusDisplayType") ?? 0
                );
            }
            return (true, active ? "Discord RPC updated." : "Discord RPC cleared.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
#else
        return (true, "Discord RPC disabled in cross-platform test host.");
#endif
    }

    public void InvokeWindowAction(string action, object? arg = null)
    {
        _windowActionCallback?.Invoke(action, arg);
    }

    public static string ResolveVrchatCacheDirectory()
    {
        string logDir = LogTailCollector.ResolveDefaultVrChatLogDirectory();
        if (string.IsNullOrWhiteSpace(logDir)) return string.Empty;
        return Path.Combine(logDir, "Cache-WindowsPlayer");
    }

    public static string ResolveVrchatPhotosDirectory()
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return string.IsNullOrWhiteSpace(pictures) ? string.Empty : Path.Combine(pictures, "VRChat");
    }

    public static string ResolveSteamScreenshotsDirectory()
    {
        string prog86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(prog86))
        {
            string userdata = Path.Combine(prog86, "Steam", "userdata");
            if (Directory.Exists(userdata))
            {
                foreach (string userDir in Directory.EnumerateDirectories(userdata))
                {
                    string vrcShots = Path.Combine(userDir, "760", "remote", "438100", "screenshots");
                    if (Directory.Exists(vrcShots)) return vrcShots;
                }
                return userdata;
            }
        }
        return ResolveVrchatPhotosDirectory();
    }

    public static string ResolveVrchatCrashDumpsDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
        {
            string tempCrash = Path.Combine(local, "Temp", "VRChat", "VRChat", "Crashes");
            if (Directory.Exists(tempCrash)) return tempCrash;
            return Path.Combine(local, "CrashDumps");
        }
        return LogTailCollector.ResolveDefaultVrChatLogDirectory();
    }

    private static string? ResolveVrchatExeFromRegistry()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using RegistryKey? key = Registry.ClassesRoot.OpenSubKey(@"VRChat\shell\open\command");
            string? raw = key?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();
            if (raw.StartsWith('"'))
            {
                int end = raw.IndexOf('"', 1);
                if (end > 1) return raw.Substring(1, end - 1);
            }
            int space = raw.IndexOf(' ');
            return space > 0 ? raw.Substring(0, space) : raw;
        }
        catch
        {
            return null;
        }
    }

    private static long ComputeDirectorySizeSafe(string dir, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
        long total = 0;
        int scanned = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            var info = new DirectoryInfo(dir);
            foreach (FileInfo fi in info.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            }))
            {
                total += fi.Length;
                scanned++;
                if ((scanned & 127) == 0)
                {
                    if (ct.IsCancellationRequested || scanned >= 25000 || sw.ElapsedMilliseconds >= 1500)
                    {
                        break;
                    }
                }
            }
        }
        catch
        {
            // Ignore partial read errors
        }
        return total;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
#if HAS_DESKTOP_DISCORD
        if (_discordInitialized)
        {
            _discordInitialized = false;
            // Bounded wait prevents DiscordRpcClient's NamedPipe worker from freezing UI shutdown.
            try
            {
                Task.Run(() =>
                {
                    try { VRCX.Discord.Instance.Exit(); } catch { /* ignore */ }
                }).Wait(350);
            }
            catch { /* ignore */ }
        }
#endif
    }
}

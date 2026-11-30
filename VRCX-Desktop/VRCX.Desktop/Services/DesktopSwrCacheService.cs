using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace VRCX.Desktop.Services;

public sealed class SwrCacheEnvelope<T>
{
    public int SchemaVersion { get; set; } = 1;
    public string Key { get; set; } = string.Empty;
    public long SavedAtUnixMs { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public T? Data { get; set; }
}

public sealed record SwrCacheStats(int EntryCount, long TotalBytes);

/// <summary>
/// Per-(cloudOrigin, accountId) disk-backed Stale-While-Revalidate (SWR) read-only cache for VRCX.Desktop.
/// Enables instant 0ms hydration on launch/page switches followed by silent background cloud revalidation
/// that atomically replaces cached entries only when the content digest changes.
/// Strictly rejects credential/auth/secret keys so sensitive tokens never touch disk cache.
/// </summary>
public sealed class DesktopSwrCacheService : IDisposable
{
    private const int CurrentSchemaVersion = 1;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(7);
    private const long MaxScopeBytes = 32L * 1024 * 1024; // 32 MiB per account scope
    private const int MaxEntryBytes = 4 * 1024 * 1024;    // 4 MiB single payload ceiling

    private static readonly string[] ForbiddenKeyFragments =
    {
        "cookie", "secret", "passcode", "password", "token", "apikey", "api_key",
        "auth", "totp", "credential", "emergency", "private"
    };

    // Precise property-level credential substrings (avoids bare "auth"/"private" stripping benign fields like AuthorName)
    private static readonly string[] ForbiddenPropertyFragments =
    {
        "cookie", "secret", "passcode", "password", "token", "apikey", "api_key",
        "authtoken", "auth_token", "authcookie", "auth_cookie", "authorization", "authheader",
        "totp", "credential", "emergency", "privatekey", "private_key"
    };

    private readonly string _rootDir;
    private readonly string _rootFullPrefix;
    private readonly ConcurrentDictionary<string, object> _keyLocks = new(StringComparer.Ordinal);
    private readonly System.Threading.ReaderWriterLockSlim _globalGate = new();
    private int _disposed;

    private static readonly JsonSerializerSettings SafeJsonSettings = new()
    {
        Formatting = Formatting.None,
        ContractResolver = new SwrSafeContractResolver(),
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
        NullValueHandling = NullValueHandling.Ignore
    };

    private sealed class SwrSafeContractResolver : DefaultContractResolver
    {
        protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
        {
            JsonProperty prop = base.CreateProperty(member, memberSerialization);
            if (!prop.Writable)
            {
                prop.Ignored = true;
                return prop;
            }
            string lowerName = (prop.PropertyName ?? member.Name ?? string.Empty).ToLowerInvariant();
            foreach (string forbidden in ForbiddenPropertyFragments)
            {
                if (lowerName.Contains(forbidden, StringComparison.Ordinal))
                {
                    prop.Ignored = true;
                    return prop;
                }
            }
            Type? t = prop.PropertyType;
            if (t != null &&
                (typeof(IImage).IsAssignableFrom(t) ||
                 typeof(IBrush).IsAssignableFrom(t) ||
                 typeof(Geometry).IsAssignableFrom(t) ||
                 typeof(System.Windows.Input.ICommand).IsAssignableFrom(t)))
            {
                prop.Ignored = true;
            }
            return prop;
        }
    }

    public DesktopSwrCacheService(string? customRootDir = null)
    {
        _rootDir = string.IsNullOrWhiteSpace(customRootDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VRCX-Desktop",
                "swr-cache")
            : customRootDir;
        string full = Path.GetFullPath(_rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _rootFullPrefix = full + Path.DirectorySeparatorChar;
    }

    public string RootDirectory => _rootDir;

    public static bool IsAllowedScopeKey(string? scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return false;
        string trimmed = scopeKey.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 128) return false;
        foreach (char ch in trimmed)
        {
            bool ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                      (ch >= '0' && ch <= '9') || ch == '_' || ch == '-';
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// Builds a deterministic, filesystem-safe scope directory name isolated by cloud origin and account ID.
    /// Returns empty string when unauthenticated or origin is missing (prevents unauthenticated cache writes).
    /// </summary>
    public static string BuildScopeKey(string? normalizedCloudUrl, string? accountId)
    {
        string url = (normalizedCloudUrl ?? string.Empty).Trim().ToLowerInvariant();
        string uid = (accountId ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(uid))
        {
            return string.Empty;
        }
        return $"{ComputeShortHash(url)}_{ComputeShortHash(uid)}";
    }

    public static bool IsAllowedCacheKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        string trimmed = key.Trim();
        if (trimmed.Length > 96) return false;
        foreach (char ch in trimmed)
        {
            bool ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                      (ch >= '0' && ch <= '9') || ch == '_' || ch == '-' || ch == '.';
            if (!ok) return false;
        }
        if (trimmed.Contains("..", StringComparison.Ordinal)) return false;
        string lower = trimmed.ToLowerInvariant();
        foreach (string forbidden in ForbiddenKeyFragments)
        {
            if (lower.Contains(forbidden, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    public bool TryRead<T>(string scopeKey, string cacheKey, out T? data, out string contentHash, TimeSpan? maxAge = null)
    {
        data = default;
        contentHash = string.Empty;
        if (!IsAllowedScopeKey(scopeKey) || !IsAllowedCacheKey(cacheKey) || System.Threading.Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (!TryResolveEntryPath(scopeKey, cacheKey, out string path)) return false;
        _globalGate.EnterReadLock();
        try
        {
            object gate = _keyLocks.GetOrAdd(path, _ => new object());
            lock (gate)
            {
                try
                {
                    if (!File.Exists(path)) return false;
                    string raw = File.ReadAllText(path, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(raw)) return false;
                    var env = JsonConvert.DeserializeObject<SwrCacheEnvelope<T>>(raw, SafeJsonSettings);
                    if (env == null || env.SchemaVersion != CurrentSchemaVersion || env.Data == null)
                    {
                        DeleteQuietly(path);
                        return false;
                    }
                    TimeSpan ttl = maxAge ?? DefaultTtl;
                    long ageMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - env.SavedAtUnixMs;
                    if (ageMs < -60_000 || ageMs > (long)ttl.TotalMilliseconds)
                    {
                        DeleteQuietly(path);
                        return false;
                    }
                    data = env.Data;
                    contentHash = env.ContentHash ?? string.Empty;
                    return true;
                }
                catch
                {
                    // Self-heal corrupted cache files silently
                    DeleteQuietly(path);
                    return false;
                }
            }
        }
        finally
        {
            _globalGate.ExitReadLock();
        }
    }

    /// <summary>
    /// Serializes payload and atomically updates disk cache only if the SHA-256 content hash differs
    /// from the previously cached entry. Returns true when data changed compared to existing disk entry.
    /// </summary>
    public bool WriteIfChanged<T>(string scopeKey, string cacheKey, T data, out string newHash)
    {
        newHash = string.Empty;
        if (!IsAllowedScopeKey(scopeKey) || !IsAllowedCacheKey(cacheKey) || data == null || System.Threading.Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        string dataJson;
        try
        {
            dataJson = JsonConvert.SerializeObject(data, SafeJsonSettings);
        }
        catch
        {
            return false;
        }
        if (Encoding.UTF8.GetByteCount(dataJson) > MaxEntryBytes)
        {
            return false;
        }

        newHash = ComputeSha256Hex(dataJson);
        if (!TryResolveEntryPath(scopeKey, cacheKey, out string path)) return false;
        _globalGate.EnterReadLock();
        try
        {
            object gate = _keyLocks.GetOrAdd(path, _ => new object());
            lock (gate)
            {
                try
                {
                    string? existingHash = null;
                    long existingSavedAt = 0;
                    if (File.Exists(path))
                    {
                        try
                        {
                            string oldRaw = File.ReadAllText(path, Encoding.UTF8);
                            var oldEnv = JsonConvert.DeserializeObject<SwrCacheEnvelope<object>>(oldRaw, SafeJsonSettings);
                            if (oldEnv != null && oldEnv.SchemaVersion == CurrentSchemaVersion)
                            {
                                existingHash = oldEnv.ContentHash;
                                existingSavedAt = oldEnv.SavedAtUnixMs;
                            }
                        }
                        catch { /* overwrite corrupted */ }
                    }

                    bool changed = !string.Equals(existingHash, newHash, StringComparison.Ordinal);
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (!changed && existingSavedAt > 0 && nowMs - existingSavedAt < 3_600_000)
                    {
                        // Identical content within 1h window: avoid redundant disk write
                        return false;
                    }

                    string dir = Path.GetDirectoryName(path)!;
                    Directory.CreateDirectory(dir);

                    var envelope = new SwrCacheEnvelope<T>
                    {
                        SchemaVersion = CurrentSchemaVersion,
                        Key = cacheKey,
                        SavedAtUnixMs = nowMs,
                        ContentHash = newHash,
                        Data = data
                    };
                    string envelopeJson = JsonConvert.SerializeObject(envelope, SafeJsonSettings);
                    string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.WriteAllText(tmpPath, envelopeJson, Encoding.UTF8);
                        File.Move(tmpPath, path, overwrite: true);
                    }
                    catch
                    {
                        DeleteQuietly(tmpPath);
                        throw;
                    }

                    EnforceScopeQuotaQuietly(dir);
                    return changed;
                }
                catch
                {
                    return false;
                }
            }
        }
        finally
        {
            _globalGate.ExitReadLock();
        }
    }

    public void Invalidate(string scopeKey, string cacheKey)
    {
        if (!IsAllowedScopeKey(scopeKey) || !IsAllowedCacheKey(cacheKey) || System.Threading.Volatile.Read(ref _disposed) != 0) return;
        if (!TryResolveEntryPath(scopeKey, cacheKey, out string path)) return;
        _globalGate.EnterReadLock();
        try
        {
            object gate = _keyLocks.GetOrAdd(path, _ => new object());
            lock (gate)
            {
                DeleteQuietly(path);
            }
        }
        finally
        {
            _globalGate.ExitReadLock();
        }
    }

    public void InvalidateByPrefix(string scopeKey, string keyPrefix)
    {
        if (!IsAllowedScopeKey(scopeKey) || !IsAllowedCacheKey(keyPrefix) || System.Threading.Volatile.Read(ref _disposed) != 0) return;
        if (!TryResolveScopeDirectory(scopeKey, out string dir)) return;
        _globalGate.EnterWriteLock();
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string file in Directory.EnumerateFiles(dir, $"{keyPrefix}*.json"))
            {
                DeleteQuietly(file);
            }
        }
        catch { /* ignore */ }
        finally
        {
            _globalGate.ExitWriteLock();
        }
    }

    public void ClearScope(string scopeKey)
    {
        if (!IsAllowedScopeKey(scopeKey) || System.Threading.Volatile.Read(ref _disposed) != 0) return;
        if (!TryResolveScopeDirectory(scopeKey, out string dir)) return;
        _globalGate.EnterWriteLock();
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { /* ignore */ }
        finally
        {
            _globalGate.ExitWriteLock();
        }
    }

    public void ClearAll()
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0) return;
        _globalGate.EnterWriteLock();
        try
        {
            if (Directory.Exists(_rootDir)) Directory.Delete(_rootDir, recursive: true);
        }
        catch { /* ignore */ }
        finally
        {
            _globalGate.ExitWriteLock();
        }
    }

    public SwrCacheStats GetStats(string? scopeKey = null)
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0) return new SwrCacheStats(0, 0);
        string targetDir;
        if (string.IsNullOrWhiteSpace(scopeKey))
        {
            targetDir = _rootDir;
        }
        else if (!IsAllowedScopeKey(scopeKey) || !TryResolveScopeDirectory(scopeKey, out targetDir))
        {
            return new SwrCacheStats(0, 0);
        }
        _globalGate.EnterReadLock();
        try
        {
            if (!Directory.Exists(targetDir)) return new SwrCacheStats(0, 0);
            int count = 0;
            long bytes = 0;
            foreach (string file in Directory.EnumerateFiles(targetDir, "*.json", SearchOption.AllDirectories))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    count++;
                }
                catch { /* ignore */ }
            }
            return new SwrCacheStats(count, bytes);
        }
        catch
        {
            return new SwrCacheStats(0, 0);
        }
        finally
        {
            _globalGate.ExitReadLock();
        }
    }

    private bool TryResolveScopeDirectory(string scopeKey, out string fullDir)
    {
        fullDir = string.Empty;
        if (!IsAllowedScopeKey(scopeKey)) return false;
        string candidate = Path.GetFullPath(Path.Combine(_rootDir, scopeKey.Trim()));
        if (!candidate.StartsWith(_rootFullPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        fullDir = candidate;
        return true;
    }

    private bool TryResolveEntryPath(string scopeKey, string cacheKey, out string fullPath)
    {
        fullPath = string.Empty;
        if (!TryResolveScopeDirectory(scopeKey, out string scopeDir)) return false;
        string candidate = Path.GetFullPath(Path.Combine(scopeDir, SanitizeSegment(cacheKey) + ".json"));
        if (!candidate.StartsWith(scopeDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        fullPath = candidate;
        return true;
    }

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _globalGate.Dispose(); } catch { /* ignore */ }
    }

    private static void EnforceScopeQuotaQuietly(string scopeDir)
    {
        try
        {
            var files = new DirectoryInfo(scopeDir).GetFiles("*.json");
            long total = 0;
            foreach (var f in files) total += f.Length;
            if (total <= MaxScopeBytes) return;
            foreach (var f in files.OrderBy(x => x.LastWriteTimeUtc))
            {
                if (total <= MaxScopeBytes * 3 / 4) break;
                long len = f.Length;
                DeleteQuietly(f.FullName);
                total -= len;
            }
        }
        catch { /* ignore */ }
    }

    private static string SanitizeSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }

    private static string ComputeShortHash(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    public static string ComputeSha256Hex(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using VRCX.Agent.Core;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.Services;

/// <summary>
/// Bounded in-memory + disk-backed async image loader for VRChat avatars, world thumbnails,
/// and Cloud Gallery screenshots, honoring the user's direct/proxy/VMess configuration.
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    public const long DefaultMaxMemoryBytes = 48L * 1024L * 1024L;
    public const long DefaultMaxDiskBytes = 256L * 1024L * 1024L;
    public static readonly TimeSpan DefaultMaxDiskAge = TimeSpan.FromDays(14);
    private const int MaxMemoryImages = 320;
    private const int MaxImageBytes = 15 * 1024 * 1024;

    private sealed class MemoryCacheEntry
    {
        public string Key { get; init; } = string.Empty;
        public Bitmap Bitmap { get; set; } = null!;
        public long EstimatedBytes { get; set; }
    }

    private readonly string _cacheDir;
    private readonly long _maxMemoryBytes;
    private readonly object _memoryLock = new();
    private readonly Dictionary<string, LinkedListNode<MemoryCacheEntry>> _memoryMap = new(StringComparer.Ordinal);
    private readonly LinkedList<MemoryCacheEntry> _memoryLru = new();
    private long _currentMemoryBytes;
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloadSlots = new(6, 6);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedUntil = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private Func<DesktopConfig, string, CancellationToken, Task<byte[]?>>? _cloudRelayFetcher;
    private Func<DesktopConfig, string, CancellationToken, Task<byte[]?>>? _localDirectFetcher;
    private readonly HttpClient? _injectedHttp;
    private readonly object _httpLock = new();
    private HttpClient _http;
    private string _proxyFingerprint;

    public ImageCacheService(
        DesktopConfigStore store,
        HttpClient? injectedHttp = null,
        long maxMemoryBytes = DefaultMaxMemoryBytes)
    {
        _cacheDir = Path.Combine(store.DataDirectory, "img-cache");
        Directory.CreateDirectory(_cacheDir);
        _maxMemoryBytes = Math.Max(64L * 1024L, maxMemoryBytes);
        _injectedHttp = injectedHttp;
        DesktopConfig cfg = store.LoadConfig();
        _proxyFingerprint = $"{cfg.ProxyEnabled}|{cfg.ProxyAddress?.Trim()}";
        _http = injectedHttp ?? BuildClient(cfg);

        // Background one-shot disk cache quota cleanup so img-cache never grows unbounded on disk.
        if (injectedHttp == null)
        {
            CancellationToken ct = _disposeCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested)
                    {
                        PruneDiskCache(DefaultMaxDiskBytes, DefaultMaxDiskAge);
                    }
                }
                catch { /* ignore shutdown cancellation */ }
            });
        }
    }

    public long MaxMemoryBytes => _maxMemoryBytes;

    public long CurrentMemoryBytes
    {
        get
        {
            lock (_memoryLock) return _currentMemoryBytes;
        }
    }

    public int MemoryEntryCount
    {
        get
        {
            lock (_memoryLock) return _memoryMap.Count;
        }
    }

    public void SetCloudRelayImageFetcher(Func<DesktopConfig, string, CancellationToken, Task<byte[]?>> fetcher)
    {
        _cloudRelayFetcher = fetcher;
    }

    public void SetLocalDirectImageFetcher(Func<DesktopConfig, string, CancellationToken, Task<byte[]?>> fetcher)
    {
        _localDirectFetcher = fetcher;
    }

    public void ClearFailedCache()
    {
        _failedUntil.Clear();
    }

    public void RefreshProxy(DesktopConfig cfg)
    {
        if (_injectedHttp != null) return;
        string fp = $"{cfg.ProxyEnabled}|{cfg.ProxyAddress?.Trim()}";
        lock (_httpLock)
        {
            if (string.Equals(fp, _proxyFingerprint, StringComparison.Ordinal)) return;
            HttpClient old = _http;
            _http = BuildClient(cfg);
            _proxyFingerprint = fp;
            try { old.Dispose(); } catch { /* ignore */ }
        }
    }

    public void LoadInto(
        string? url,
        DesktopConfig cfg,
        Action<Bitmap> onLoaded,
        int decodeWidth = 256,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || ct.IsCancellationRequested) return;
        string cleanUrl = url.Trim();
        string memKey = decodeWidth == 256 ? cleanUrl : $"{cleanUrl}#w={decodeWidth}";
        if (TryGetFromMemory(memKey, out Bitmap? cached) && cached != null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    onLoaded(cached);
                }
            });
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                Bitmap? bmp = await GetOrFetchAsync(cleanUrl, cfg, decodeWidth, ct).ConfigureAwait(false);
                if (bmp != null && !ct.IsCancellationRequested)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            onLoaded(bmp);
                        }
                    });
                }
            }
            catch
            {
                // Auth and cancellation errors propagate to direct API callers without crashing fire-and-forget image slots.
            }
        });
    }

    public async Task<Bitmap?> GetOrFetchAsync(
        string url,
        DesktopConfig cfg,
        int decodeWidth = 256,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        ct.ThrowIfCancellationRequested();
        string memKey = decodeWidth == 256 ? url : $"{url}#w={decodeWidth}";
        if (TryGetFromMemory(memKey, out Bitmap? existing) && existing != null) return existing;

        Task<Bitmap?> task = _inflight.GetOrAdd(memKey, _ => FetchCoreAsync(url, cfg, decodeWidth, memKey, CancellationToken.None));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _inflight.TryRemove(new KeyValuePair<string, Task<Bitmap?>>(memKey, task));
        }
    }

    private async Task<Bitmap?> FetchCoreAsync(string url, DesktopConfig cfg, int decodeWidth, string memKey, CancellationToken ct)
    {
        var (bytes, fromDisk) = await FetchImageBytesInternalAsync(url, cfg, bypassDiskCache: false, ct).ConfigureAwait(false);
        if (bytes == null || bytes.Length == 0)
        {
            return null;
        }

        Bitmap? bmp = TryDecodeBitmap(bytes, decodeWidth);
        if (bmp == null && fromDisk)
        {
            DeleteDiskCacheEntry(url);
            (bytes, _) = await FetchImageBytesInternalAsync(url, cfg, bypassDiskCache: true, ct).ConfigureAwait(false);
            if (bytes != null && bytes.Length > 0)
            {
                bmp = TryDecodeBitmap(bytes, decodeWidth);
            }
        }

        if (bmp == null)
        {
            DeleteDiskCacheEntry(url);
            _failedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(30);
            return null;
        }

        StoreInMemory(memKey, bmp);
        return bmp;
    }

    public async Task<byte[]?> FetchImageBytesAsync(string url, DesktopConfig cfg, CancellationToken ct = default)
    {
        var (bytes, _) = await FetchImageBytesInternalAsync(url, cfg, bypassDiskCache: false, ct).ConfigureAwait(false);
        return bytes;
    }

    private string GetDiskCachePath(string url)
    {
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        return Path.Combine(_cacheDir, hash + ".img");
    }

    private void DeleteDiskCacheEntry(string url)
    {
        try
        {
            string diskPath = GetDiskCachePath(url);
            if (File.Exists(diskPath))
            {
                File.Delete(diskPath);
            }
        }
        catch
        {
            // ignore
        }
    }

    private async Task<(byte[]? Bytes, bool FromDisk)> FetchImageBytesInternalAsync(
        string url,
        DesktopConfig cfg,
        bool bypassDiskCache,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return (null, false);
        }

        Uri? normalizedCloudUri = ResolveNormalizedCloudUri(cfg);
        if (!IsSafePublicHttpsImageUri(uri, normalizedCloudUri, checkDns: false))
        {
            return (null, false);
        }

        string diskPath = GetDiskCachePath(url);
        if (!bypassDiskCache)
        {
            try
            {
                if (File.Exists(diskPath))
                {
                    byte[] diskBytes = await File.ReadAllBytesAsync(diskPath, ct).ConfigureAwait(false);
                    if (diskBytes.Length > 0 && diskBytes.Length <= MaxImageBytes)
                    {
                        return (diskBytes, true);
                    }
                    File.Delete(diskPath);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore corrupt cache entry and re-fetch
            }
        }

        if (_failedUntil.TryGetValue(url, out DateTimeOffset retryAt) && retryAt > DateTimeOffset.UtcNow)
        {
            return (null, false);
        }

        await _downloadSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool isVrchatHosted = VrchatImageUrlHelper.IsVrchatHostedImageUrl(url);
            bool canRelay = _cloudRelayFetcher != null && cfg.IsConfigured && isVrchatHosted;
            bool preferRelayFirst = canRelay && !cfg.LocalDirectVrcApi;

            byte[]? bytes = null;
            if (preferRelayFirst)
            {
                bytes = await TryFetchRelayBytesAsync(url, cfg, ct).ConfigureAwait(false);
            }

            if (bytes == null && cfg.LocalDirectVrcApi && _localDirectFetcher != null &&
                LocalVrcDirectClient.IsAllowedDirectTarget(uri))
            {
                bytes = await TryFetchLocalDirectBytesAsync(url, cfg, ct).ConfigureAwait(false);
            }

            if (bytes == null)
            {
                bytes = await TryFetchDirectBytesAsync(uri, cfg, normalizedCloudUri, ct).ConfigureAwait(false);
            }

            if (bytes == null && canRelay && !preferRelayFirst)
            {
                bytes = await TryFetchRelayBytesAsync(url, cfg, ct).ConfigureAwait(false);
            }

            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxImageBytes)
            {
                _failedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(30);
                return (null, false);
            }

            _failedUntil.TryRemove(url, out _);
            try { await File.WriteAllBytesAsync(diskPath, bytes, ct).ConfigureAwait(false); } catch { /* ignore */ }
            return (bytes, false);
        }
        catch (CloudUnauthorizedException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _failedUntil[url] = DateTimeOffset.UtcNow.AddSeconds(30);
            return (null, false);
        }
        finally
        {
            try { _downloadSlots.Release(); } catch (ObjectDisposedException) { /* ignore after disposal */ }
        }
    }

    private async Task<byte[]?> TryFetchRelayBytesAsync(string url, DesktopConfig cfg, CancellationToken ct)
    {
        var fetcher = _cloudRelayFetcher;
        if (fetcher == null) return null;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(15));
            byte[]? bytes = await fetcher(cfg, url, linkedCts.Token).ConfigureAwait(false);
            return bytes != null && bytes.Length > 0 ? bytes : null;
        }
        catch (CloudUnauthorizedException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]?> TryFetchLocalDirectBytesAsync(string url, DesktopConfig cfg, CancellationToken ct)
    {
        var fetcher = _localDirectFetcher;
        if (fetcher == null) return null;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(15));
            byte[]? bytes = await fetcher(cfg, url, linkedCts.Token).ConfigureAwait(false);
            return bytes != null && bytes.Length > 0 ? bytes : null;
        }
        catch (CloudUnauthorizedException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]?> TryFetchDirectBytesAsync(
        Uri uri,
        DesktopConfig cfg,
        Uri? normalizedCloudUri,
        CancellationToken ct)
    {
        try
        {
            HttpClient client;
            lock (_httpLock) { client = _http; }
            bool useDnsGuard = !cfg.ProxyEnabled && _injectedHttp == null;

            Uri currentUri = uri;
            HttpResponseMessage? res = null;
            for (int hop = 0; hop < 4; hop++)
            {
                if (!IsSafePublicHttpsImageUri(currentUri, normalizedCloudUri, checkDns: useDnsGuard))
                {
                    return null;
                }
                using var req = BuildSafeImageRequest(currentUri, cfg, normalizedCloudUri);
                res = await client.SendAsync(req, ct).ConfigureAwait(false);
                if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                    res.Headers.Location is Uri loc)
                {
                    Uri nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (!IsSafePublicHttpsImageUri(nextUri, normalizedCloudUri, checkDns: useDnsGuard))
                    {
                        res.Dispose();
                        return null;
                    }
                    res.Dispose();
                    res = null;
                    currentUri = nextUri;
                    continue;
                }
                break;
            }
            if (res == null) return null;
            using (res)
            {
                if (!res.IsSuccessStatusCode) return null;
                byte[] bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                return bytes.Length > 0 && bytes.Length <= MaxImageBytes ? bytes : null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static Uri? ResolveNormalizedCloudUri(DesktopConfig cfg)
    {
        if (cfg.IsConfigured &&
            VRCX.SyncPlugin.DualChannelSyncClient.TryNormalizeCloudUrl(cfg.CloudUrl, out string cloudBase) &&
            Uri.TryCreate(cloudBase, UriKind.Absolute, out Uri? cloudUri))
        {
            return cloudUri;
        }
        return null;
    }

    public static bool IsSafePublicHttpsImageUri(Uri? uri, Uri? cloudOrigin = null, bool checkDns = false)
    {
        if (uri == null || uri.Scheme != Uri.UriSchemeHttps) return false;
        if (IsSameCloudOrigin(uri, cloudOrigin)) return true;

        string host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) ||
            host == "localhost" ||
            host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) ||
            host.EndsWith(".arpa", StringComparison.Ordinal) ||
            !host.Contains('.', StringComparison.Ordinal) ||
            IPAddress.TryParse(host, out _))
        {
            return false;
        }

        if (checkDns)
        {
            try
            {
                IPAddress[] addrs = Dns.GetHostAddresses(host);
                foreach (IPAddress ip in addrs)
                {
                    if (IsDisallowedIpAddress(ip))
                    {
                        return false;
                    }
                }
            }
            catch
            {
                // Non-resolvable in restricted environments will fail safely during connect.
            }
        }

        return true;
    }

    public static bool IsDisallowedIpAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true; // Link-local / cloud metadata
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // CGNAT 100.64/10
            if (b[0] >= 224) return true; // Multicast / reserved
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return true;
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 Unique Local
            return false;
        }
        return true;
    }

    public static bool IsSameCloudOrigin(Uri targetUri, Uri? cloudUri)
    {
        if (cloudUri == null) return false;
        return string.Equals(targetUri.Scheme, cloudUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(targetUri.Host, cloudUri.Host, StringComparison.OrdinalIgnoreCase) &&
               targetUri.Port == cloudUri.Port;
    }

    public static HttpRequestMessage BuildSafeImageRequest(Uri targetUri, DesktopConfig cfg, Uri? cloudOrigin)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
        req.Headers.TryAddWithoutValidation("User-Agent", LocalVrcDirectClient.VrcUserAgent);
        if (IsSameCloudOrigin(targetUri, cloudOrigin))
        {
            if (cfg.CanRunSyncKey)
            {
                HmacSigner.ApplySyncAuthHeaders(req, cfg.ToAgentConfig());
            }
            else if (!string.IsNullOrWhiteSpace(cfg.CloudSessionCookie))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cfg.CloudSessionCookie);
            }
        }
        return req;
    }

    private bool TryGetFromMemory(string key, out Bitmap? bitmap)
    {
        lock (_memoryLock)
        {
            if (_memoryMap.TryGetValue(key, out LinkedListNode<MemoryCacheEntry>? node))
            {
                if (!ReferenceEquals(_memoryLru.First, node))
                {
                    _memoryLru.Remove(node);
                    _memoryLru.AddFirst(node);
                }
                bitmap = node.Value.Bitmap;
                return true;
            }
        }
        bitmap = null;
        return false;
    }

    public static long EstimateBitmapBytes(Bitmap bmp)
    {
        try
        {
            long pixels = (long)Math.Max(1, bmp.PixelSize.Width) * Math.Max(1, bmp.PixelSize.Height);
            return Math.Max(4096L, pixels * 4L);
        }
        catch
        {
            return 64L * 1024L;
        }
    }

    internal void StoreInMemory(string key, Bitmap bmp)
    {
        long bytes = EstimateBitmapBytes(bmp);
        lock (_memoryLock)
        {
            if (_memoryMap.TryGetValue(key, out LinkedListNode<MemoryCacheEntry>? existing))
            {
                _currentMemoryBytes = Math.Max(0, _currentMemoryBytes - existing.Value.EstimatedBytes + bytes);
                existing.Value.Bitmap = bmp;
                existing.Value.EstimatedBytes = bytes;
                if (!ReferenceEquals(_memoryLru.First, existing))
                {
                    _memoryLru.Remove(existing);
                    _memoryLru.AddFirst(existing);
                }
            }
            else
            {
                var node = new LinkedListNode<MemoryCacheEntry>(new MemoryCacheEntry
                {
                    Key = key,
                    Bitmap = bmp,
                    EstimatedBytes = bytes
                });
                _memoryLru.AddFirst(node);
                _memoryMap[key] = node;
                _currentMemoryBytes += bytes;
            }

            EvictLocked(_maxMemoryBytes, MaxMemoryImages);
        }
    }

    /// <summary>
    /// Drops least-recently-used image cache references down to the requested byte budget (e.g. when minimized to tray).
    /// Intentionally does not synchronously Dispose evicted bitmaps because Avalonia UI ImageBrushes may still reference them.
    /// </summary>
    public int TrimMemoryCache(long targetMaxBytes)
    {
        long clampedTarget = Math.Max(0L, targetMaxBytes);
        lock (_memoryLock)
        {
            return EvictLocked(clampedTarget, clampedTarget == 0 ? 0 : MaxMemoryImages);
        }
    }

    private int EvictLocked(long targetMaxBytes, int targetMaxEntries)
    {
        int evicted = 0;
        while (_memoryLru.Last != null &&
               (_memoryMap.Count > targetMaxEntries || _currentMemoryBytes > targetMaxBytes))
        {
            // Keep at least the newest single entry when target budget is non-zero and only 1 large bitmap sits in cache.
            if (targetMaxBytes > 0 && targetMaxEntries > 0 && _memoryMap.Count <= 1)
            {
                break;
            }
            LinkedListNode<MemoryCacheEntry> tail = _memoryLru.Last;
            _memoryLru.RemoveLast();
            _memoryMap.Remove(tail.Value.Key);
            _currentMemoryBytes = Math.Max(0, _currentMemoryBytes - tail.Value.EstimatedBytes);
            evicted++;
        }
        return evicted;
    }

    public int PruneDiskCache(long maxTotalBytes, TimeSpan maxAge)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(_cacheDir)) return 0;
            DateTime cutoffUtc = DateTime.UtcNow - maxAge;
            var entries = new List<(string Path, long Length, DateTime LastWriteUtc)>();
            long totalBytes = 0;

            foreach (string file in Directory.EnumerateFiles(_cacheDir, "*.img"))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (!fi.Exists) continue;
                    if (fi.LastWriteTimeUtc < cutoffUtc)
                    {
                        fi.Delete();
                        deleted++;
                        continue;
                    }
                    entries.Add((fi.FullName, fi.Length, fi.LastWriteTimeUtc));
                    totalBytes += fi.Length;
                }
                catch { /* ignore locked cache file */ }
            }

            long limit = Math.Max(0L, maxTotalBytes);
            if (totalBytes > limit && entries.Count > 0)
            {
                long targetBytes = (long)(limit * 0.75);
                entries.Sort((a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
                foreach (var entry in entries)
                {
                    if (totalBytes <= targetBytes) break;
                    try
                    {
                        File.Delete(entry.Path);
                        totalBytes = Math.Max(0, totalBytes - entry.Length);
                        deleted++;
                    }
                    catch { /* ignore locked file */ }
                }
            }
        }
        catch { /* ignore */ }
        return deleted;
    }

    private static Bitmap? TryDecodeBitmap(byte[] bytes, int decodeWidth = 256)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return decodeWidth > 0 ? Bitmap.DecodeToWidth(ms, decodeWidth) : new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private static HttpClient BuildClient(DesktopConfig cfg)
    {
        var handler = ProxyHttpClientFactory.CreateHandler(cfg.ProxyEnabled, cfg.ProxyAddress, TimeSpan.FromSeconds(10));
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public void Dispose()
    {
        try { _disposeCts.Cancel(); } catch { /* ignore */ }
        try { _disposeCts.Dispose(); } catch { /* ignore */ }
        lock (_memoryLock)
        {
            _memoryMap.Clear();
            _memoryLru.Clear();
            _currentMemoryBytes = 0;
        }
        _failedUntil.Clear();
        _downloadSlots.Dispose();
        if (_injectedHttp != null) return;
        lock (_httpLock)
        {
            try { _http.Dispose(); } catch { /* ignore */ }
        }
    }
}

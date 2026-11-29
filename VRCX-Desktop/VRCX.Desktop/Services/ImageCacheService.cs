using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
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
    private const int MaxMemoryImages = 320;
    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<string, Bitmap> _memory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloadSlots = new(4, 4);
    private readonly object _httpLock = new();
    private HttpClient _http;
    private string _proxyFingerprint;

    public ImageCacheService(DesktopConfigStore store)
    {
        _cacheDir = Path.Combine(store.DataDirectory, "img-cache");
        Directory.CreateDirectory(_cacheDir);
        DesktopConfig cfg = store.LoadConfig();
        _proxyFingerprint = $"{cfg.ProxyEnabled}|{cfg.ProxyAddress?.Trim()}";
        _http = BuildClient(cfg);
    }

    public void RefreshProxy(DesktopConfig cfg)
    {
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

    public void LoadInto(string? url, DesktopConfig cfg, Action<Bitmap> onLoaded)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        string cleanUrl = url.Trim();
        if (_memory.TryGetValue(cleanUrl, out Bitmap? cached))
        {
            Dispatcher.UIThread.Post(() => onLoaded(cached));
            return;
        }

        _ = Task.Run(async () =>
        {
            Bitmap? bmp = await GetOrFetchAsync(cleanUrl, cfg).ConfigureAwait(false);
            if (bmp != null)
            {
                Dispatcher.UIThread.Post(() => onLoaded(bmp));
            }
        });
    }

    public async Task<Bitmap?> GetOrFetchAsync(string url, DesktopConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (_memory.TryGetValue(url, out Bitmap? existing)) return existing;

        Task<Bitmap?> task = _inflight.GetOrAdd(url, u => FetchCoreAsync(u, cfg));
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            _inflight.TryRemove(url, out _);
        }
    }

    private async Task<Bitmap?> FetchCoreAsync(string url, DesktopConfig cfg)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        string diskPath = Path.Combine(_cacheDir, hash + ".img");

        try
        {
            if (File.Exists(diskPath))
            {
                byte[] diskBytes = await File.ReadAllBytesAsync(diskPath).ConfigureAwait(false);
                Bitmap? decoded = TryDecodeBitmap(diskBytes);
                if (decoded != null)
                {
                    StoreInMemory(url, decoded);
                    return decoded;
                }
            }
        }
        catch
        {
            // Ignore corrupt cache entry and re-fetch
        }

        await _downloadSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            HttpClient client;
            lock (_httpLock) { client = _http; }

            Uri? normalizedCloudUri = null;
            if (cfg.IsConfigured &&
                VRCX.SyncPlugin.DualChannelSyncClient.TryNormalizeCloudUrl(cfg.CloudUrl, out string cloudBase) &&
                Uri.TryCreate(cloudBase, UriKind.Absolute, out Uri? cloudUri))
            {
                normalizedCloudUri = cloudUri;
            }

            Uri currentUri = uri;
            HttpResponseMessage? res = null;
            for (int hop = 0; hop < 3; hop++)
            {
                using var req = BuildSafeImageRequest(currentUri, cfg, normalizedCloudUri);
                res = await client.SendAsync(req).ConfigureAwait(false);
                if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                    res.Headers.Location is Uri loc)
                {
                    Uri nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (nextUri.Scheme != Uri.UriSchemeHttps && nextUri.Scheme != Uri.UriSchemeHttp)
                    {
                        break;
                    }
                    // Block HTTPS -> HTTP downgrade when targeting the authenticated cloud host
                    if (normalizedCloudUri != null &&
                        string.Equals(nextUri.Host, normalizedCloudUri.Host, StringComparison.OrdinalIgnoreCase) &&
                        currentUri.Scheme == Uri.UriSchemeHttps && nextUri.Scheme == Uri.UriSchemeHttp)
                    {
                        break;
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
                byte[] bytes = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > 10 * 1024 * 1024) return null;

                Bitmap? bmp = TryDecodeBitmap(bytes);
                if (bmp == null) return null;

                try { await File.WriteAllBytesAsync(diskPath, bytes).ConfigureAwait(false); } catch { /* ignore */ }
                StoreInMemory(url, bmp);
                return bmp;
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            _downloadSlots.Release();
        }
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

    private void StoreInMemory(string url, Bitmap bmp)
    {
        if (_memory.Count >= MaxMemoryImages)
        {
            foreach (string key in _memory.Keys)
            {
                if (_memory.TryRemove(key, out _)) break;
            }
        }
        _memory[url] = bmp;
    }

    private static Bitmap? TryDecodeBitmap(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return Bitmap.DecodeToWidth(ms, 256);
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
        _downloadSlots.Dispose();
        lock (_httpLock)
        {
            try { _http.Dispose(); } catch { /* ignore */ }
        }
    }
}

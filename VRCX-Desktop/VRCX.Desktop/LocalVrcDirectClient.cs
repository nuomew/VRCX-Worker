using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop;

/// <summary>
/// Executes VRChat API & allowlisted third-party requests directly from this Windows PC
/// (residential IP, zero Cloudflare Worker relay quota, supporting Overseas Direct / System Proxy /
/// HTTP / SOCKS / native `vmess://`) with DPAPI-encrypted local cookie jar and automatic sync to Cloud Worker
/// so 24/7 Cloud Cron RSS continues working seamlessly.
/// </summary>
public sealed class LocalVrcDirectClient : IDisposable
{
    public const string VrcUserAgent = "VRCX/2026.11 (Desktop-Cloud)";
    private const int MaxBinaryImageBytes = 15 * 1024 * 1024;

    private static readonly Regex RegionalS3HostRegex = new(
        @"^s3[.-][a-z0-9-]+\.amazonaws\.com$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ExactAllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.vrchat.cloud",
        "vrchat.com",
        "www.vrchat.com",
        "status.vrchat.com",
        "api.avtrdb.com",
        "www.googleapis.com",
        "translation.googleapis.com",
        "api.vrcx.app"
    };

    private readonly DesktopConfigStore _configStore;
    private readonly string _cookieJarPath;
    private readonly object _jarLock = new();
    private readonly object _httpLock = new();
    private readonly HttpClient? _injectedDirectHttp;
    private readonly HttpClient? _injectedCloudHttp;

    private Dictionary<string, string> _cookies = new(StringComparer.OrdinalIgnoreCase);
    private HttpClient _directHttp;
    private string _proxyFingerprint;
    private volatile bool _cloudHydratedAttempted;

    public event Action<string>? CloudUnauthorizedDetected;

    public void ResetCloudHydrationState() => _cloudHydratedAttempted = false;

    public LocalVrcDirectClient(
        DesktopConfigStore configStore,
        HttpClient? injectedDirectHttp = null,
        HttpClient? injectedCloudHttp = null)
    {
        _configStore = configStore;
        _cookieJarPath = Path.Combine(configStore.DataDirectory, "vrc-cookies.dpapi");
        _injectedDirectHttp = injectedDirectHttp;
        _injectedCloudHttp = injectedCloudHttp;

        DesktopConfig cfg = configStore.LoadConfig();
        _proxyFingerprint = BuildProxyFingerprint(cfg);
        _directHttp = injectedDirectHttp ?? BuildDirectClient(cfg);
        LoadCookiesFromDisk();
    }

    public static bool IsAllowedDirectTarget(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        string host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || host == "localhost" || host == "::1") return false;
        if (IPAddress.TryParse(host, out _)) return false;

        if (ExactAllowedHosts.Contains(host)) return true;
        if (host.EndsWith(".vrchat.cloud", StringComparison.Ordinal) ||
            host.EndsWith(".vrchat.com", StringComparison.Ordinal) ||
            host.EndsWith(".vrcdn.cloud", StringComparison.Ordinal))
        {
            return true;
        }
        return RegionalS3HostRegex.IsMatch(host);
    }

    public static bool IsVrchatAuthHost(Uri uri)
    {
        string host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        return host == "api.vrchat.cloud" ||
               host == "vrchat.com" ||
               host == "www.vrchat.com" ||
               host.EndsWith(".vrchat.cloud", StringComparison.Ordinal);
    }

    public void RefreshProxyIfNeeded(DesktopConfig cfg)
    {
        if (_injectedDirectHttp != null) return;
        string fp = BuildProxyFingerprint(cfg);
        lock (_httpLock)
        {
            if (string.Equals(fp, _proxyFingerprint, StringComparison.Ordinal)) return;
            HttpClient old = _directHttp;
            _directHttp = BuildDirectClient(cfg);
            _proxyFingerprint = fp;
            try { old.Dispose(); } catch { /* ignore */ }
        }
    }

    public string GetCookieHeaderString()
    {
        lock (_jarLock)
        {
            return SerializeCookieHeader(_cookies);
        }
    }

    public async Task<string> GetCookiesWithCloudFallbackAsync(DesktopConfig cfg, CancellationToken ct)
    {
        string local = GetCookieHeaderString();
        if (!string.IsNullOrEmpty(local) || _cloudHydratedAttempted || !cfg.IsConfigured)
        {
            return local;
        }
        await TryHydrateCookiesFromCloudAsync(cfg, ct).ConfigureAwait(false);
        return GetCookieHeaderString();
    }

    public async Task SetCookiesAsync(DesktopConfig cfg, string? rawCookieString, bool syncToCloud, CancellationToken ct)
    {
        lock (_jarLock)
        {
            _cookies = ParseCookieString(rawCookieString);
            SaveCookiesToDiskLocked();
        }
        if (syncToCloud && cfg.IsConfigured)
        {
            await PushCookiesToCloudSafelyAsync(cfg, GetCookieHeaderString(), isDelete: false, ct).ConfigureAwait(false);
        }
    }

    public async Task ClearCookiesAsync(DesktopConfig cfg, bool syncToCloud, CancellationToken ct)
    {
        lock (_jarLock)
        {
            _cookies.Clear();
            SaveCookiesToDiskLocked();
        }
        if (syncToCloud && cfg.IsConfigured)
        {
            await PushCookiesToCloudSafelyAsync(cfg, string.Empty, isDelete: true, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Executes one VRCX `WebApi.ExecuteJson` payload directly from this PC.
    /// Automatically pulls saved cloud cookies on cold start if local jar is empty,
    /// and syncs updated `Set-Cookie` auth sessions back to Cloud Worker in the background.
    /// </summary>
    public async Task<JObject> ExecuteDirectAsync(DesktopConfig cfg, JObject options, CancellationToken ct)
    {
        string rawUrl = (options.Value<string>("url") ?? string.Empty).Trim();
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? targetUri) || !IsAllowedDirectTarget(targetUri))
        {
            return new JObject
            {
                ["status"] = 403,
                ["data"] = $"Direct target host is not in allowlist: {rawUrl}",
                ["route"] = "desktop_local_direct"
            };
        }

        RefreshProxyIfNeeded(cfg);

        bool sendVrcCookies = IsVrchatAuthHost(targetUri);
        if (sendVrcCookies && string.IsNullOrEmpty(GetCookieHeaderString()) && !_cloudHydratedAttempted && cfg.IsConfigured)
        {
            await TryHydrateCookiesFromCloudAsync(cfg, ct).ConfigureAwait(false);
        }

        string methodStr = (options.Value<string>("method") ?? "GET").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(methodStr)) methodStr = "GET";

        using var req = new HttpRequestMessage(new HttpMethod(methodStr), targetUri);
        req.Headers.TryAddWithoutValidation("User-Agent", VrcUserAgent);

        if (sendVrcCookies)
        {
            string cookieHeader = GetCookieHeaderString();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }
        }

        if (options["headers"] is JObject customHeaders)
        {
            foreach (JProperty prop in customHeaders.Properties())
            {
                string key = prop.Name;
                if (key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string val = prop.Value?.ToString() ?? string.Empty;
                if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                req.Headers.TryAddWithoutValidation(key, val);
            }
        }

        AttachRequestBody(req, options, methodStr);

        HttpResponseMessage res;
        try
        {
            res = await SendDirectWithSafeRedirectAsync(GetDirectClient(), req, targetUri, options, methodStr, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new JObject
            {
                ["status"] = -1,
                ["data"] = ex.Message,
                ["route"] = "desktop_local_direct"
            };
        }

        using (res)
        {
            bool cookieUpdated = false;
            if (sendVrcCookies && res.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies))
            {
                cookieUpdated = MergeSetCookies(setCookies);
            }

            if (cookieUpdated && cfg.IsConfigured)
            {
                string latestCookies = GetCookieHeaderString();
                _ = Task.Run(() => PushCookiesToCloudSafelyAsync(cfg.Clone(), latestCookies, isDelete: false, CancellationToken.None));
            }

            string contentType = res.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? string.Empty;
            byte[] rawBytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

            string responseData;
            if ((contentType.StartsWith("image/", StringComparison.Ordinal) || contentType == "application/octet-stream") &&
                rawBytes.Length <= MaxBinaryImageBytes)
            {
                string mime = string.IsNullOrEmpty(contentType) ? "image/png" : contentType;
                responseData = $"data:{mime};base64,{Convert.ToBase64String(rawBytes)}";
            }
            else
            {
                responseData = Encoding.UTF8.GetString(rawBytes);
            }

            return new JObject
            {
                ["status"] = (int)res.StatusCode,
                ["data"] = responseData,
                ["route"] = "desktop_local_direct"
            };
        }
    }

    private static void AttachRequestBody(HttpRequestMessage req, JObject options, string methodStr)
    {
        bool uploadImage = options.Value<bool?>("uploadImage") == true ||
                           options.Value<bool?>("uploadImageLegacy") == true ||
                           options.Value<bool?>("uploadImagePrint") == true ||
                           options.Value<bool?>("uploadPrintImage") == true;
        bool uploadFilePut = options.Value<bool?>("uploadFilePUT") == true;

        if (uploadImage)
        {
            string? imageData = options.Value<string>("imageData");
            byte[] imgBytes = DecodeBase64DataUrl(imageData);
            var multipart = new MultipartFormDataContent();
            string fieldName = options.Value<bool?>("uploadImagePrint") == true || options.Value<bool?>("uploadPrintImage") == true
                ? "image"
                : "file";
            var fileContent = new ByteArrayContent(imgBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            multipart.Add(fileContent, fieldName, "image.png");

            if (options["postData"] is JObject postObj)
            {
                foreach (JProperty p in postObj.Properties())
                {
                    multipart.Add(new StringContent(p.Value?.ToString() ?? string.Empty, Encoding.UTF8), p.Name);
                }
            }
            req.Content = multipart;
            return;
        }

        if (uploadFilePut)
        {
            string? fileData = options.Value<string>("fileData");
            byte[] fileBytes = DecodeBase64DataUrl(fileData);
            var binContent = new ByteArrayContent(fileBytes);
            string mime = options.Value<string>("fileMIME") ?? "application/octet-stream";
            binContent.Headers.ContentType = MediaTypeHeaderValue.Parse(mime);
            string? md5 = options.Value<string>("fileMD5");
            if (!string.IsNullOrWhiteSpace(md5))
            {
                binContent.Headers.TryAddWithoutValidation("Content-MD5", md5);
            }
            req.Content = binContent;
            return;
        }

        if (methodStr == "GET" || methodStr == "HEAD")
        {
            return;
        }

        JToken? bodyToken = options["body"];
        if (bodyToken != null && bodyToken.Type != JTokenType.Null)
        {
            string bodyStr = bodyToken.Type == JTokenType.String
                ? bodyToken.Value<string>() ?? string.Empty
                : bodyToken.ToString(Formatting.None);
            string contentType = options["headers"]?["Content-Type"]?.Value<string>() ?? "application/json";
            req.Content = new StringContent(bodyStr, Encoding.UTF8, contentType);
        }
    }

    private static byte[] DecodeBase64DataUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<byte>();
        int comma = raw.IndexOf(',');
        string b64 = comma >= 0 ? raw.Substring(comma + 1) : raw;
        return Convert.FromBase64String(b64);
    }

    private bool MergeSetCookies(IEnumerable<string> setCookieHeaders)
    {
        bool changed = false;
        lock (_jarLock)
        {
            foreach (string rawHeader in setCookieHeaders)
            {
                if (string.IsNullOrWhiteSpace(rawHeader)) continue;
                string firstSegment = rawHeader.Split(';')[0].Trim();
                int eqIdx = firstSegment.IndexOf('=');
                if (eqIdx <= 0) continue;
                string name = firstSegment.Substring(0, eqIdx).Trim();
                string value = firstSegment.Substring(eqIdx + 1).Trim();
                if (string.IsNullOrEmpty(name)) continue;

                bool expired = rawHeader.Contains("Max-Age=0", StringComparison.OrdinalIgnoreCase) ||
                               rawHeader.Contains("Expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase) ||
                               string.IsNullOrEmpty(value);
                if (expired)
                {
                    if (_cookies.Remove(name)) changed = true;
                }
                else if (!_cookies.TryGetValue(name, out string? existing) || !string.Equals(existing, value, StringComparison.Ordinal))
                {
                    _cookies[name] = value;
                    changed = true;
                }
            }
            if (changed)
            {
                SaveCookiesToDiskLocked();
            }
        }
        return changed;
    }

    private static void ApplyCloudRequestAuth(HttpRequestMessage req, DesktopConfig cfg)
    {
        if (cfg.CanRunSyncKey)
        {
            HmacSigner.ApplySyncAuthHeaders(req, cfg.ToAgentConfig());
        }
        else
        {
            req.Headers.TryAddWithoutValidation("X-Device-Id", HmacSigner.ResolveDeviceId(cfg.ToAgentConfig()));
        }
        if (!string.IsNullOrWhiteSpace(cfg.CloudSessionCookie))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cfg.CloudSessionCookie);
        }
    }

    private static HttpRequestMessage CloneRequestForRedirect(HttpRequestMessage source, Uri nextUri, HttpMethod method, bool keepBody, bool keepSensitiveAuth)
    {
        var req = new HttpRequestMessage(method, nextUri);
        foreach (var h in source.Headers)
        {
            if (!keepSensitiveAuth && (h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                                       h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                                       h.Key.Equals("X-Sync-Key", StringComparison.OrdinalIgnoreCase) ||
                                       h.Key.Equals("X-Device-Id", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            req.Headers.TryAddWithoutValidation(h.Key, h.Value);
        }
        if (keepBody && source.Content != null)
        {
            byte[] bytes = source.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var cloned = new ByteArrayContent(bytes);
            foreach (var ch in source.Content.Headers)
            {
                cloned.Headers.TryAddWithoutValidation(ch.Key, ch.Value);
            }
            req.Content = cloned;
        }
        return req;
    }

    private async Task<HttpResponseMessage> SendDirectWithSafeRedirectAsync(
        HttpClient client,
        HttpRequestMessage initialReq,
        Uri initialUri,
        JObject options,
        string methodStr,
        CancellationToken ct)
    {
        Uri currentUri = initialUri;
        HttpRequestMessage currentReq = initialReq;
        bool disposeCurrent = false;
        try
        {
            for (int hop = 0; hop < 3; hop++)
            {
                HttpResponseMessage res = await client.SendAsync(currentReq, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                    res.Headers.Location is Uri loc)
                {
                    Uri nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (!IsAllowedDirectTarget(nextUri))
                    {
                        res.Dispose();
                        return new HttpResponseMessage(HttpStatusCode.Forbidden)
                        {
                            Content = new StringContent($"Redirect blocked by direct target allowlist: {nextUri}")
                        };
                    }
                    bool useGet = (int)res.StatusCode == 303 ||
                                  (((int)res.StatusCode is 301 or 302) && methodStr != "GET" && methodStr != "HEAD");
                    HttpMethod nextMethod = useGet ? HttpMethod.Get : new HttpMethod(methodStr);
                    bool keepAuth = IsVrchatAuthHost(nextUri) && IsVrchatAuthHost(currentUri);
                    HttpRequestMessage nextReq = CloneRequestForRedirect(currentReq, nextUri, nextMethod, keepBody: !useGet, keepSensitiveAuth: keepAuth);
                    if (keepAuth && IsVrchatAuthHost(nextUri))
                    {
                        string cookieHeader = GetCookieHeaderString();
                        if (!string.IsNullOrEmpty(cookieHeader))
                        {
                            nextReq.Headers.Remove("Cookie");
                            nextReq.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                        }
                    }
                    res.Dispose();
                    if (disposeCurrent) currentReq.Dispose();
                    currentReq = nextReq;
                    currentUri = nextUri;
                    disposeCurrent = true;
                    continue;
                }
                return res;
            }
            return await client.SendAsync(currentReq, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        finally
        {
            if (disposeCurrent) currentReq.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendCloudDirectWithSafeRedirectAsync(
        HttpClient client,
        DesktopConfig cfg,
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken ct)
    {
        string targetUrl = url;
        for (int hop = 0; hop < 3; hop++)
        {
            using var req = new HttpRequestMessage(method, targetUrl);
            ApplyCloudRequestAuth(req, cfg);
            if (jsonBody != null && method != HttpMethod.Get && method != HttpMethod.Head)
            {
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }
            HttpResponseMessage res = await client.SendAsync(req, ct).ConfigureAwait(false);
            if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                res.Headers.Location is Uri loc)
            {
                Uri current = new(targetUrl);
                Uri next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                bool sameHost = string.Equals(current.Host, next.Host, StringComparison.OrdinalIgnoreCase);
                bool httpToHttpsUpgrade = current.Scheme == Uri.UriSchemeHttp && next.Scheme == Uri.UriSchemeHttps &&
                                          current.IsDefaultPort && next.IsDefaultPort;
                bool sameSchemeAndPort = string.Equals(current.Scheme, next.Scheme, StringComparison.OrdinalIgnoreCase) &&
                                         current.Port == next.Port;
                if (sameHost && (httpToHttpsUpgrade || (next.Scheme == Uri.UriSchemeHttps && sameSchemeAndPort) || sameSchemeAndPort))
                {
                    if ((int)res.StatusCode == 303 && method != HttpMethod.Get && method != HttpMethod.Head)
                    {
                        method = HttpMethod.Get;
                        jsonBody = null;
                    }
                    res.Dispose();
                    targetUrl = next.AbsoluteUri;
                    continue;
                }
            }
            return res;
        }
        using var finalReq = new HttpRequestMessage(method, targetUrl);
        ApplyCloudRequestAuth(finalReq, cfg);
        if (jsonBody != null && method != HttpMethod.Get && method != HttpMethod.Head)
        {
            finalReq.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        return await client.SendAsync(finalReq, ct).ConfigureAwait(false);
    }

    private async Task TryHydrateCookiesFromCloudAsync(DesktopConfig cfg, CancellationToken ct)
    {
        _cloudHydratedAttempted = true;
        if (!VRCX.SyncPlugin.DualChannelSyncClient.TryNormalizeCloudUrl(cfg.CloudUrl, out string baseUrl))
        {
            return;
        }
        try
        {
            HttpClient client = _injectedCloudHttp ?? GetDirectClient();
            using HttpResponseMessage res = await SendCloudDirectWithSafeRedirectAsync(
                client, cfg, HttpMethod.Get, baseUrl + "/api/vrc/cookies", null, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                CloudUnauthorizedDetected?.Invoke("云端身份凭证已失效（401），请重新验证同步密钥或访问密码。");
                return;
            }
            if (!res.IsSuccessStatusCode) return;
            string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JObject root = JObject.Parse(text);
            string? cloudCookies = root["data"]?["cookies"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(cloudCookies))
            {
                lock (_jarLock)
                {
                    if (_cookies.Count == 0)
                    {
                        _cookies = ParseCookieString(cloudCookies);
                        SaveCookiesToDiskLocked();
                    }
                }
            }
        }
        catch
        {
            // Non-fatal: user can still sign in directly
        }
    }

    private async Task PushCookiesToCloudSafelyAsync(DesktopConfig cfg, string cookies, bool isDelete, CancellationToken ct)
    {
        if (!VRCX.SyncPlugin.DualChannelSyncClient.TryNormalizeCloudUrl(cfg.CloudUrl, out string baseUrl))
        {
            return;
        }
        try
        {
            HttpClient client = _injectedCloudHttp ?? GetDirectClient();
            HttpMethod method = isDelete ? HttpMethod.Delete : HttpMethod.Put;
            string? body = isDelete ? null : JsonConvert.SerializeObject(new { cookies });
            using HttpResponseMessage res = await SendCloudDirectWithSafeRedirectAsync(
                client, cfg, method, baseUrl + "/api/vrc/cookies", body, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                CloudUnauthorizedDetected?.Invoke("云端身份凭证已失效（401），请重新验证同步密钥或访问密码。");
            }
        }
        catch
        {
            // Best-effort cloud sync; local session stays valid
        }
    }

    private void LoadCookiesFromDisk()
    {
        lock (_jarLock)
        {
            try
            {
                if (!File.Exists(_cookieJarPath)) return;
                byte[] cipher = File.ReadAllBytes(_cookieJarPath);
                byte[] plain = OperatingSystem.IsWindows()
                    ? ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser)
                    : cipher;
                string json = Encoding.UTF8.GetString(plain);
                var parsed = JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
                if (parsed != null)
                {
                    _cookies = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch
            {
                _cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private void SaveCookiesToDiskLocked()
    {
        try
        {
            string json = JsonConvert.SerializeObject(_cookies);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] bytes = OperatingSystem.IsWindows()
                ? ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser)
                : plain;
            string tmp = $"{_cookieJarPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, _cookieJarPath, overwrite: true);
        }
        catch
        {
            // Ignore disk write failure
        }
    }

    private static Dictionary<string, string> ParseCookieString(string? raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return dict;
        foreach (string part in raw.Split(';'))
        {
            int idx = part.IndexOf('=');
            if (idx <= 0) continue;
            string k = part.Substring(0, idx).Trim();
            string v = part.Substring(idx + 1).Trim();
            if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
            {
                dict[k] = v;
            }
        }
        return dict;
    }

    private static string SerializeCookieHeader(Dictionary<string, string> jar)
    {
        if (jar.Count == 0) return string.Empty;
        return string.Join("; ", jar.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private HttpClient GetDirectClient()
    {
        lock (_httpLock)
        {
            return _directHttp;
        }
    }

    private static HttpClient BuildDirectClient(DesktopConfig cfg)
    {
        // UseCookies=false & AllowAutoRedirect=false so SSRF allowlist & cookie boundaries are verified on every single hop.
        var handler = ProxyHttpClientFactory.CreateHandler(cfg.ProxyEnabled, cfg.ProxyAddress, TimeSpan.FromSeconds(15));
        handler.UseCookies = false;
        handler.AllowAutoRedirect = false;
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    private static string BuildProxyFingerprint(DesktopConfig cfg) =>
        $"{cfg.ProxyEnabled}|{cfg.ProxyAddress?.Trim()}";

    public void Dispose()
    {
        if (_injectedDirectHttp == null)
        {
            lock (_httpLock)
            {
                try { _directHttp.Dispose(); } catch { /* ignore */ }
            }
        }
    }
}

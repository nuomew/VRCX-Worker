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
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop;

/// <summary>
/// Executes VRChat API & allowlisted third-party requests directly from this Windows PC
/// (residential IP, zero Cloudflare Worker relay quota, supporting Overseas Direct / System Proxy /
/// HTTP / SOCKS / native `vmess://`) with DPAPI-encrypted local cookie jar and serialized, version-checked
/// Base64 JSON sync to Cloud Worker so 24/7 Cloud Cron RSS continues working seamlessly without clobbering active sessions.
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
    private readonly SemaphoreSlim _hydrateLock = new(1, 1);
    private readonly SemaphoreSlim _cloudSyncLock = new(1, 1);
    private readonly HttpClient? _injectedDirectHttp;
    private readonly HttpClient? _injectedCloudHttp;

    private Dictionary<string, string> _cookies = new(StringComparer.OrdinalIgnoreCase);
    private long _jarVersion;
    private HttpClient _directHttp;
    private string _proxyFingerprint;
    private volatile bool _cloudHydratedAttempted;
    private int _disposed;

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

    private static bool IsTwoFactorOrLogoutPath(Uri uri)
    {
        string path = uri.AbsolutePath ?? string.Empty;
        return path.Contains("/auth/twofactorauth/", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith("/logout", StringComparison.OrdinalIgnoreCase);
    }

    public void RefreshProxyIfNeeded(DesktopConfig cfg)
    {
        if (_injectedDirectHttp != null || Volatile.Read(ref _disposed) != 0) return;
        string fp = BuildProxyFingerprint(cfg);
        lock (_httpLock)
        {
            if (string.Equals(fp, _proxyFingerprint, StringComparison.Ordinal)) return;
            // Replace reference without synchronously disposing the previous HttpClient so in-flight RTTs never crash.
            _directHttp = BuildDirectClient(cfg);
            _proxyFingerprint = fp;
        }
    }

    public bool HasLocalCookies
    {
        get
        {
            lock (_jarLock)
            {
                return _cookies.Count > 0;
            }
        }
    }

    /// <summary>
    /// True only when the local jar actually contains a non-empty VRChat `auth` session cookie
    /// (ignoring auxiliary Cloudflare/CDN cookies such as `__cf_bm`).
    /// </summary>
    public bool HasLocalAuthCookie
    {
        get
        {
            lock (_jarLock)
            {
                return HasAuthCookieLocked();
            }
        }
    }

    private bool HasAuthCookieLocked() =>
        _cookies.TryGetValue("auth", out string? val) && !string.IsNullOrWhiteSpace(val);

    public string GetCookieHeaderString()
    {
        lock (_jarLock)
        {
            return SerializeCookieHeader(_cookies);
        }
    }

    private (long Version, Dictionary<string, string> Snapshot) GetCookiesVersionedSnapshot()
    {
        lock (_jarLock)
        {
            return (_jarVersion, new Dictionary<string, string>(_cookies, StringComparer.OrdinalIgnoreCase));
        }
    }

    public async Task<string> GetCookiesWithCloudFallbackAsync(DesktopConfig cfg, CancellationToken ct)
    {
        string local = GetCookieHeaderString();
        if (!string.IsNullOrEmpty(local) || _cloudHydratedAttempted || !cfg.IsConfigured)
        {
            return local;
        }
        await TryHydrateCookiesFromCloudAsync(cfg, ct, forceRefresh: false).ConfigureAwait(false);
        return GetCookieHeaderString();
    }

    public async Task SetCookiesAsync(DesktopConfig cfg, string? rawCookieString, bool syncToCloud, CancellationToken ct)
    {
        long version;
        Dictionary<string, string> snapshot;
        lock (_jarLock)
        {
            _cookies = DecodeCloudCookiePayload(rawCookieString);
            _jarVersion++;
            version = _jarVersion;
            SaveCookiesToDiskLocked();
            snapshot = new Dictionary<string, string>(_cookies, StringComparer.OrdinalIgnoreCase);
        }
        if (syncToCloud && cfg.IsConfigured)
        {
            await PushCookiesToCloudSafelyAsync(cfg, snapshot, version, isDelete: snapshot.Count == 0, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> ClearCookiesAsync(DesktopConfig cfg, bool syncToCloud, CancellationToken ct)
    {
        long version;
        lock (_jarLock)
        {
            _cookies.Clear();
            _jarVersion++;
            version = _jarVersion;
            SaveCookiesToDiskLocked();
        }
        if (syncToCloud && cfg.IsConfigured)
        {
            return await PushCookiesToCloudSafelyAsync(
                cfg,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                version,
                isDelete: true,
                ct).ConfigureAwait(false);
        }
        return true;
    }

    private static bool HasExplicitAuthorizationHeader(JObject options)
    {
        if (options["headers"] is not JObject customHeaders) return false;
        foreach (JProperty prop in customHeaders.Properties())
        {
            if (prop.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(prop.Value?.ToString()))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Executes one VRCX `WebApi.ExecuteJson` payload directly from this PC.
    /// Automatically pulls saved cloud Base64 JSON cookies on cold start if local jar has no `auth` cookie,
    /// isolates explicit Basic Auth logins from stale cookies, and syncs updated 2xx auth sessions back to Cloud Worker.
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
        bool hasExplicitAuthHeader = HasExplicitAuthorizationHeader(options);

        // Explicit Basic Auth login/account-switch must start clean (matching Worker vrcProxy.ts:1182-1183)
        // and never hydrate or transmit stale account cookies alongside new credentials.
        if (sendVrcCookies && !hasExplicitAuthHeader && !HasLocalAuthCookie && !_cloudHydratedAttempted && cfg.IsConfigured)
        {
            await TryHydrateCookiesFromCloudAsync(cfg, ct, forceRefresh: false).ConfigureAwait(false);
        }

        string methodStr = (options.Value<string>("method") ?? "GET").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(methodStr)) methodStr = "GET";

        HttpResponseMessage? res = null;
        List<string> redirectSetCookies = new();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                redirectSetCookies.Clear();
                using HttpRequestMessage req = BuildDirectRequest(targetUri, methodStr, options, sendVrcCookies, hasExplicitAuthHeader);
                try
                {
                    res = await SendDirectWithSafeRedirectAsync(
                        GetDirectClient(), req, targetUri, methodStr, hasExplicitAuthHeader, redirectSetCookies, ct).ConfigureAwait(false);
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

                // If direct VRChat auth returned 401 on a normal cookie-authenticated request (excluding Basic Auth,
                // 2FA verify, and logout), pull the latest cloud Base64 JSON jar once and retry.
                if (attempt == 0 &&
                    sendVrcCookies &&
                    !hasExplicitAuthHeader &&
                    !IsTwoFactorOrLogoutPath(targetUri) &&
                    res.StatusCode == HttpStatusCode.Unauthorized &&
                    cfg.IsConfigured)
                {
                    bool refreshed = await TryHydrateCookiesFromCloudAsync(cfg, ct, forceRefresh: true).ConfigureAwait(false);
                    if (refreshed)
                    {
                        res.Dispose();
                        res = null;
                        continue;
                    }
                }
                break;
            }

            if (res == null)
            {
                return new JObject
                {
                    ["status"] = -1,
                    ["data"] = "No HTTP response received.",
                    ["route"] = "desktop_local_direct"
                };
            }

            if (sendVrcCookies && res.IsSuccessStatusCode)
            {
                var allSetCookies = new List<string>(redirectSetCookies);
                if (res.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? finalSetCookies))
                {
                    allSetCookies.AddRange(finalSetCookies);
                }

                if (allSetCookies.Count > 0)
                {
                    // Explicit Basic Auth 2xx login establishes a fresh session jar so previous account twoFactorAuth never leaks.
                    bool cookieUpdated = MergeSetCookies(allSetCookies, replaceExistingJar: hasExplicitAuthHeader, out long newVersion, out bool hasValidAuth, out Dictionary<string, string>? syncSnapshot);

                    // Guardrail: ONLY sync 2xx responses that hold a valid non-empty `auth` cookie to Cloud Vault.
                    // Never allow 401/403, auxiliary __cf_bm cookies, or Max-Age=0 wipes to clobber/delete an active Cloud session.
                    if (cookieUpdated && hasValidAuth && syncSnapshot != null && cfg.IsConfigured)
                    {
                        DesktopConfig cfgSnapshot = cfg.Clone();
                        long pushVersion = newVersion;
                        _ = Task.Run(() => PushCookiesToCloudSafelyAsync(cfgSnapshot, syncSnapshot, pushVersion, isDelete: false, CancellationToken.None));
                    }
                }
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
        finally
        {
            res?.Dispose();
        }
    }

    /// <summary>
    /// Fetches raw image bytes directly via local proxy and DPAPI cookie jar for allowlisted HTTPS targets.
    /// </summary>
    public async Task<byte[]?> TryFetchDirectImageBytesAsync(DesktopConfig cfg, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out Uri? targetUri) ||
            !IsAllowedDirectTarget(targetUri))
        {
            return null;
        }

        RefreshProxyIfNeeded(cfg);
        bool sendVrcCookies = IsVrchatAuthHost(targetUri);

        if (sendVrcCookies && !HasLocalAuthCookie && !_cloudHydratedAttempted && cfg.IsConfigured)
        {
            await TryHydrateCookiesFromCloudAsync(cfg, ct, forceRefresh: false).ConfigureAwait(false);
        }

        HttpResponseMessage? res = null;
        var redirectSetCookies = new List<string>();
        try
        {
            var opts = new JObject { ["url"] = targetUri.AbsoluteUri, ["method"] = "GET" };
            for (int attempt = 0; attempt < 2; attempt++)
            {
                redirectSetCookies.Clear();
                using HttpRequestMessage req = BuildDirectRequest(targetUri, "GET", opts, sendVrcCookies, hasExplicitAuthHeader: false);
                res = await SendDirectWithSafeRedirectAsync(
                    GetDirectClient(), req, targetUri, "GET", hasExplicitAuthHeader: false, redirectSetCookies, ct).ConfigureAwait(false);

                if (attempt == 0 &&
                    sendVrcCookies &&
                    res.StatusCode == HttpStatusCode.Unauthorized &&
                    cfg.IsConfigured)
                {
                    bool refreshed = await TryHydrateCookiesFromCloudAsync(cfg, ct, forceRefresh: true).ConfigureAwait(false);
                    if (refreshed)
                    {
                        res.Dispose();
                        res = null;
                        continue;
                    }
                }
                break;
            }

            if (res == null || !res.IsSuccessStatusCode)
            {
                return null;
            }

            byte[] bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return bytes.Length > 0 && bytes.Length <= MaxBinaryImageBytes ? bytes : null;
        }
        finally
        {
            res?.Dispose();
        }
    }

    private HttpRequestMessage BuildDirectRequest(
        Uri targetUri,
        string methodStr,
        JObject options,
        bool sendVrcCookies,
        bool hasExplicitAuthHeader)
    {
        var req = new HttpRequestMessage(new HttpMethod(methodStr), targetUri);
        req.Headers.TryAddWithoutValidation("User-Agent", VrcUserAgent);

        if (sendVrcCookies && !hasExplicitAuthHeader)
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
                    key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string val = prop.Value?.ToString() ?? string.Empty;
                req.Headers.TryAddWithoutValidation(key, val);
            }
        }

        AttachRequestBody(req, options, methodStr);
        return req;
    }

    private static void AttachRequestBody(HttpRequestMessage req, JObject options, string methodStr)
    {
        bool isLegacy = options.Value<bool?>("uploadImageLegacy") == true;
        bool isPrintUpload = options.Value<bool?>("uploadImagePrint") == true ||
                             options.Value<bool?>("uploadPrintImage") == true;
        bool uploadImage = options.Value<bool?>("uploadImage") == true || isLegacy || isPrintUpload;
        bool uploadFilePut = options.Value<bool?>("uploadFilePUT") == true;

        if (uploadImage)
        {
            string? imageData = options.Value<string>("imageData");
            byte[] imgBytes = DecodeBase64DataUrl(imageData);
            var multipart = new MultipartFormDataContent();
            string fieldName = (isLegacy || isPrintUpload) ? "image" : "file";
            var fileContent = new ByteArrayContent(imgBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            multipart.Add(fileContent, fieldName, isLegacy ? "image.png" : (isPrintUpload ? "image" : "blob"));

            JToken? postToken = options["postData"];
            if (postToken != null)
            {
                if (isLegacy)
                {
                    string jsonText = postToken.Type == JTokenType.String
                        ? (postToken.Value<string>() ?? "{}")
                        : postToken.ToString(Newtonsoft.Json.Formatting.None);
                    multipart.Add(new StringContent(jsonText, Encoding.UTF8), "data");
                }
                else
                {
                    JObject? postObj = postToken as JObject;
                    if (postObj == null && postToken.Type == JTokenType.String)
                    {
                        try { postObj = JObject.Parse(postToken.Value<string>() ?? "{}"); }
                        catch { postObj = null; }
                    }
                    if (postObj != null)
                    {
                        foreach (JProperty p in postObj.Properties())
                        {
                            multipart.Add(new StringContent(p.Value?.ToString() ?? string.Empty, Encoding.UTF8), p.Name);
                        }
                    }
                    else if (postToken.Type == JTokenType.String)
                    {
                        multipart.Add(new StringContent(postToken.Value<string>() ?? string.Empty, Encoding.UTF8), "data");
                    }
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
            string rawCt = options["headers"]?["Content-Type"]?.Value<string>() ?? "application/json";
            string mediaType = rawCt.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(mediaType)) mediaType = "application/json";
            req.Content = new StringContent(bodyStr, Encoding.UTF8, mediaType);
        }
    }

    private static byte[] DecodeBase64DataUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<byte>();
        int comma = raw.IndexOf(',');
        string b64 = comma >= 0 ? raw.Substring(comma + 1) : raw;
        return Convert.FromBase64String(b64);
    }

    private bool MergeSetCookies(
        IEnumerable<string> setCookieHeaders,
        bool replaceExistingJar,
        out long newVersion,
        out bool hasValidAuth,
        out Dictionary<string, string>? syncSnapshot)
    {
        bool changed = false;
        syncSnapshot = null;
        lock (_jarLock)
        {
            if (replaceExistingJar && _cookies.Count > 0)
            {
                _cookies.Clear();
                changed = true;
            }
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
                else
                {
                    bool existed = _cookies.TryGetValue(name, out string? existing);
                    if (!existed || !string.Equals(existing, value, StringComparison.Ordinal))
                    {
                        // Remove first so canonical upstream key casing (e.g. `auth` instead of `Auth`) is always preserved.
                        _cookies.Remove(name);
                        _cookies[name] = value;
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                _jarVersion++;
                SaveCookiesToDiskLocked();
            }
            newVersion = _jarVersion;
            hasValidAuth = HasAuthCookieLocked();
            if (changed && hasValidAuth)
            {
                syncSnapshot = new Dictionary<string, string>(_cookies, StringComparer.OrdinalIgnoreCase);
            }
        }
        return changed;
    }

    private static void ApplyCloudRequestAuth(HttpRequestMessage req, DesktopConfig cfg, Uri requestUri)
    {
        if (cfg.CanRunSyncKey)
        {
            HmacSigner.ApplySyncAuthHeaders(req, cfg.ToAgentConfig());
            string secret = (cfg.SyncSecret ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(secret))
            {
                req.Headers.Remove("X-Sync-Key");
                req.Headers.TryAddWithoutValidation("X-Sync-Key", secret);
            }
        }
        else
        {
            req.Headers.TryAddWithoutValidation("X-Device-Id", HmacSigner.ResolveDeviceId(cfg.ToAgentConfig()));
            if (!string.IsNullOrWhiteSpace(cfg.CloudSessionCookie))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cfg.CloudSessionCookie);
            }
        }

        string origin = requestUri.GetLeftPart(UriPartial.Authority);
        if (!string.IsNullOrEmpty(origin))
        {
            req.Headers.Remove("Origin");
            req.Headers.TryAddWithoutValidation("Origin", origin);
        }
    }

    private static async Task<HttpRequestMessage> CloneRequestForRedirectAsync(
        HttpRequestMessage source,
        Uri nextUri,
        HttpMethod method,
        bool keepBody,
        bool keepSensitiveAuth,
        CancellationToken ct)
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
            byte[] bytes = await source.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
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
        string methodStr,
        bool hasExplicitAuthHeader,
        List<string> collectedSetCookies,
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
                    if (IsVrchatAuthHost(currentUri) && res.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? hopSetCookies))
                    {
                        collectedSetCookies.AddRange(hopSetCookies);
                    }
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
                    HttpRequestMessage nextReq = await CloneRequestForRedirectAsync(
                        currentReq, nextUri, nextMethod, keepBody: !useGet, keepSensitiveAuth: keepAuth, ct).ConfigureAwait(false);
                    if (keepAuth && !hasExplicitAuthHeader && IsVrchatAuthHost(nextUri))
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
            Uri targetUri = new(targetUrl);
            using var req = new HttpRequestMessage(method, targetUri);
            ApplyCloudRequestAuth(req, cfg, targetUri);
            if (jsonBody != null && method != HttpMethod.Get && method != HttpMethod.Head)
            {
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }
            HttpResponseMessage res = await client.SendAsync(req, ct).ConfigureAwait(false);
            if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                res.Headers.Location is Uri loc)
            {
                Uri current = targetUri;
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
        Uri finalUri = new(targetUrl);
        using var finalReq = new HttpRequestMessage(method, finalUri);
        ApplyCloudRequestAuth(finalReq, cfg, finalUri);
        if (jsonBody != null && method != HttpMethod.Get && method != HttpMethod.Head)
        {
            finalReq.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        return await client.SendAsync(finalReq, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryHydrateCookiesFromCloudAsync(DesktopConfig cfg, CancellationToken ct, bool forceRefresh = false)
    {
        if (!HmacSigner.TryNormalizeCloudUrl(cfg.CloudUrl, out string baseUrl))
        {
            return false;
        }
        RefreshProxyIfNeeded(cfg);

        await _hydrateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && (HasLocalAuthCookie || _cloudHydratedAttempted))
            {
                return false;
            }
            long startVersion = Volatile.Read(ref _jarVersion);

            HttpClient client = _injectedCloudHttp ?? GetDirectClient();
            using HttpResponseMessage res = await SendCloudDirectWithSafeRedirectAsync(
                client, cfg, HttpMethod.Get, baseUrl + "/api/vrc/cookies", null, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                const string msg = "云端身份凭证已失效（401），请重新验证同步密钥或访问密码。";
                CloudUnauthorizedDetected?.Invoke(msg);
                throw new CloudUnauthorizedException(msg);
            }
            if (!res.IsSuccessStatusCode) return false;
            string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('<')) return false;

            JObject? root = TryParseJsonObjectNoDateMutation(text);
            if (root == null || root["ok"]?.Value<bool>() != true || root["data"] is not JObject dataObj)
            {
                return false;
            }

            _cloudHydratedAttempted = true;
            string? cloudCookies = dataObj["cookies"]?.Value<string>();
            Dictionary<string, string> parsed = DecodeCloudCookiePayload(cloudCookies);

            lock (_jarLock)
            {
                // Abort if another explicit write/logout occurred while hydration was in-flight (prevents logout resurrection).
                if (_jarVersion != startVersion)
                {
                    return false;
                }
                if (parsed.Count == 0)
                {
                    if (forceRefresh && _cookies.Count > 0)
                    {
                        _cookies.Clear();
                        _jarVersion++;
                        SaveCookiesToDiskLocked();
                    }
                    return false;
                }
                if (!forceRefresh && HasAuthCookieLocked())
                {
                    return false;
                }
                if (AreCookieDictionariesEqual(_cookies, parsed))
                {
                    return false;
                }
                _cookies = parsed;
                _jarVersion++;
                SaveCookiesToDiskLocked();
                return true;
            }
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
            // Non-fatal transient failure: leave _cloudHydratedAttempted untouched so later retries can still hydrate
            return false;
        }
        finally
        {
            _hydrateLock.Release();
        }
    }

    private async Task<bool> PushCookiesToCloudSafelyAsync(
        DesktopConfig cfg,
        Dictionary<string, string> jarSnapshot,
        long expectedVersion,
        bool isDelete,
        CancellationToken ct)
    {
        if (!HmacSigner.TryNormalizeCloudUrl(cfg.CloudUrl, out string baseUrl))
        {
            return false;
        }

        await _cloudSyncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Drop superseded background pushes so older snapshots can never overwrite newer logins or resurrect logged-out sessions.
            if (expectedVersion != Volatile.Read(ref _jarVersion))
            {
                return true;
            }

            // Do NOT call RefreshProxyIfNeeded with a potentially stale background cfg snapshot.
            HttpClient client = _injectedCloudHttp ?? GetDirectClient();
            HttpMethod method = isDelete ? HttpMethod.Delete : HttpMethod.Put;
            string? body = isDelete ? null : JsonConvert.SerializeObject(new { cookies = EncodeCloudCookiePayload(jarSnapshot) });
            using HttpResponseMessage res = await SendCloudDirectWithSafeRedirectAsync(
                client, cfg, method, baseUrl + "/api/vrc/cookies", body, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                CloudUnauthorizedDetected?.Invoke("云端身份凭证已失效（401），请重新验证同步密钥或访问密码。");
                return false;
            }
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
        finally
        {
            _cloudSyncLock.Release();
        }
    }

    /// <summary>
    /// Encodes a cookie jar into the exact UTF-8 Base64 JSON format required by Cloud Worker `PUT /api/vrc/cookies`.
    /// </summary>
    public static string EncodeCloudCookiePayload(IDictionary<string, string>? jar)
    {
        if (jar == null || jar.Count == 0) return string.Empty;
        var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> kv in jar)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            {
                string key = kv.Key.Trim();
                clean.Remove(key);
                clean[key] = kv.Value.Trim();
            }
        }
        if (clean.Count == 0) return string.Empty;
        string json = JsonConvert.SerializeObject(clean, Formatting.None);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// Decodes Cloud Worker `GET /api/vrc/cookies` payloads (`encodeUtf8Base64(JSON.stringify(jar))`),
    /// with graceful fallback to raw JSON object or legacy `k=v; k2=v2` cookie header format.
    /// </summary>
    public static Dictionary<string, string> DecodeCloudCookiePayload(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return result;

        // 1. Canonical Cloud Worker format: UTF-8 Base64-encoded JSON dictionary
        if (TryDecodeBase64JsonCookies(trimmed, out Dictionary<string, string> fromB64))
        {
            return fromB64;
        }

        // 2. Raw JSON dictionary fallback
        if (trimmed.StartsWith('{') && TryParseJsonObjectCookies(trimmed, out Dictionary<string, string> fromJson))
        {
            return fromJson;
        }

        // 3. Legacy HTTP Cookie header (`auth=xxx; twoFactorAuth=yyy`) fallback
        return ParseCookieString(trimmed);
    }

    private static bool TryDecodeBase64JsonCookies(string candidate, out Dictionary<string, string> cookies)
    {
        cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (candidate.Contains(';') || candidate.Contains(' ') || candidate.StartsWith('{'))
        {
            return false;
        }
        try
        {
            byte[] bytes = Convert.FromBase64String(candidate);
            string json = Encoding.UTF8.GetString(bytes).Trim();
            if (!json.StartsWith('{')) return false;
            return TryParseJsonObjectCookies(json, out cookies);
        }
        catch
        {
            return false;
        }
    }

    private static JObject? TryParseJsonObjectNoDateMutation(string json)
    {
        try
        {
            using var sr = new StringReader(json);
            using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
            return JToken.Load(jr) as JObject;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseJsonObjectCookies(string json, out Dictionary<string, string> cookies)
    {
        cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        JObject? obj = TryParseJsonObjectNoDateMutation(json);
        if (obj == null) return false;
        foreach (JProperty prop in obj.Properties())
        {
            if (prop.Value.Type == JTokenType.String)
            {
                string k = prop.Name.Trim();
                string v = (prop.Value.Value<string>() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                {
                    cookies.Remove(k);
                    cookies[k] = v;
                }
            }
        }
        return true;
    }

    private static bool AreCookieDictionariesEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (KeyValuePair<string, string> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out string? other) || !string.Equals(kv.Value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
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
                dict.Remove(k);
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_injectedDirectHttp == null)
        {
            lock (_httpLock)
            {
                try { _directHttp.Dispose(); } catch { /* ignore */ }
            }
        }
        try { _hydrateLock.Dispose(); } catch { /* ignore */ }
        try { _cloudSyncLock.Dispose(); } catch { /* ignore */ }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Shared;
using VRCX.SyncPlugin;

namespace VRCX.Desktop.Services;

public sealed class CloudUnauthorizedException : InvalidOperationException
{
    public CloudUnauthorizedException(string message) : base(message) { }
}

public sealed class CloudApiException : InvalidOperationException
{
    public HttpStatusCode StatusCode { get; }
    public string ErrorCode { get; }
    public JObject? ErrorBody { get; }

    public CloudApiException(HttpStatusCode statusCode, string? errorCode, string message, JObject? errorBody = null) : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = (errorCode ?? string.Empty).Trim();
        ErrorBody = errorBody;
    }
}

/// <summary>
/// Full native Cloud Worker + Local Direct VRChat API SDK for pure-native `VRCX.Desktop`.
/// - Authenticates every Cloud Worker call via `Authorization: Bearer <SyncSecret>` + `X-Device-Id` (`authMode: device_key`)
/// - Loads cloud snapshot via bounded `<10ms` RSS `.js` files (reading pre-fetched local plugin chunks first)
/// - Routes VRChat API requests directly from this PC via <see cref="LocalVrcDirectClient"/> when `LocalDirectVrcApi=true`
///   (or falls back seamlessly to Cloud `/api/vrc/execute` when toggled off)
/// </summary>
public sealed partial class CloudWorkerClient : IDisposable
{
    private readonly DesktopConfigStore _configStore;
    private readonly RssJsLocalCache _rssCache;
    private readonly LocalVrcDirectClient _vrcDirect;
    private readonly object _httpLock = new();
    private readonly HttpClient? _injectedCloudHttp;
    private readonly Action<string> _directUnauthorizedHandler;

    private HttpClient _cloudHttp;
    private string _proxyFingerprint;
    private volatile bool _preferCloudRelayForSession;
    private volatile bool _preferCloudDirectVault;

    public CloudWorkerClient(
        DesktopConfigStore configStore,
        LocalVrcDirectClient vrcDirect,
        HttpClient? injectedCloudHttp = null)
    {
        _configStore = configStore;
        _rssCache = new RssJsLocalCache(configStore.RssCacheDirectory);
        _vrcDirect = vrcDirect;
        _injectedCloudHttp = injectedCloudHttp;
        _directUnauthorizedHandler = msg => UnauthorizedResponseDetected?.Invoke(msg);
        _vrcDirect.CloudUnauthorizedDetected += _directUnauthorizedHandler;

        DesktopConfig cfg = configStore.LoadConfig();
        _proxyFingerprint = $"{cfg.ProxyEnabled}|{cfg.ProxyAddress?.Trim()}";
        _cloudHttp = injectedCloudHttp ?? BuildCloudHttpClient(cfg);
    }

    public LocalVrcDirectClient VrcDirect => _vrcDirect;
    public RssJsLocalCache RssCache => _rssCache;
    public bool IsUsingCloudRelayForSession => _preferCloudRelayForSession;
    public event Action<string>? UnauthorizedResponseDetected;
    public event Action<string, string>? SessionCookieUpdated;

    public void ResetVrchatRoutingState()
    {
        _preferCloudRelayForSession = false;
        _preferCloudDirectVault = false;
        _vrcDirect.ResetCloudHydrationState();
    }

    public void RefreshProxy(DesktopConfig cfg)
    {
        _vrcDirect.RefreshProxyIfNeeded(cfg);
        if (_injectedCloudHttp != null) return;
        string fp = $"{cfg.ProxyEnabled}|{cfg.ProxyAddress?.Trim()}";
        lock (_httpLock)
        {
            if (string.Equals(fp, _proxyFingerprint, StringComparison.Ordinal)) return;
            HttpClient old = _cloudHttp;
            _cloudHttp = BuildCloudHttpClient(cfg);
            _proxyFingerprint = fp;
            try { old.Dispose(); } catch { /* ignore */ }
        }
    }

    private HttpClient GetCloudHttp(DesktopConfig cfg)
    {
        RefreshProxy(cfg);
        lock (_httpLock) { return _cloudHttp; }
    }

    public async Task<(bool Ok, string Message, SplitPullResponse? Pull)> TestConnectionAsync(DesktopConfig probeCfg, CancellationToken ct = default)
    {
        CloudProbeResult probe = await ProbeAndAuthenticateCloudAsync(probeCfg, ct: ct).ConfigureAwait(false);
        if (!probe.Ok)
        {
            return (false, probe.Message, null);
        }

        if (!probeCfg.CanRunSyncKey)
        {
            return (true, probe.Message, null);
        }

        DesktopConfig effectiveCfg = probeCfg.Clone();
        if (!string.IsNullOrWhiteSpace(probe.NormalizedCloudUrl))
        {
            effectiveCfg.CloudUrl = probe.NormalizedCloudUrl;
        }

        HttpClient? owned = null;
        try
        {
            HttpClient client = _injectedCloudHttp ?? (owned = BuildCloudHttpClient(effectiveCfg));
            var sync = new DualChannelSyncClient(client);
            try
            {
                SplitPullResponse pull = await sync.PullControlAsync(effectiveCfg, claimCommands: false, ct).ConfigureAwait(false);
                return (true, AgentStrings.FormatTestConnected(pull.DeviceName, SyncScheduleGate.ClampInterval(pull.SyncIntervalSeconds, pull.IsStandaloneServer), pull.IsStandaloneServer), pull);
            }
            catch
            {
                // Older Workers without `/api/agent/sync/pull` still work via Web API session or bootstrap
                return (true, probe.Message, null);
            }
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private sealed record CloudHttpSnapshot(
        HttpStatusCode StatusCode,
        bool IsSuccessStatusCode,
        Uri? RedirectLocation,
        string Body,
        JObject? Root,
        JObject? Data,
        string UpdatedCookies,
        bool IsHtml,
        bool IsRedirect);

    /// <summary>
    /// Verifies Cloud Worker reachability and authentication (Sync Key or Passcode + TOTP/Static Passphrase),
    /// auto-rebasing mistaken SPA sub-paths to verified same-origin Worker roots without masking HTML/401/5xx errors.
    /// </summary>
    public async Task<CloudProbeResult> ProbeAndAuthenticateCloudAsync(
        DesktopConfig probeCfg,
        string? passcode = null,
        string? totp = null,
        string? staticPasscode = null,
        CancellationToken ct = default)
    {
        if (!HmacSigner.TryNormalizeCloudUrl(probeCfg.CloudUrl, out string baseUrl))
        {
            return new CloudProbeResult { Ok = false, Message = AgentStrings.InvalidCloudUrlMessage };
        }
        if (probeCfg.ProxyEnabled)
        {
            var (proxyOk, _, proxyErr) = ProxyHttpClientFactory.NormalizeAndValidateProxyUri(probeCfg.ProxyAddress);
            if (!proxyOk)
            {
                return new CloudProbeResult { Ok = false, Message = proxyErr };
            }
        }

        bool isPasscodeMode = probeCfg.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode;
        string rawSecret = (probeCfg.SyncSecret ?? string.Empty).Trim();
        if (!isPasscodeMode)
        {
            if (string.IsNullOrWhiteSpace(rawSecret))
            {
                return new CloudProbeResult { Ok = false, Message = "请输入以 vrcx_sync_ 开头的同步密钥，或切换为云端访问密码登录。" };
            }
            if (rawSecret.Length == 6 && rawSecret.All(char.IsDigit))
            {
                return new CloudProbeResult { Ok = false, Message = "请填写云端生成的 vrcx_sync_... 同步密钥，而非 6 位一次性配对码。" };
            }
            if (!HmacSigner.IsValidSyncSecret(rawSecret))
            {
                return new CloudProbeResult { Ok = false, Message = AgentStrings.InvalidSyncSecretMessage };
            }
        }

        HttpClient? owned = null;
        try
        {
            HttpClient client = _injectedCloudHttp ?? (owned = BuildCloudHttpClient(probeCfg));
            DesktopConfig workCfg = probeCfg.Clone();
            workCfg.CloudUrl = baseUrl;
            string rebasedUrl = string.Empty;

            // Step 1: Primary Passcode (+ optional env TOTP) login — only run when user provided a primary passcode.
            // Standalone static passphrase / 2FA gates (e.g. open_setup or existing primary cookie) skip Step 1 so
            // they never overwrite valid primary sessions or hit PASSCODE_LOGIN_DISABLED.
            bool step1Succeeded = false;
            bool totpConsumed = false;
            if (isPasscodeMode && !string.IsNullOrWhiteSpace(passcode))
            {
                var (loginFail, updatedRebase) = await AuthenticatePasscodeStepAsync(client, workCfg, passcode, totp, rebasedUrl, ct).ConfigureAwait(false);
                rebasedUrl = updatedRebase;
                if (loginFail != null)
                {
                    return loginFail;
                }
                step1Succeeded = true;
                if (!string.IsNullOrWhiteSpace(totp))
                {
                    // Never re-submit the exact same TOTP code to /api/auth/2fa/verify in the same probe attempt.
                    totpConsumed = true;
                }
            }

            // Step 2: Query /api/auth/me (sending Bearer + X-Sync-Key in SyncKey mode, Session Cookie in Passcode mode)
            var (meSnap, meRebase) = await SendSnapshotWithSubpathFallbackAsync(
                client,
                workCfg,
                HttpMethod.Get,
                "/api/auth/me",
                null,
                includeSyncKey: !isPasscodeMode,
                allowJsonProbeFallback: false,
                currentRebasedUrl: rebasedUrl,
                ct).ConfigureAwait(false);
            rebasedUrl = meRebase;

            string authMode = meSnap.Data?.Value<string>("authMode") ?? string.Empty;
            bool meAuthed = meSnap.IsSuccessStatusCode && (meSnap.Data?.Value<bool?>("authenticated") ?? false);
            bool primaryAuthed = meSnap.Data?.Value<bool?>("primaryAuthenticated")
                                 ?? (string.Equals(authMode, "open_setup", StringComparison.OrdinalIgnoreCase) ||
                                     step1Succeeded ||
                                     HasPrimarySessionCookie(workCfg.CloudSessionCookie));
            bool totpGateEnabled = meSnap.Data?.Value<bool?>("totpGateEnabled") ?? false;
            bool totpVerified = meSnap.Data?.Value<bool?>("totpVerified") ?? !totpGateEnabled;
            bool staticGateEnabled = meSnap.Data?.Value<bool?>("staticPasscodeGateEnabled") ?? false;
            bool staticVerified = meSnap.Data?.Value<bool?>("staticPasscodeVerified") ?? !staticGateEnabled;
            bool reqTotp = (meSnap.Data?.Value<bool?>("requiresTotp") ?? false) ||
                           (!meAuthed && totpGateEnabled && !totpVerified);
            bool reqStatic = !meAuthed && staticGateEnabled && !staticVerified;
            bool reqPrimaryPass = !meAuthed && !primaryAuthed &&
                                  string.Equals(authMode, "passcode_session", StringComparison.OrdinalIgnoreCase);

            // Step 2b: Static passphrase verification when enabled (supports both passcode_session and open_setup)
            if (isPasscodeMode && !meAuthed && primaryAuthed && reqStatic && !string.IsNullOrWhiteSpace(staticPasscode))
            {
                string? step2bTotp = totpConsumed ? null : totp;
                var (verifyOk, recheckSnap, step2bTotpConsumed, verifyFail) = await VerifyStaticPasscodeStepAsync(
                    client, workCfg, step2bTotp, staticPasscode, authMode, reqPrimaryPass, reqTotp, rebasedUrl, ct).ConfigureAwait(false);
                if (!verifyOk && verifyFail != null)
                {
                    return verifyFail;
                }
                if (step2bTotpConsumed)
                {
                    totpConsumed = true;
                }
                if (recheckSnap != null)
                {
                    meSnap = recheckSnap;
                    if (!meSnap.IsHtml && !meSnap.IsRedirect && (meSnap.IsSuccessStatusCode || meSnap.Data != null))
                    {
                        authMode = meSnap.Data?.Value<string>("authMode") ?? authMode;
                        meAuthed = meSnap.IsSuccessStatusCode && (meSnap.Data?.Value<bool?>("authenticated") ?? false);
                        primaryAuthed = meSnap.Data?.Value<bool?>("primaryAuthenticated")
                                        ?? (string.Equals(authMode, "open_setup", StringComparison.OrdinalIgnoreCase) ||
                                            step1Succeeded ||
                                            HasPrimarySessionCookie(workCfg.CloudSessionCookie));
                        totpGateEnabled = meSnap.Data?.Value<bool?>("totpGateEnabled") ?? totpGateEnabled;
                        totpVerified = meSnap.Data?.Value<bool?>("totpVerified") ?? (meAuthed || !totpGateEnabled);
                        staticGateEnabled = meSnap.Data?.Value<bool?>("staticPasscodeGateEnabled") ?? staticGateEnabled;
                        staticVerified = meSnap.Data?.Value<bool?>("staticPasscodeVerified") ?? (meAuthed || !staticGateEnabled);
                        reqTotp = (meSnap.Data?.Value<bool?>("requiresTotp") ?? false) ||
                                  (!meAuthed && totpGateEnabled && !totpVerified);
                        reqStatic = !meAuthed && staticGateEnabled && !staticVerified;
                        reqPrimaryPass = !meAuthed && !primaryAuthed &&
                                         string.Equals(authMode, "passcode_session", StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        meAuthed = false;
                    }
                }
            }

            // Step 2c: Standalone 2FA verification (/api/auth/2fa/verify) when primary auth is satisfied,
            // previous recheck succeeded cleanly, and the current TOTP code was not already consumed by Step 1 / 2b.
            if (isPasscodeMode && !meAuthed && primaryAuthed && totpGateEnabled && !totpVerified &&
                !totpConsumed && !meSnap.IsHtml && !meSnap.IsRedirect &&
                (meSnap.IsSuccessStatusCode || meSnap.Data != null) &&
                !string.IsNullOrWhiteSpace(totp))
            {
                var (verifyOk, recheckSnap, verifyFail) = await VerifyStandaloneTotpStepAsync(
                    client, workCfg, totp, authMode, reqPrimaryPass, reqStatic, rebasedUrl, ct).ConfigureAwait(false);
                if (!verifyOk && verifyFail != null)
                {
                    return verifyFail;
                }
                if (recheckSnap != null)
                {
                    meSnap = recheckSnap;
                    if (!meSnap.IsHtml && !meSnap.IsRedirect && (meSnap.IsSuccessStatusCode || meSnap.Data != null))
                    {
                        authMode = meSnap.Data?.Value<string>("authMode") ?? authMode;
                        meAuthed = meSnap.IsSuccessStatusCode && (meSnap.Data?.Value<bool?>("authenticated") ?? false);
                        primaryAuthed = meSnap.Data?.Value<bool?>("primaryAuthenticated")
                                        ?? (string.Equals(authMode, "open_setup", StringComparison.OrdinalIgnoreCase) ||
                                            step1Succeeded ||
                                            HasPrimarySessionCookie(workCfg.CloudSessionCookie));
                        totpGateEnabled = meSnap.Data?.Value<bool?>("totpGateEnabled") ?? totpGateEnabled;
                        totpVerified = meSnap.Data?.Value<bool?>("totpVerified") ?? (meAuthed || !totpGateEnabled);
                        staticGateEnabled = meSnap.Data?.Value<bool?>("staticPasscodeGateEnabled") ?? staticGateEnabled;
                        staticVerified = meSnap.Data?.Value<bool?>("staticPasscodeVerified") ?? (meAuthed || !staticGateEnabled);
                        reqTotp = (meSnap.Data?.Value<bool?>("requiresTotp") ?? false) ||
                                  (!meAuthed && totpGateEnabled && !totpVerified);
                        reqStatic = !meAuthed && staticGateEnabled && !staticVerified;
                        reqPrimaryPass = !meAuthed && !primaryAuthed &&
                                         string.Equals(authMode, "passcode_session", StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        meAuthed = false;
                    }
                }
            }

            if (!meAuthed)
            {
                if (meSnap.IsHtml || meSnap.IsRedirect)
                {
                    return new CloudProbeResult
                    {
                        Ok = false,
                        Unauthorized = false,
                        RequiresPasscode = isPasscodeMode,
                        NormalizedCloudUrl = rebasedUrl,
                        AuthMode = authMode,
                        Message = BuildHtmlBlockedMessage(meSnap)
                    };
                }

                if (isPasscodeMode)
                {
                    if (!meSnap.IsSuccessStatusCode && meSnap.Data == null)
                    {
                        bool is401 = meSnap.StatusCode == HttpStatusCode.Unauthorized;
                        return new CloudProbeResult
                        {
                            Ok = false,
                            Unauthorized = is401,
                            RequiresPasscode = is401 || !primaryAuthed,
                            RequiresTotp = reqTotp,
                            RequiresStaticPasscode = reqStatic,
                            NormalizedCloudUrl = rebasedUrl,
                            AuthMode = authMode,
                            SessionCookie = is401 ? string.Empty : workCfg.CloudSessionCookie,
                            Message = is401
                                ? "云端访问会话已失效（401），请重新输入访问密码。"
                                : $"云端服务暂时异常（HTTP {(int)meSnap.StatusCode}），请稍后重试。"
                        };
                    }

                    string passcodeGateMsg = string.Equals(authMode, "cloudflare_access", StringComparison.OrdinalIgnoreCase) && !primaryAuthed
                        ? "当前云端处于 Cloudflare Access 访问认证模式，无法直接通过密码解锁；请部署最新云端 Worker 后使用通用同步密钥直连，或为接口放行访问策略。"
                        : string.Equals(authMode, "bearer_token", StringComparison.OrdinalIgnoreCase) && !primaryAuthed
                            ? "当前云端为管理员令牌模式，不支持密码登录；请切换「同步密钥」模式输入通用同步密钥或管理员令牌直连。"
                            : primaryAuthed && reqStatic && reqTotp
                                ? "此云端已同时开启静态安全口令与二步验证（2FA），请填写静态安全口令与 6 位动态验证码后再验证。"
                                : primaryAuthed && reqStatic
                                    ? "此云端已开启静态安全口令保护，请填写静态安全口令后再验证。"
                                    : primaryAuthed && reqTotp
                                        ? "此云端已开启二步验证（2FA），请填写 6 位动态验证码后再验证。"
                                        : "云端访问尚未解锁，请输入正确的云端访问密码。";

                    return new CloudProbeResult
                    {
                        Ok = false,
                        Unauthorized = true,
                        RequiresPasscode = reqPrimaryPass,
                        RequiresTotp = reqTotp,
                        RequiresStaticPasscode = reqStatic,
                        NormalizedCloudUrl = rebasedUrl,
                        AuthMode = authMode,
                        SessionCookie = workCfg.CloudSessionCookie,
                        Message = passcodeGateMsg
                    };
                }

                var (agentOk, agentUnauthorized) = await ProbeAgentSyncChannelAsync(client, workCfg, ct).ConfigureAwait(false);
                return BuildSyncKeyRejectedResult(
                    meSnap,
                    authMode,
                    rawSecret,
                    reqTotp,
                    reqStatic,
                    rebasedUrl,
                    agentOk,
                    agentUnauthorized);
            }

            // Step 3: Verify business/RSS endpoint so closing the gate never leads to post-gate 401/HTML errors
            string authDeviceId = (meSnap.Data?.Value<string>("deviceId") ?? string.Empty).Trim();
            string authDeviceName = (meSnap.Data?.Value<string>("deviceName") ?? string.Empty).Trim();
            CloudProbeResult verified = await VerifyBusinessEndpointAsync(client, workCfg, isPasscodeMode, authMode, rebasedUrl, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(authDeviceId))
            {
                verified.DeviceId = authDeviceId;
            }
            if (!string.IsNullOrWhiteSpace(authDeviceName))
            {
                verified.DeviceName = authDeviceName;
            }
            return verified;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new CloudProbeResult { Ok = false, Message = TranslateNetworkException(ex) };
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private async Task<(CloudProbeResult? Failure, string RebasedUrl)> AuthenticatePasscodeStepAsync(
        HttpClient client,
        DesktopConfig workCfg,
        string? passcode,
        string? totp,
        string currentRebasedUrl,
        CancellationToken ct)
    {
        var loginBody = new Dictionary<string, object?>
        {
            ["trustSeconds"] = 30 * 24 * 3600
        };
        if (!string.IsNullOrWhiteSpace(passcode)) loginBody["passcode"] = passcode;
        if (!string.IsNullOrWhiteSpace(totp)) loginBody["totp"] = totp.Trim();

        var (loginSnap, updatedRebase) = await SendSnapshotWithSubpathFallbackAsync(
            client,
            workCfg,
            HttpMethod.Post,
            "/api/auth/login",
            loginBody,
            includeSyncKey: false,
            allowJsonProbeFallback: true,
            currentRebasedUrl,
            ct).ConfigureAwait(false);

        workCfg.CloudSessionCookie = loginSnap.UpdatedCookies;

        if (loginSnap.IsSuccessStatusCode && loginSnap.Root != null && loginSnap.Root["ok"]?.Value<bool>() != false)
        {
            return (null, updatedRebase);
        }

        if (loginSnap.IsHtml || loginSnap.IsRedirect)
        {
            return (new CloudProbeResult
            {
                Ok = false,
                Unauthorized = false,
                RequiresPasscode = true,
                NormalizedCloudUrl = updatedRebase,
                Message = BuildHtmlBlockedMessage(loginSnap)
            }, updatedRebase);
        }

        bool reqTotp = false;
        bool reqStatic = false;
        string authMode = string.Empty;
        try
        {
            using HttpResponseMessage meRes = await SendCloudHttpAsync(
                client, workCfg, HttpMethod.Get, workCfg.CloudUrl + "/api/auth/me", null, includeSyncKey: false, ct).ConfigureAwait(false);
            CloudHttpSnapshot meHint = await CaptureSnapshotAsync(meRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
            if (meHint.Data != null)
            {
                authMode = meHint.Data.Value<string>("authMode") ?? string.Empty;
                reqTotp = (meHint.Data.Value<bool?>("requiresTotp") ?? false) ||
                          (meHint.Data.Value<bool?>("totpGateEnabled") ?? false);
                reqStatic = meHint.Data.Value<bool?>("staticPasscodeGateEnabled") ?? false;
            }
        }
        catch
        {
            // Keep login failure response primary if follow-up gate query fails
        }

        string? errCode = loginSnap.Root?["error"]?["code"]?.Value<string>();
        string? errRaw = loginSnap.Root?["error"]?["message"]?.Value<string>();
        string localizedMsg = loginSnap.Root == null
            ? "云端登录接口返回了异常内容，请确认填入了正确的 VRCXD 云端 Worker 地址。"
            : LocalizeAuthApiError(errCode, errRaw, loginSnap.StatusCode, isStaticGate: false);

        return (new CloudProbeResult
        {
            Ok = false,
            Unauthorized = loginSnap.StatusCode == HttpStatusCode.Unauthorized,
            RequiresPasscode = true,
            RequiresTotp = reqTotp,
            RequiresStaticPasscode = reqStatic,
            NormalizedCloudUrl = updatedRebase,
            AuthMode = authMode,
            SessionCookie = loginSnap.StatusCode == HttpStatusCode.Unauthorized ? string.Empty : workCfg.CloudSessionCookie,
            Message = localizedMsg
        }, updatedRebase);
    }

    private static bool HasPrimarySessionCookie(string? cookieHeader)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader)) return false;
        foreach (string part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string name = part[..eq].Trim();
            string val = part[(eq + 1)..].Trim();
            if (string.Equals(name, "vrcx_cloud_session", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(val))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsPrimaryAuthRequiredError(HttpStatusCode status, string? errCode, string? errRaw)
    {
        if (status != HttpStatusCode.Unauthorized) return false;
        string code = (errCode ?? string.Empty).Trim();
        string raw = (errRaw ?? string.Empty).Trim();
        return string.Equals(code, "UNAUTHORIZED", StringComparison.OrdinalIgnoreCase) ||
               raw.Contains("Primary authentication required", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(bool Ok, CloudHttpSnapshot? LatestSnapshot, bool TotpConsumed, CloudProbeResult? Failure)> VerifyStaticPasscodeStepAsync(
        HttpClient client,
        DesktopConfig workCfg,
        string? totp,
        string staticPasscode,
        string authMode,
        bool reqPrimaryPass,
        bool reqTotp,
        string rebasedUrl,
        CancellationToken ct)
    {
        bool sentTotp = !string.IsNullOrWhiteSpace(totp);
        var verifyBody = new Dictionary<string, object?>
        {
            ["passphrase"] = staticPasscode,
            ["trustSeconds"] = 30 * 24 * 3600
        };
        if (sentTotp) verifyBody["code"] = totp!.Trim();

        CloudHttpSnapshot verifySnap;
        using (HttpResponseMessage verifyRes = await SendCloudHttpAsync(
            client, workCfg, HttpMethod.Post, workCfg.CloudUrl + "/api/auth/static-passcode/verify", verifyBody, includeSyncKey: false, ct).ConfigureAwait(false))
        {
            verifySnap = await CaptureSnapshotAsync(verifyRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        }
        workCfg.CloudSessionCookie = verifySnap.UpdatedCookies;

        if (!verifySnap.IsSuccessStatusCode || verifySnap.Root == null || verifySnap.Root["ok"]?.Value<bool>() == false)
        {
            string? errCode = verifySnap.Root?["error"]?["code"]?.Value<string>();
            string? errRaw = verifySnap.Root?["error"]?["message"]?.Value<string>();
            bool primaryExpired = IsPrimaryAuthRequiredError(verifySnap.StatusCode, errCode, errRaw);
            string vErr = (verifySnap.IsHtml || verifySnap.IsRedirect)
                ? BuildHtmlBlockedMessage(verifySnap)
                : primaryExpired
                    ? "云端主会话已失效，请重新输入云端访问密码后再验证。"
                    : verifySnap.Root == null
                        ? $"静态安全口令校验收到非预期响应（HTTP {(int)verifySnap.StatusCode}），请确认云端地址正确。"
                        : LocalizeAuthApiError(errCode, errRaw, verifySnap.StatusCode, isStaticGate: true);
            return (false, null, false, new CloudProbeResult
            {
                Ok = false,
                Unauthorized = verifySnap.StatusCode == HttpStatusCode.Unauthorized,
                RequiresPasscode = primaryExpired || reqPrimaryPass,
                RequiresTotp = reqTotp,
                RequiresStaticPasscode = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                SessionCookie = primaryExpired ? string.Empty : workCfg.CloudSessionCookie,
                Message = vErr
            });
        }

        bool totpConsumed = sentTotp && (verifySnap.Data?.Value<bool?>("totpVerified") ?? true);
        using HttpResponseMessage recheckRes = await SendCloudHttpAsync(
            client, workCfg, HttpMethod.Get, workCfg.CloudUrl + "/api/auth/me", null, includeSyncKey: false, ct).ConfigureAwait(false);
        CloudHttpSnapshot recheckSnap = await CaptureSnapshotAsync(recheckRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        workCfg.CloudSessionCookie = recheckSnap.UpdatedCookies;
        return (true, recheckSnap, totpConsumed, null);
    }

    private async Task<(bool Ok, CloudHttpSnapshot? LatestSnapshot, CloudProbeResult? Failure)> VerifyStandaloneTotpStepAsync(
        HttpClient client,
        DesktopConfig workCfg,
        string totp,
        string authMode,
        bool reqPrimaryPass,
        bool reqStatic,
        string rebasedUrl,
        CancellationToken ct)
    {
        var verifyBody = new Dictionary<string, object?>
        {
            ["code"] = totp.Trim(),
            ["trustSeconds"] = 30 * 24 * 3600
        };

        CloudHttpSnapshot verifySnap;
        using (HttpResponseMessage verifyRes = await SendCloudHttpAsync(
            client, workCfg, HttpMethod.Post, workCfg.CloudUrl + "/api/auth/2fa/verify", verifyBody, includeSyncKey: false, ct).ConfigureAwait(false))
        {
            verifySnap = await CaptureSnapshotAsync(verifyRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        }
        workCfg.CloudSessionCookie = verifySnap.UpdatedCookies;

        if (!verifySnap.IsSuccessStatusCode || verifySnap.Root == null || verifySnap.Root["ok"]?.Value<bool>() == false)
        {
            string? errCode = verifySnap.Root?["error"]?["code"]?.Value<string>();
            string? errRaw = verifySnap.Root?["error"]?["message"]?.Value<string>();
            bool primaryExpired = IsPrimaryAuthRequiredError(verifySnap.StatusCode, errCode, errRaw);
            string vErr = (verifySnap.IsHtml || verifySnap.IsRedirect)
                ? BuildHtmlBlockedMessage(verifySnap)
                : primaryExpired
                    ? "云端主会话已失效，请重新输入云端访问密码后再验证。"
                    : verifySnap.Root == null
                        ? $"二步验证（2FA）收到非预期响应（HTTP {(int)verifySnap.StatusCode}），请确认云端地址正确。"
                        : LocalizeAuthApiError(errCode, errRaw, verifySnap.StatusCode, isStaticGate: false);
            return (false, null, new CloudProbeResult
            {
                Ok = false,
                Unauthorized = verifySnap.StatusCode == HttpStatusCode.Unauthorized,
                RequiresPasscode = primaryExpired || reqPrimaryPass,
                RequiresTotp = true,
                RequiresStaticPasscode = reqStatic,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                SessionCookie = primaryExpired ? string.Empty : workCfg.CloudSessionCookie,
                Message = vErr
            });
        }

        using HttpResponseMessage recheckRes = await SendCloudHttpAsync(
            client, workCfg, HttpMethod.Get, workCfg.CloudUrl + "/api/auth/me", null, includeSyncKey: false, ct).ConfigureAwait(false);
        CloudHttpSnapshot recheckSnap = await CaptureSnapshotAsync(recheckRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        workCfg.CloudSessionCookie = recheckSnap.UpdatedCookies;
        return (true, recheckSnap, null);
    }

    private async Task<CloudProbeResult> VerifyBusinessEndpointAsync(
        HttpClient client,
        DesktopConfig workCfg,
        bool isPasscodeMode,
        string authMode,
        string rebasedUrl,
        CancellationToken ct)
    {
        CloudHttpSnapshot rssSnap;
        using (HttpResponseMessage rssRes = await SendCloudHttpAsync(
            client, workCfg, HttpMethod.Get, workCfg.CloudUrl + "/api/desktop/rss/manifest.js", null, includeSyncKey: !isPasscodeMode, ct).ConfigureAwait(false))
        {
            rssSnap = await CaptureSnapshotAsync(rssRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        }

        if (rssSnap.IsHtml || rssSnap.IsRedirect)
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = false,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = BuildHtmlBlockedMessage(rssSnap)
            };
        }

        if (rssSnap.IsSuccessStatusCode)
        {
            if (!TryIsValidRssManifest(rssSnap.Body))
            {
                return new CloudProbeResult
                {
                    Ok = false,
                    Unauthorized = false,
                    NormalizedCloudUrl = rebasedUrl,
                    AuthMode = authMode,
                    Message = "云端 RSS 清单返回内容格式异常（非有效 VRCXD 数据脚本），请检查云端地址或中间网关规则。"
                };
            }
            return new CloudProbeResult
            {
                Ok = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                SessionCookie = workCfg.CloudSessionCookie,
                Message = isPasscodeMode ? "已通过云端密码会话连接验证" : "云端连接与同步密钥验证通过"
            };
        }

        if (rssSnap.StatusCode == HttpStatusCode.Unauthorized)
        {
            bool suggestPasscode = !isPasscodeMode && string.Equals(authMode, "passcode_session", StringComparison.OrdinalIgnoreCase);
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = true,
                SuggestPasscodeFallback = suggestPasscode,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = !isPasscodeMode
                    ? "云端 RSS 数据接口返回 401（线上云端 Worker 尚未部署「同步密钥」通用直通更新），请切换「云端密码 / 安全口令」或先部署最新云端 Worker。"
                    : "云端会话已过期或未授权（401），请重新验证云端密码或安全口令。"
            };
        }

        if (rssSnap.StatusCode == HttpStatusCode.NotFound)
        {
            CloudHttpSnapshot bootSnap;
            using (HttpResponseMessage bootRes = await SendCloudHttpAsync(
                client, workCfg, HttpMethod.Get, workCfg.CloudUrl + "/api/bootstrap?part=core", null, includeSyncKey: !isPasscodeMode, ct).ConfigureAwait(false))
            {
                bootSnap = await CaptureSnapshotAsync(bootRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
            }

            if (bootSnap.IsHtml || bootSnap.IsRedirect)
            {
                return new CloudProbeResult
                {
                    Ok = false,
                    Unauthorized = false,
                    NormalizedCloudUrl = rebasedUrl,
                    AuthMode = authMode,
                    Message = BuildHtmlBlockedMessage(bootSnap)
                };
            }
            if (bootSnap.StatusCode == HttpStatusCode.Unauthorized)
            {
                bool suggestPasscode = !isPasscodeMode && string.Equals(authMode, "passcode_session", StringComparison.OrdinalIgnoreCase);
                return new CloudProbeResult
                {
                    Ok = false,
                    Unauthorized = true,
                    SuggestPasscodeFallback = suggestPasscode,
                    NormalizedCloudUrl = rebasedUrl,
                    AuthMode = authMode,
                    Message = !isPasscodeMode
                        ? "云端基础数据接口返回 401，请切换「云端密码 / 安全口令」登录或先部署最新云端 Worker。"
                        : "云端会话未授权（401），请重新验证密码或安全口令。"
                };
            }
            if (bootSnap.IsSuccessStatusCode && bootSnap.Root != null && bootSnap.Root["ok"]?.Value<bool>() != false)
            {
                return new CloudProbeResult
                {
                    Ok = true,
                    IsLegacyWorker = true,
                    NormalizedCloudUrl = rebasedUrl,
                    AuthMode = authMode,
                    SessionCookie = workCfg.CloudSessionCookie,
                    Message = "已连接云端（兼容模式）"
                };
            }

            string? bootErr = bootSnap.Root?["error"]?["message"]?.Value<string>();
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = false,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = !string.IsNullOrWhiteSpace(bootErr)
                    ? LocalizeAuthApiError(bootSnap.Root?["error"]?["code"]?.Value<string>(), bootErr, bootSnap.StatusCode, isStaticGate: false)
                    : bootSnap.Root == null
                        ? bootSnap.IsSuccessStatusCode
                            ? "云端基础接口返回了无效数据格式，请核对云端服务状态。"
                            : $"云端基础接口返回了无效数据格式（HTTP {(int)bootSnap.StatusCode}），请核对云端服务状态。"
                        : bootSnap.IsSuccessStatusCode
                            ? "云端基础接口返回未成功状态，请确认云端服务正常运行。"
                            : $"云端基础接口探测异常（HTTP {(int)bootSnap.StatusCode}），请确认云端服务正常运行。"
            };
        }

        return new CloudProbeResult
        {
            Ok = false,
            NormalizedCloudUrl = rebasedUrl,
            AuthMode = authMode,
            Message = $"云端业务接口探测异常（HTTP {(int)rssSnap.StatusCode}），请检查云端服务版本。"
        };
    }

    private async Task<(CloudHttpSnapshot Snapshot, string ConfirmedRebaseUrl)> SendSnapshotWithSubpathFallbackAsync(
        HttpClient client,
        DesktopConfig workCfg,
        HttpMethod method,
        string path,
        object? body,
        bool includeSyncKey,
        bool allowJsonProbeFallback,
        string currentRebasedUrl,
        CancellationToken ct)
    {
        CloudHttpSnapshot first;
        using (HttpResponseMessage res = await SendCloudHttpAsync(
            client, workCfg, method, workCfg.CloudUrl + path, body, includeSyncKey, ct).ConfigureAwait(false))
        {
            first = await CaptureSnapshotAsync(res, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        }

        bool shouldCheckRoot = TryExtractRootOrigin(workCfg.CloudUrl, out string rootOrigin) &&
                               (first.IsHtml || first.IsRedirect ||
                                (allowJsonProbeFallback && !first.IsSuccessStatusCode &&
                                 first.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Unauthorized));
        if (!shouldCheckRoot)
        {
            return (first, currentRebasedUrl);
        }

        DesktopConfig probeRootCfg = workCfg.Clone();
        probeRootCfg.CloudUrl = rootOrigin;
        CloudHttpSnapshot rootAuthMe;
        using (HttpResponseMessage probeRes = await SendCloudHttpAsync(
            client, probeRootCfg, HttpMethod.Get, rootOrigin + "/api/auth/me", null, includeSyncKey, ct).ConfigureAwait(false))
        {
            rootAuthMe = await CaptureSnapshotAsync(probeRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        }

        bool rootIsRealWorker = !rootAuthMe.IsHtml && !rootAuthMe.IsRedirect &&
                                rootAuthMe.Root != null && rootAuthMe.Data != null &&
                                rootAuthMe.Root["ok"]?.Type == JTokenType.Boolean;
        if (!rootIsRealWorker)
        {
            // Keep original subpath untouched when root origin itself is NOT a verified VRCX Worker API
            return (first, currentRebasedUrl);
        }

        workCfg.CloudUrl = rootOrigin;
        if (method == HttpMethod.Get && string.Equals(path, "/api/auth/me", StringComparison.Ordinal))
        {
            return (rootAuthMe, rootOrigin);
        }

        CloudHttpSnapshot retried;
        using (HttpResponseMessage retryRes = await SendCloudHttpAsync(
            client, workCfg, method, rootOrigin + path, body, includeSyncKey, ct).ConfigureAwait(false))
        {
            retried = await CaptureSnapshotAsync(retryRes, workCfg.CloudSessionCookie, ct).ConfigureAwait(false);
        }
        return (retried, rootOrigin);
    }

    private static async Task<CloudHttpSnapshot> CaptureSnapshotAsync(
        HttpResponseMessage res,
        string existingCookies,
        CancellationToken ct)
    {
        string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JObject? root = TryParseJsonNoDateMutation(body);
        JObject? data = root?["data"] as JObject;
        string mergedCookies = MergeSetCookies(existingCookies, res);
        bool isHtml = LooksLikeHtmlResponse(res, body);
        bool isRedirect = (int)res.StatusCode is >= 300 and < 400;
        return new CloudHttpSnapshot(
            res.StatusCode,
            res.IsSuccessStatusCode,
            res.Headers.Location,
            body,
            root,
            data,
            mergedCookies,
            isHtml,
            isRedirect);
    }

    private static bool TryExtractRootOrigin(string baseUrl, out string rootOrigin)
    {
        rootOrigin = string.Empty;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        rootOrigin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return !string.IsNullOrEmpty(rootOrigin) &&
               !string.Equals(rootOrigin, baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeHtmlResponse(HttpResponseMessage res, string body)
    {
        string? mediaType = res.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string trimmed = (body ?? string.Empty).TrimStart();
        return trimmed.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryIsValidRssManifest(string jsBody)
    {
        try
        {
            var (_, parsed) = RssJsLocalCache.ParseRssJsPayload(jsBody);
            return parsed != null;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildHtmlBlockedMessage(CloudHttpSnapshot snap)
    {
        Uri? loc = snap.RedirectLocation;
        bool cfAccess = (loc != null && loc.Host.Contains("cloudflareaccess.com", StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(snap.Body) &&
                         (snap.Body.Contains("cloudflareaccess", StringComparison.OrdinalIgnoreCase) ||
                          snap.Body.Contains("cf-access", StringComparison.OrdinalIgnoreCase)));
        if (cfAccess)
        {
            return "当前云端被 Cloudflare Access 登录墙拦截，原生桌面端无法完成网页登录跳转；请在 Cloudflare Zero Trust 放行 /api/* 接口或改用直通域名。";
        }
        if (snap.IsRedirect && loc != null)
        {
            string dest = loc.IsAbsoluteUri ? loc.Host : loc.ToString();
            return $"云端服务重定向至外部地址（{dest}），已安全拦截；请核对云端域名配置。";
        }
        return "云端返回了网页 HTML 而非 VRCXD API 数据，请确认填入的是云端 Worker 根地址（例如 https://your-worker.workers.dev，勿带具体页面路径）。";
    }

    private static async Task<(bool Ok, bool Unauthorized)> ProbeAgentSyncChannelAsync(
        HttpClient client,
        DesktopConfig workCfg,
        CancellationToken ct)
    {
        try
        {
            var probeBody = new Dictionary<string, object?>
            {
                ["probeOnly"] = true,
                ["events"] = Array.Empty<object>(),
                ["agentVersion"] = DualChannelSyncClient.PluginVersion
            };
            using var res = await SendCloudHttpAsync(
                client,
                workCfg,
                HttpMethod.Post,
                workCfg.CloudUrl + "/api/agent/sync",
                probeBody,
                includeSyncKey: true,
                ct).ConfigureAwait(false);
            string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JObject? json = TryParseJsonNoDateMutation(text);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                return (false, true);
            }
            if (res.IsSuccessStatusCode && json != null && json["ok"]?.Value<bool>() != false)
            {
                return (true, false);
            }
            string errCode = json?["error"]?["code"]?.Value<string>() ?? string.Empty;
            bool rejected = errCode.Contains("UNAUTHORIZED", StringComparison.OrdinalIgnoreCase) ||
                            errCode.Contains("REVOKED", StringComparison.OrdinalIgnoreCase);
            return (false, rejected);
        }
        catch
        {
            return (false, false);
        }
    }

    private static CloudProbeResult BuildSyncKeyRejectedResult(
        CloudHttpSnapshot meSnap,
        string authMode,
        string rawSecret,
        bool reqTotp,
        bool reqStatic,
        string rebasedUrl,
        bool agentOk,
        bool agentUnauthorized)
    {
        bool looksLikeLegacy64Hex = !rawSecret.StartsWith("vrcx_sync_", StringComparison.OrdinalIgnoreCase) &&
                                    rawSecret.Length == 64 &&
                                    HmacSigner.IsHexString(rawSecret);

        if (!meSnap.IsSuccessStatusCode && meSnap.Data == null)
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = meSnap.StatusCode == HttpStatusCode.Unauthorized,
                SuggestPasscodeFallback = false,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = meSnap.StatusCode == HttpStatusCode.Unauthorized && agentOk
                    ? "通用同步密钥在同步通道验证有效，但 /api/auth/me 返回 401；请先部署最新云端 Worker 或改用「云端密码 / 安全口令」登录。"
                    : $"云端服务返回异常状态 HTTP {(int)meSnap.StatusCode}，请确认云端地址与服务状态。"
            };
        }

        if (meSnap.Root == null || meSnap.Data == null)
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = false,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = "云端返回了非标准 JSON 响应，请确认填入的地址是否为有效的 VRCXD 云端 Worker 地址。"
            };
        }

        if (looksLikeLegacy64Hex && string.Equals(authMode, "passcode_session", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = true,
                RequiresPasscode = true,
                RequiresTotp = reqTotp,
                RequiresStaticPasscode = reqStatic,
                SuggestPasscodeFallback = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = "检测到您输入了类似旧版 64 位配对设备密钥，请使用在网页端「云端中心 -> 同步密钥」生成的 vrcx_sync_ 开头通用同步密钥，或改用云端密码登录。"
            };
        }

        if (string.Equals(authMode, "passcode_session", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = true,
                RequiresPasscode = true,
                RequiresTotp = reqTotp,
                RequiresStaticPasscode = reqStatic,
                SuggestPasscodeFallback = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = agentOk
                    ? "通用同步密钥有效，但当前线上云端 Worker 尚未部署「同步密钥」通用直通更新；已为您切换至云端密码登录，输入访问密码即可进入（或先部署最新云端 Worker）。"
                    : "当前云端开启了访问密码保护，且同步密钥未能在网页鉴权接口生效；请改用云端密码登录，或确认已部署最新云端 Worker 与有效密钥。"
            };
        }

        if (string.Equals(authMode, "device_key", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = agentOk
                    ? "该密钥仅支持旧版 Agent HMAC 协议，无法直通通用业务接口；请在网页端「云端中心 -> 同步密钥」重新生成 vrcx_sync_ 开头的通用同步密钥。"
                    : looksLikeLegacy64Hex
                        ? "检测到 64 位旧版配对密钥未通过校验，请在网页端「云端中心 -> 同步密钥」重新生成以 vrcx_sync_ 开头的通用同步密钥。"
                        : "同步密钥无效或已在云端吊销，请前往网页端「云端中心 -> 同步密钥」重新生成 vrcx_sync_ 开头的通用同步密钥（或核对服务端环境变量配置）。"
            };
        }

        if (string.Equals(authMode, "cloudflare_access", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = agentOk
                    ? "通用同步密钥在同步通道验证有效，但当前线上云端 Worker 仍为旧版 Cloudflare Access 模式（尚未部署「同步密钥」通用直通更新）；请先部署最新云端 Worker。"
                    : "云端当前为 Cloudflare Access 认证模式，未识别到有效的同步密钥或 Access 会话；请确认已部署最新云端 Worker 并核对同步密钥。"
            };
        }

        if (string.Equals(authMode, "bearer_token", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = agentOk
                    ? "通用同步密钥在同步通道验证有效，但当前线上云端 Worker 仍为旧版管理员令牌模式（尚未部署「同步密钥」通用直通更新）；请先部署最新云端 Worker。"
                    : "云端当前为管理员令牌模式，填写的同步密钥未通过认证；请核对同步密钥或管理员令牌配置。"
            };
        }

        if (string.Equals(authMode, "open_setup", StringComparison.OrdinalIgnoreCase) && (reqStatic || reqTotp))
        {
            return new CloudProbeResult
            {
                Ok = false,
                Unauthorized = true,
                RequiresPasscode = false,
                RequiresTotp = reqTotp,
                RequiresStaticPasscode = reqStatic,
                SuggestPasscodeFallback = true,
                NormalizedCloudUrl = rebasedUrl,
                AuthMode = authMode,
                Message = agentOk
                    ? "通用同步密钥验证有效，但当前线上云端 Worker 尚未部署「同步密钥」通用直通更新；已为您切换至安全口令验证，输入页面静态口令或验证码即可直接登录（部署最新云端 Worker 后可直接凭通用同步密钥免密直通）。"
                    : "当前云端开启了页面安全验证，且填写的同步密钥未通过校验；请先填写静态安全口令或动态验证码登录，或前往网页端「云端中心 -> 同步密钥」核对密钥。"
            };
        }

        string modeLabel = string.Equals(authMode, "open_setup", StringComparison.OrdinalIgnoreCase)
            ? "开放设置模式"
            : "当前云端认证模式";
        return new CloudProbeResult
        {
            Ok = false,
            Unauthorized = meSnap.StatusCode == HttpStatusCode.Unauthorized || agentUnauthorized || meSnap.Data != null,
            NormalizedCloudUrl = rebasedUrl,
            AuthMode = authMode,
            Message = agentOk
                ? $"通用同步密钥在同步通道验证有效，但当前线上云端 Worker（{modeLabel}）尚未部署「同步密钥」通用直通更新；请先部署最新云端 Worker。"
                : $"云端身份认证未通过（{modeLabel}），请核对同步密钥是否有效以及云端 Worker 是否已部署最新版本。"
        };
    }

    private static string LocalizeAuthApiError(string? code, string? rawMsg, HttpStatusCode status, bool isStaticGate)
    {
        string c = (code ?? string.Empty).Trim().ToUpperInvariant();
        string r = (rawMsg ?? string.Empty).Trim();
        if (c == "INVALID_CREDENTIALS" || r.Contains("Invalid credentials", StringComparison.OrdinalIgnoreCase))
            return isStaticGate
                ? "静态安全口令或 6 位动态验证码不正确，请核对后重试。"
                : "云端访问密码或动态验证码不正确，请核对后重试。";
        if (c == "TOTP_CODE_REUSED" || r.Contains("already used", StringComparison.OrdinalIgnoreCase))
            return "该 6 位动态验证码已使用过，请等待下一组新验证码后重试。";
        if (c == "INVALID_TOTP" || r.Contains("totp", StringComparison.OrdinalIgnoreCase))
            return "动态验证码（6 位 TOTP）不正确或已过期，请核对后重试。";
        if (c == "UNAUTHORIZED" || r.Contains("Primary authentication required", StringComparison.OrdinalIgnoreCase))
            return isStaticGate
                ? "云端主会话已失效，请重新输入云端访问密码后再验证。"
                : "云端身份认证未通过（401），请核对密码或同步密钥。";
        if (c is "INVALID_STATIC_PASSCODE" or "INVALID_PASSPHRASE" ||
            r.Contains("static passphrase", StringComparison.OrdinalIgnoreCase) ||
            (isStaticGate && status == HttpStatusCode.Unauthorized))
            return "静态安全口令不正确，请核对后重试。";
        if (c == "WORKERS_AI_QUOTA_EXHAUSTED")
            return "Cloudflare Workers AI 今日免费额度（10,000 Neurons）已用尽，将于每日 00:00 UTC（北京时间 08:00）自动重置。";
        if (c == "WORKERS_AI_PLAN_OR_QUOTA")
            return "当前所选模型需要 Cloudflare Workers Paid 付费计划或额度不足，请切换免费推荐模型（如 GLM-4.7-Flash）。";
        if (c == "WORKERS_AI_UNBOUND")
            return "当前云端 Worker 尚未绑定 Cloudflare Workers AI（AI binding），请检查 wrangler.jsonc 配置后重新部署。";
        if (c == "INVALID_MODEL")
            return "无效的 Workers AI 模型 ID，格式须类似 @cf/zai-org/glm-4.7-flash。";
        if (c == "INVALID_CONFIG")
            return string.IsNullOrWhiteSpace(r) ? "云端 OSC 配置参数无效（请检查端口范围 1024-65535 及端口冲突）。" : $"云端 OSC 配置无效：{r}";
        if (c == "FORBIDDEN_TARGET")
            return "目标地址被云端安全策略拦截：自定义翻译接口仅支持公网 https:// 地址（禁止 http://、本地或私网地址），且测试接口须指向 /chat/completions 或 /models。";
        if (c == "RATE_LIMITED" || r.Contains("Too many failed", StringComparison.OrdinalIgnoreCase) || status == HttpStatusCode.TooManyRequests)
            return "失败次数过多，请稍后再试。";
        if (c == "PASSCODE_LOGIN_DISABLED" || r.Contains("Passcode login is unavailable", StringComparison.OrdinalIgnoreCase))
            return "当前云端未开启访问密码登录模式，请改用同步密钥直连。";
        if (c == "FORBIDDEN_ORIGIN" || r.Contains("Cross-origin", StringComparison.OrdinalIgnoreCase))
            return "跨来源认证请求被云端拦截，请确认填写的云端根地址正确。";
        if (c == "AGENT_OFFLINE_READONLY" || r.Contains("cloud fallback is disabled", StringComparison.OrdinalIgnoreCase))
            return "云端已禁用服务端直连回退（当前仅允许在线伴侣或桌面本机直连），请在桌面设置开启「本机直连 VRChat API」或保持伴侣在线。";
        if (c is "AGENT_HTTP_ERROR" or "AGENT_RPC_FAILED")
            return $"在线伴侣代理请求 VRChat 失败（HTTP {(int)status}），请检查伴侣网络或改用云端直连。";
        if (c == "UPSTREAM_FETCH_ERROR")
            return $"云端访问 VRChat 上游接口失败（HTTP {(int)status}），请稍后重试。";
        if (status == HttpStatusCode.Unauthorized)
            return "云端身份认证未通过（401），请核对密码或同步密钥。";
        if (!string.IsNullOrWhiteSpace(r) && ContainsCjk(r))
            return r;
        if (!isStaticGate && (int)status >= 500)
            return $"云端服务或上游接口暂时不可用（HTTP {(int)status}），请稍后重试。";
        return isStaticGate
            ? $"静态安全口令校验失败（HTTP {(int)status}），请重试。"
            : $"云端请求失败（HTTP {(int)status}），请核对服务状态或稍后重试。";
    }

    private static string TranslateNetworkException(Exception ex)
    {
        if (ex is TaskCanceledException or OperationCanceledException)
            return "连接云端请求超时或已取消，请检查网络与代理设置后重试。";
        string msg = ex.Message ?? string.Empty;
        if (msg.Contains("SSL", StringComparison.OrdinalIgnoreCase) || msg.Contains("TLS", StringComparison.OrdinalIgnoreCase))
            return "安全加密连接（TLS）建立失败，请检查云端域名、代理配置或本机系统时间。";
        if (msg.Contains("No such host", StringComparison.OrdinalIgnoreCase) || msg.Contains("Name or service", StringComparison.OrdinalIgnoreCase))
            return "无法解析云端服务器域名，请检查网络连接或云端地址拼写。";
        if (msg.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
            return "目标主机或本地代理拒绝连接，请检查端口与代理状态。";
        return ContainsCjk(msg) ? msg : "无法连接到云端服务，请检查网络、代理或云端地址配置。";
    }

    private static bool ContainsCjk(string s)
    {
        foreach (char ch in s)
        {
            if (ch >= '\u4E00' && ch <= '\u9FFF') return true;
        }
        return false;
    }

    /// <summary>
    /// Generic authenticated JSON request to Cloud Worker (`GET`/`POST`/`PUT`/`PATCH`/`DELETE`).
    /// </summary>
    public async Task<JToken?> CloudRequestAsync(
        DesktopConfig cfg,
        HttpMethod method,
        string pathAndQuery,
        object? jsonBody = null,
        CancellationToken ct = default,
        bool rawEnvelope = false)
    {
        if (!cfg.IsConfigured || !HmacSigner.TryNormalizeCloudUrl(cfg.CloudUrl, out string baseUrl))
        {
            throw new InvalidOperationException("尚未配置有效的云端连接地址与认证凭据。");
        }

        using HttpResponseMessage res = await SendCloudHttpAsync(
            GetCloudHttp(cfg),
            cfg,
            method,
            baseUrl + pathAndQuery,
            jsonBody,
            includeSyncKey: cfg.EffectiveCloudAuthMode != DesktopCloudAuthModes.Passcode,
            ct).ConfigureAwait(false);
        string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (LooksLikeHtmlResponse(res, text) || (int)res.StatusCode is >= 300 and < 400)
        {
            throw new InvalidOperationException("云端接口返回了网页 HTML 或登录跳转，当前会话可能受限或地址配置异常。");
        }
        JObject? root = TryParseJsonNoDateMutation(text);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
        {
            const string msg = "云端身份凭证已失效（401），请重新验证同步密钥或访问密码。";
            UnauthorizedResponseDetected?.Invoke(msg);
            throw new CloudUnauthorizedException(msg);
        }
        if (res.IsSuccessStatusCode && root == null && !string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("云端接口返回了非 JSON 数据内容，无法解析业务响应。");
        }
        if (!res.IsSuccessStatusCode || root?["ok"]?.Value<bool>() == false)
        {
            JToken? errTok = root?["error"];
            string? code = errTok is JObject errObj ? errObj["code"]?.Value<string>() : null;
            string? rawErr = errTok is JObject errObj2 ? errObj2["message"]?.Value<string>() : errTok?.Value<string>();
            string msg = LocalizeAuthApiError(code, rawErr, res.StatusCode, isStaticGate: false);
            throw new CloudApiException(res.StatusCode, code, msg, errTok as JObject);
        }
        // Only merge rotated trust/session cookies on verified 2xx JSON responses in Passcode mode
        if (cfg.EffectiveCloudAuthMode == DesktopCloudAuthModes.Passcode && res.IsSuccessStatusCode)
        {
            string mergedCookies = MergeSetCookies(cfg.CloudSessionCookie, res);
            if (!string.Equals(mergedCookies, cfg.CloudSessionCookie, StringComparison.Ordinal))
            {
                cfg.CloudSessionCookie = mergedCookies;
                SessionCookieUpdated?.Invoke(baseUrl, mergedCookies);
            }
        }
        return rawEnvelope ? root : root?["data"];
    }

    private async Task<(int Status, string Data, string Route)> ExecuteViaCloudRelayAsync(
        DesktopConfig cfg,
        JObject opts,
        bool forceCloudDirect,
        CancellationToken ct)
    {
        JObject payload = (JObject)opts.DeepClone();
        if (forceCloudDirect || _preferCloudDirectVault)
        {
            payload["preferCloudDirect"] = true;
        }
        JToken? cloudRes = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/vrc/execute", payload, ct).ConfigureAwait(false);
        return (
            cloudRes?["status"]?.Value<int?>() ?? -1,
            cloudRes?["data"]?.Value<string>() ?? string.Empty,
            cloudRes?["route"]?.Value<string>() ?? "cloud_direct"
        );
    }

    private static bool IsVrchatAuthTargetUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && LocalVrcDirectClient.IsVrchatAuthHost(uri);

    /// <summary>
    /// Executes a VRChat API request either via Cloud Worker `/api/vrc/execute` (default, 1:1 Web parity)
    /// or directly from this Windows PC (`LocalDirectVrcApi=true`) with automatic Cloud fallback whenever
    /// direct connectivity fails or VRChat rejects a cross-IP/stale local cookie while Cloud holds a valid session.
    /// </summary>
    public async Task<(int Status, string Data, string Route)> ExecuteVrchatApiAsync(
        DesktopConfig cfg,
        string url,
        string method = "GET",
        object? body = null,
        Dictionary<string, string>? headers = null,
        CancellationToken ct = default)
    {
        string normalizedMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        var opts = new JObject
        {
            ["url"] = url,
            ["method"] = normalizedMethod
        };
        var headerObj = new JObject();
        bool hasExplicitAuthHeader = false;
        bool hasContentTypeHeader = false;
        if (headers != null && headers.Count > 0)
        {
            foreach (KeyValuePair<string, string> kv in headers)
            {
                headerObj[kv.Key] = kv.Value;
                if (kv.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    hasExplicitAuthHeader = true;
                }
                if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    hasContentTypeHeader = true;
                }
            }
        }
        if (body != null)
        {
            // Worker `/api/vrc/execute` requires `body` to be a serialized string (matching Web `request.js` & `vrcProxy.ts:826`)
            // and explicit JSON Content-Type so `fetch()` never stringifies an object into "[object Object]".
            string serializedBody = body is string s
                ? s
                : JsonConvert.SerializeObject(body, Formatting.None);
            opts["body"] = serializedBody;
            if (!hasContentTypeHeader)
            {
                headerObj["Content-Type"] = "application/json;charset=utf-8";
            }
        }
        if (headerObj.HasValues)
        {
            opts["headers"] = headerObj;
        }

        bool isReadOnly = normalizedMethod is "GET" or "HEAD";
        bool isVrcAuthTarget = IsVrchatAuthTargetUrl(url);

        if (cfg.LocalDirectVrcApi && !_preferCloudRelayForSession)
        {
            JObject res = await _vrcDirect.ExecuteDirectAsync(cfg, opts, ct).ConfigureAwait(false);
            int directStatus = res.Value<int?>("status") ?? -1;
            string directData = res.Value<string>("data") ?? string.Empty;

            // Safe Cloud fallback:
            // - Read-only GET/HEAD: recover from local network/proxy failure (<= 0) OR 401/403 (cross-IP / cloud-held session)
            // - Mutations (POST/PUT/DELETE): only recover on explicit 401/403 (request was definitively rejected, never replayed after timeout)
            bool canFallbackToCloud = cfg.IsConfigured &&
                                      !hasExplicitAuthHeader &&
                                      ((isReadOnly && (directStatus <= 0 || directStatus is 401 or 403)) ||
                                       (!isReadOnly && directStatus is 401 or 403));

            if (canFallbackToCloud)
            {
                try
                {
                    var cloud = await ExecuteViaCloudRelayWithVaultRetryAsync(cfg, opts, isReadOnly, isVrcAuthTarget, ct).ConfigureAwait(false);
                    if (cloud.Status is >= 200 and < 300)
                    {
                        if (isVrcAuthTarget)
                        {
                            _preferCloudRelayForSession = true;
                        }
                        return cloud;
                    }
                }
                catch (CloudUnauthorizedException)
                {
                    throw;
                }
                catch
                {
                    // Keep original direct result if Cloud relay is disabled (503) or unreachable
                }
            }

            return (directStatus, directData, "desktop_local_direct");
        }

        return await ExecuteViaCloudRelayWithVaultRetryAsync(cfg, opts, isReadOnly, isVrcAuthTarget, ct).ConfigureAwait(false);
    }

    private static bool IsAgentRelayFailure(CloudApiException ex) =>
        ex.ErrorCode.Equals("AGENT_HTTP_ERROR", StringComparison.OrdinalIgnoreCase) ||
        ex.ErrorCode.Equals("AGENT_RPC_FAILED", StringComparison.OrdinalIgnoreCase);

    private async Task<(int Status, string Data, string Route)> ExecuteViaCloudRelayWithVaultRetryAsync(
        DesktopConfig cfg,
        JObject opts,
        bool isReadOnly,
        bool isVrcAuthTarget,
        CancellationToken ct)
    {
        try
        {
            var first = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: false, ct).ConfigureAwait(false);
            bool agentMissedCloudVault = isVrcAuthTarget &&
                                         !_preferCloudDirectVault &&
                                         string.Equals(first.Route, "agent_residential_ip", StringComparison.OrdinalIgnoreCase) &&
                                         (first.Status is 401 or 403 || (isReadOnly && first.Status <= 0));
            if (agentMissedCloudVault)
            {
                try
                {
                    var vaultRes = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: true, ct).ConfigureAwait(false);
                    if (vaultRes.Status is >= 200 and < 300)
                    {
                        _preferCloudDirectVault = true;
                        return vaultRes;
                    }
                }
                catch (CloudUnauthorizedException)
                {
                    throw;
                }
                catch
                {
                    // Fall through to first response
                }
            }
            return first;
        }
        catch (CloudUnauthorizedException)
        {
            throw;
        }
        catch (CloudApiException apiEx) when (
            !ct.IsCancellationRequested &&
            isReadOnly &&
            isVrcAuthTarget &&
            !_preferCloudDirectVault &&
            IsAgentRelayFailure(apiEx))
        {
            // Strict allowlist retry: ONLY when an online Agent RPC explicitly failed (502 AGENT_HTTP_ERROR / AGENT_RPC_FAILED),
            // retry directly via Cloud Vault (never retry 503 AGENT_OFFLINE_READONLY, 400/403/429, or HTML walls).
            // Also lock `_preferCloudDirectVault = true` for 2xx Basic Auth responses so follow-up 2FA POST stays on the same Vault.
            var vaultRes = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: true, ct).ConfigureAwait(false);
            if (vaultRes.Status is >= 200 and < 300)
            {
                _preferCloudDirectVault = true;
            }
            return vaultRes;
        }
    }

    /// <summary>
    /// Instantaneous local cache hydration from pre-fetched RSS `.js` chunks saved by `VRCX.SyncPlugin` (0 network latency).
    /// </summary>
    public RssSnapshotBundle? TryLoadLocalCachedRssSnapshot()
    {
        if (!_rssCache.TryReadManifestJs(out string manifestJs)) return null;
        try
        {
            var (_, manifest) = RssJsLocalCache.ParseRssJsPayload(manifestJs);
            var bundle = new RssSnapshotBundle
            {
                Changed = true,
                SyncedAt = manifest.Value<string>("syncedAt") ?? string.Empty,
                SyncIntervalSeconds = manifest.Value<int?>("syncIntervalSeconds") ?? 60,
                WebSyncIntervalSeconds = manifest.Value<int?>("webSyncIntervalSeconds") ?? 300,
                IsStandaloneServer = DualChannelSyncClient.DetectStandaloneServerJson(manifest)
            };

            if (manifest.Value<bool?>("singleShot") == true && manifest["inline"] is JObject inlineObj)
            {
                PopulateFromInlineOrChunks(bundle, inlineObj, null);
                bundle.ChunksFetched = 1;
                return bundle;
            }

            if (manifest["chunks"] is JArray chunkArr)
            {
                int loaded = 0;
                foreach (JToken desc in chunkArr)
                {
                    string? key = desc["key"]?.Value<string>();
                    string? kind = desc["kind"]?.Value<string>();
                    if (!RssJsLocalCache.IsSafeChunkKey(key)) continue;
                    if (_rssCache.TryReadChunkJs(key!, out string chunkJs))
                    {
                        var (_, chunkObj) = RssJsLocalCache.ParseRssJsPayload(chunkJs);
                        MergeRssChunk(bundle, kind ?? string.Empty, chunkObj);
                        loaded++;
                    }
                }
                bundle.ChunksFetched = loaded;
                if (loaded > 0) return bundle;
            }
        }
        catch
        {
            // Ignore malformed cache
        }
        return null;
    }

    /// <summary>
    /// Pulls cloud snapshot via bounded `<10ms` RSS `.js` manifest + multi-chunk `.js` files
    /// (single-shot inline when small, bounded parallel chunks when large).
    /// </summary>
    public async Task<RssSnapshotBundle> PullRssJsSnapshotAsync(
        DesktopConfig cfg,
        string? sinceSyncedAt = null,
        bool forceSync = false,
        CancellationToken ct = default)
    {
        if (!cfg.IsConfigured || !DualChannelSyncClient.TryNormalizeCloudUrl(cfg.CloudUrl, out string baseUrl))
        {
            throw new InvalidOperationException("Cloud URL and Sync Key are not configured.");
        }

        string path = forceSync
            ? "/api/desktop/rss/sync.js"
            : string.IsNullOrWhiteSpace(sinceSyncedAt)
                ? "/api/desktop/rss/manifest.js"
                : "/api/desktop/rss/manifest.js?since=" + Uri.EscapeDataString(sinceSyncedAt);

        bool includeSyncKey = cfg.EffectiveCloudAuthMode != DesktopCloudAuthModes.Passcode;
        using HttpResponseMessage res = await SendCloudHttpAsync(
            GetCloudHttp(cfg),
            cfg,
            forceSync ? HttpMethod.Post : HttpMethod.Get,
            baseUrl + path,
            forceSync ? new { } : null,
            includeSyncKey,
            ct).ConfigureAwait(false);
        string manifestJs = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
        {
            const string msg = "云端同步清单鉴权失效（401），请重新验证同步密钥或访问密码。";
            UnauthorizedResponseDetected?.Invoke(msg);
            throw new CloudUnauthorizedException(msg);
        }
        if (res.StatusCode == HttpStatusCode.NotFound)
        {
            return await PullLegacyFallbackSnapshotAsync(cfg, ct).ConfigureAwait(false);
        }
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"云端同步清单拉取失败（HTTP {(int)res.StatusCode}）");
        }
        if (LooksLikeHtmlResponse(res, manifestJs))
        {
            throw new InvalidOperationException("云端同步清单返回了网页 HTML 而非数据脚本，请检查云端地址或访问限制。");
        }

        var (_, manifest) = RssJsLocalCache.ParseRssJsPayload(manifestJs);
        bool isStandalone = DualChannelSyncClient.HasStandaloneHeader(res) || DualChannelSyncClient.DetectStandaloneServerJson(manifest);
        bool changed = manifest.Value<bool?>("changed") ?? false;
        string syncedAt = manifest.Value<string>("syncedAt") ?? string.Empty;
        string? gamelogWatermark = manifest["gamelogWatermark"]?.Type == JTokenType.String
            ? manifest.Value<string>("gamelogWatermark")
            : null;
        bool singleShot = manifest.Value<bool?>("singleShot") ?? false;

        var bundle = new RssSnapshotBundle
        {
            Changed = changed,
            SyncedAt = syncedAt,
            GameLogWatermark = gamelogWatermark,
            SyncIntervalSeconds = isStandalone ? 0 : (manifest.Value<int?>("syncIntervalSeconds") ?? 60),
            WebSyncIntervalSeconds = isStandalone ? 1 : (manifest.Value<int?>("webSyncIntervalSeconds") ?? 300),
            IsStandaloneServer = isStandalone
        };
        if (!changed)
        {
            return bundle;
        }

        var chunkDescriptors = new List<(string Key, string Kind, string Url)>();
        if (manifest["chunks"] is JArray chunksArr)
        {
            foreach (JToken c in chunksArr)
            {
                string? key = c["key"]?.Value<string>();
                string? kind = c["kind"]?.Value<string>();
                string? url = c["url"]?.Value<string>();
                if (RssJsLocalCache.IsSafeChunkKey(key) && !string.IsNullOrWhiteSpace(url))
                {
                    chunkDescriptors.Add((key!, kind ?? string.Empty, url!));
                }
            }
        }

        _rssCache.PruneStaleChunks(chunkDescriptors.Select(x => x.Key));
        _rssCache.SaveManifestAndMeta(manifestJs, new RssJsCacheMeta
        {
            SyncedAt = syncedAt,
            Version = manifest.Value<string>("version") ?? syncedAt,
            SingleShot = singleShot,
            ChunkKeys = chunkDescriptors.Select(x => x.Key).ToList()
        });

        if (singleShot && manifest["inline"] is JObject inlineObj)
        {
            PopulateFromInlineOrChunks(bundle, inlineObj, null);
            bundle.ChunksFetched = 1;
            return bundle;
        }

        // Fetch bounded `.js` chunks with concurrency 2 so Worker CPU stays strictly <10ms per request
        using var gate = new SemaphoreSlim(2, 2);
        var chunkResults = new JObject?[chunkDescriptors.Count];
        Task[] tasks = chunkDescriptors.Select(async (desc, idx) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string chunkJs;
                using HttpResponseMessage cRes = await SendCloudHttpAsync(
                    GetCloudHttp(cfg),
                    cfg,
                    HttpMethod.Get,
                    baseUrl + desc.Url,
                    null,
                    includeSyncKey,
                    ct).ConfigureAwait(false);
                chunkJs = await cRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (cRes.StatusCode == HttpStatusCode.Unauthorized)
                {
                    const string msg = "云端同步分片鉴权失效（401），请重新验证同步密钥或访问密码。";
                    UnauthorizedResponseDetected?.Invoke(msg);
                    throw new CloudUnauthorizedException(msg);
                }
                if (cRes.IsSuccessStatusCode && !LooksLikeHtmlResponse(cRes, chunkJs))
                {
                    _rssCache.SaveChunkJs(desc.Key, chunkJs);
                    var (_, parsed) = RssJsLocalCache.ParseRssJsPayload(chunkJs);
                    chunkResults[idx] = parsed;
                }
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        int fetched = 0;
        for (int i = 0; i < chunkDescriptors.Count; i++)
        {
            if (chunkResults[i] != null)
            {
                MergeRssChunk(bundle, chunkDescriptors[i].Kind, chunkResults[i]!);
                fetched++;
            }
        }
        bundle.ChunksFetched = fetched;
        return bundle;
    }

    // --- VRChat Auth & Profile ---
    public async Task<(bool Ok, bool RequiresTwoFactor, string TwoFactorType, CurrentUserProfile? User, string Message)> LoginVrchatAsync(
        DesktopConfig cfg, string username, string password, CancellationToken ct = default)
    {
        string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(password)}"));
        var authHeaders = new Dictionary<string, string> { ["Authorization"] = "Basic " + basic };
        var (status, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            "https://api.vrchat.cloud/api/1/auth/user",
            "GET",
            headers: authHeaders,
            ct: ct).ConfigureAwait(false);

        // If local direct mode cannot reach api.vrchat.cloud (e.g. no local proxy), seamlessly fall back to Cloud Worker relay
        if (status <= 0 && cfg.LocalDirectVrcApi && !_preferCloudRelayForSession && cfg.IsConfigured)
        {
            var opts = new JObject
            {
                ["url"] = "https://api.vrchat.cloud/api/1/auth/user",
                ["method"] = "GET",
                ["headers"] = JObject.FromObject(authHeaders)
            };
            try
            {
                (status, data, _) = await ExecuteViaCloudRelayWithVaultRetryAsync(
                    cfg, opts, isReadOnly: true, isVrcAuthTarget: true, ct).ConfigureAwait(false);
                if (status == 200)
                {
                    _preferCloudRelayForSession = true;
                }
            }
            catch (CloudUnauthorizedException)
            {
                throw;
            }
            catch
            {
                // Keep original direct error status
            }
        }

        if (status != 200)
        {
            return (false, false, string.Empty, null, ExtractVrcErrorMessage(data, status));
        }

        JObject? obj = TryParseJsonNoDateMutation(data);
        if (obj?["requiresTwoFactorAuth"] is JArray twoFa && twoFa.Count > 0)
        {
            string kind = twoFa.Select(t => t.Value<string>()).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "totp";
            return (true, true, kind, null, $"Requires {kind} verification code.");
        }

        return (true, false, string.Empty, ParseCurrentUser(obj), "Signed in.");
    }

    public async Task<(bool Ok, CurrentUserProfile? User, string Message)> VerifyVrchatTwoFactorAsync(
        DesktopConfig cfg, string twoFactorType, string code, CancellationToken ct = default)
    {
        string endpoint = twoFactorType.Equals("emailOtp", StringComparison.OrdinalIgnoreCase)
            ? "https://api.vrchat.cloud/api/1/auth/twofactorauth/emailotp/verify"
            : twoFactorType.Equals("otp", StringComparison.OrdinalIgnoreCase)
                ? "https://api.vrchat.cloud/api/1/auth/twofactorauth/otp/verify"
                : "https://api.vrchat.cloud/api/1/auth/twofactorauth/totp/verify";

        var (status, data, _) = await ExecuteVrchatApiAsync(cfg, endpoint, "POST", new { code = code.Trim() }, ct: ct).ConfigureAwait(false);
        if (status != 200)
        {
            return (false, null, ExtractVrcErrorMessage(data, status));
        }
        CurrentUserProfile? user = await FetchCurrentVrchatUserAsync(cfg, ct).ConfigureAwait(false);
        return (user != null, user, user != null ? "2FA verified." : "Verified, failed to load user profile.");
    }

    public async Task LogoutVrchatBestEffortAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        try
        {
            await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/logout", "PUT", new { }, ct: ct).ConfigureAwait(false);
        }
        catch (CloudUnauthorizedException)
        {
            throw;
        }
        catch
        {
            // Best-effort upstream logout; ClearCookiesAsync still clears local + cloud vault
        }
    }

    private static (CurrentUserProfile? User, bool RequiresTwoFactor) ParseCurrentUserResponse(int status, string data)
    {
        if (status != 200) return (null, false);
        JObject? obj = TryParseJsonNoDateMutation(data);
        if (obj == null) return (null, false);
        if (obj["requiresTwoFactorAuth"] is JArray twoFa && twoFa.Count > 0)
        {
            return (null, true);
        }
        return (ParseCurrentUser(obj), false);
    }

    private async Task<VrchatSessionProbeResult> ProbeCurrentUserViaCloudAsync(DesktopConfig cfg, CancellationToken ct)
    {
        if (!cfg.IsConfigured)
        {
            return new VrchatSessionProbeResult
            {
                Status = VrchatSessionProbeStatus.TransientError,
                ErrorMessage = "尚未配置有效的云端连接地址与认证凭据。"
            };
        }
        var opts = new JObject
        {
            ["url"] = "https://api.vrchat.cloud/api/1/auth/user",
            ["method"] = "GET"
        };
        try
        {
            var (status, data, _) = await ExecuteViaCloudRelayWithVaultRetryAsync(
                cfg, opts, isReadOnly: true, isVrcAuthTarget: true, ct).ConfigureAwait(false);
            var (parsed, req2Fa) = ParseCurrentUserResponse(status, data);
            if (parsed != null)
            {
                return new VrchatSessionProbeResult
                {
                    Status = VrchatSessionProbeStatus.SignedIn,
                    User = parsed
                };
            }
            if (status == 401 || req2Fa)
            {
                return new VrchatSessionProbeResult
                {
                    Status = VrchatSessionProbeStatus.Unauthenticated
                };
            }
            return new VrchatSessionProbeResult
            {
                Status = VrchatSessionProbeStatus.TransientError,
                ErrorMessage = status > 0
                    ? $"VRChat 会话检测暂时失败（HTTP {status}），请稍后重试。"
                    : "连接 VRChat 会话接口超时或网络中断，请稍后重试。"
            };
        }
        catch (CloudUnauthorizedException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (CloudApiException apiEx)
        {
            bool fallbackOff = apiEx.ErrorCode.Equals("AGENT_OFFLINE_READONLY", StringComparison.OrdinalIgnoreCase);
            return new VrchatSessionProbeResult
            {
                Status = VrchatSessionProbeStatus.TransientError,
                ErrorMessage = apiEx.Message,
                IsCloudFallbackDisabled = fallbackOff
            };
        }
        catch (Exception ex)
        {
            return new VrchatSessionProbeResult
            {
                Status = VrchatSessionProbeStatus.TransientError,
                ErrorMessage = TranslateNetworkException(ex)
            };
        }
    }

    private async Task<VrchatSessionProbeResult> ProbeCurrentUserViaLocalDirectAsync(DesktopConfig cfg, CancellationToken ct)
    {
        var opts = new JObject
        {
            ["url"] = "https://api.vrchat.cloud/api/1/auth/user",
            ["method"] = "GET"
        };
        JObject res = await _vrcDirect.ExecuteDirectAsync(cfg, opts, ct).ConfigureAwait(false);
        int status = res.Value<int?>("status") ?? -1;
        string data = res.Value<string>("data") ?? string.Empty;
        var (parsed, req2Fa) = ParseCurrentUserResponse(status, data);
        if (parsed != null)
        {
            return new VrchatSessionProbeResult
            {
                Status = VrchatSessionProbeStatus.SignedIn,
                User = parsed
            };
        }
        if (status == 401 || req2Fa)
        {
            return new VrchatSessionProbeResult
            {
                Status = VrchatSessionProbeStatus.Unauthenticated
            };
        }
        return new VrchatSessionProbeResult
        {
            Status = VrchatSessionProbeStatus.TransientError,
            ErrorMessage = status > 0
                ? $"本机直连检测 VRChat 会话失败（HTTP {status}），请检查代理或稍后重试。"
                : "本机直连 api.vrchat.cloud 失败或超时，请检查代理或切换云端接口模式。"
        };
    }

    /// <summary>
    /// Structured VRChat session probe distinguishing `SignedIn`, `Unauthenticated` (definitive 401 / 2FA),
    /// and `TransientError` (502/503/429/timeout/AGENT_OFFLINE_READONLY) while always propagating Cloud Worker 401.
    /// </summary>
    public async Task<VrchatSessionProbeResult> ProbeCurrentVrchatSessionAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        bool preferCloudFirst = !cfg.LocalDirectVrcApi || _preferCloudRelayForSession || !_vrcDirect.HasLocalAuthCookie;
        if (preferCloudFirst)
        {
            VrchatSessionProbeResult cloudProbe = await ProbeCurrentUserViaCloudAsync(cfg, ct).ConfigureAwait(false);
            if (cloudProbe.Status == VrchatSessionProbeStatus.SignedIn && cloudProbe.User != null)
            {
                _preferCloudRelayForSession = true;
                return cloudProbe;
            }
            if (cloudProbe.Status == VrchatSessionProbeStatus.Unauthenticated)
            {
                return cloudProbe;
            }

            // When Cloud relay is unavailable (e.g. 503 AGENT_OFFLINE_READONLY) and LocalDirectVrcApi is enabled,
            // fall back to Base64 JSON cookie hydration + local direct probe.
            if (cfg.LocalDirectVrcApi)
            {
                VrchatSessionProbeResult directProbe = await ProbeCurrentUserViaLocalDirectAsync(cfg, ct).ConfigureAwait(false);
                if (directProbe.Status == VrchatSessionProbeStatus.SignedIn)
                {
                    return directProbe;
                }
                if (directProbe.Status == VrchatSessionProbeStatus.Unauthenticated && !cloudProbe.IsCloudFallbackDisabled)
                {
                    return directProbe;
                }
                if (cloudProbe.IsCloudFallbackDisabled && directProbe.Status == VrchatSessionProbeStatus.Unauthenticated)
                {
                    return directProbe;
                }
            }

            return cloudProbe;
        }

        // LocalDirectVrcApi=true AND this PC already holds a local `auth` cookie: probe direct first, then fall back to Cloud
        VrchatSessionProbeResult localProbe = await ProbeCurrentUserViaLocalDirectAsync(cfg, ct).ConfigureAwait(false);
        if (localProbe.Status == VrchatSessionProbeStatus.SignedIn && localProbe.User != null)
        {
            return localProbe;
        }

        VrchatSessionProbeResult fallbackCloud = await ProbeCurrentUserViaCloudAsync(cfg, ct).ConfigureAwait(false);
        if (fallbackCloud.Status == VrchatSessionProbeStatus.SignedIn && fallbackCloud.User != null)
        {
            _preferCloudRelayForSession = true;
            return fallbackCloud;
        }
        if (fallbackCloud.Status == VrchatSessionProbeStatus.Unauthenticated && localProbe.Status == VrchatSessionProbeStatus.Unauthenticated)
        {
            return fallbackCloud;
        }
        return fallbackCloud.Status == VrchatSessionProbeStatus.TransientError ? fallbackCloud : localProbe;
    }

    public async Task<CurrentUserProfile?> FetchCurrentVrchatUserAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        VrchatSessionProbeResult probe = await ProbeCurrentVrchatSessionAsync(cfg, ct).ConfigureAwait(false);
        return probe.Status == VrchatSessionProbeStatus.SignedIn ? probe.User : null;
    }

    public async Task<List<FriendItem>> FetchVrchatFriendsDirectAsync(DesktopConfig cfg, bool offline, CancellationToken ct = default)
    {
        var list = new List<FriendItem>();
        int offset = 0;
        const int pageSize = 100;
        for (int page = 0; page < 15; page++)
        {
            string url = $"https://api.vrchat.cloud/api/1/auth/user/friends?offline={(offline ? "true" : "false")}&n={pageSize}&offset={offset}";
            var (status, data, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
            if (status != 200) break;
            JArray? arr = TryParseArrayNoDateMutation(data);
            if (arr == null || arr.Count == 0) break;
            foreach (JToken t in arr)
            {
                if (t is JObject fo) list.Add(ParseFriendObject(fo));
            }
            if (arr.Count < pageSize) break;
            offset += pageSize;
        }
        return list;
    }

    public async Task<bool> UpdateOwnVrchatStatusAsync(DesktopConfig cfg, string userId, string status, string statusDescription, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;
        var (code, _, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}",
            "PUT",
            new { status, statusDescription },
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<bool> SelectVrchatAvatarAsync(DesktopConfig cfg, string avatarId, CancellationToken ct = default)
    {
        var (code, _, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/avatars/{Uri.EscapeDataString(avatarId)}/select",
            "PUT",
            new { },
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<List<AvatarCardItem>> FetchOwnAvatarsAsync(DesktopConfig cfg, string currentAvatarId, CancellationToken ct = default)
    {
        var list = new List<AvatarCardItem>();
        var (code, data, _) = await ExecuteVrchatApiAsync(
            cfg,
            "https://api.vrchat.cloud/api/1/avatars?releaseStatus=all&organization=vrchat&sort=updated&order=descending&user=me&n=100&offset=0",
            "GET",
            ct: ct).ConfigureAwait(false);
        if (code != 200) return list;
        JArray? arr = TryParseArrayNoDateMutation(data);
        if (arr == null) return list;
        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            string id = o.Value<string>("id") ?? string.Empty;
            var plats = new List<string>();
            if (o["unityPackages"] is JArray upArr)
            {
                foreach (JToken up in upArr)
                {
                    string? p = up["platform"]?.Value<string>();
                    if (string.Equals(p, "standalonewindows", StringComparison.OrdinalIgnoreCase) && !plats.Contains("PC")) plats.Add("PC");
                    else if (string.Equals(p, "android", StringComparison.OrdinalIgnoreCase) && !plats.Contains("Android")) plats.Add("Android");
                    else if (string.Equals(p, "ios", StringComparison.OrdinalIgnoreCase) && !plats.Contains("iOS")) plats.Add("iOS");
                }
            }
            if (plats.Count == 0) plats.Add("PC");
            var tags = o["tags"]?.Values<string>()
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();
            list.Add(new AvatarCardItem
            {
                Id = id,
                Name = o.Value<string>("name") ?? id,
                AuthorName = o.Value<string>("authorName") ?? string.Empty,
                ReleaseStatus = o.Value<string>("releaseStatus") ?? string.Empty,
                PlatformsLabel = string.Join(" / ", plats),
                Tags = tags,
                TagsLabel = string.Join(", ", tags),
                UpdatedAt = o.Value<string>("updated_at") ?? o.Value<string>("created_at") ?? string.Empty,
                Description = o.Value<string>("description") ?? string.Empty,
                ThumbnailUrl = o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl") ?? string.Empty,
                IsCurrent = string.Equals(id, currentAvatarId, StringComparison.Ordinal)
            });
        }
        return list;
    }

    public async Task<List<SearchResultCard>> SearchVrchatAsync(
        DesktopConfig cfg,
        string kind,
        string query,
        CancellationToken ct = default,
        int offset = 0,
        bool sortByLastLogin = false,
        bool includeLabs = false,
        string worldTag = "",
        string avatarProvider = "avtrdb")
    {
        var list = new List<SearchResultCard>();
        string trimmed = (query ?? string.Empty).Trim();
        string q = Uri.EscapeDataString(trimmed);
        if (string.IsNullOrWhiteSpace(q)) return list;

        string normalizedKind = (kind ?? "user").Trim().ToLowerInvariant();
        if (normalizedKind == "avatar")
        {
            if (string.Equals(avatarProvider, "vrchat", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(avatarProvider, "vrcdb", StringComparison.OrdinalIgnoreCase))
            {
                int safeAvatarOffset = Math.Max(0, offset);
                string vrcAvatarUrl = $"https://api.vrchat.cloud/api/1/avatars?releaseStatus=public&search={q}&n=24&offset={safeAvatarOffset}";
                var (vrcCode, vrcData, _) = await ExecuteVrchatApiAsync(cfg, vrcAvatarUrl, "GET", ct: ct).ConfigureAwait(false);
                if (vrcCode == 200)
                {
                    JArray? vrcArr = TryParseArrayNoDateMutation(vrcData);
                    if (vrcArr != null)
                    {
                        foreach (JToken t in vrcArr)
                        {
                            if (t is not JObject o) continue;
                            list.Add(new SearchResultCard
                            {
                                Kind = "avatar",
                                Id = o.Value<string>("id") ?? string.Empty,
                                Name = o.Value<string>("name") ?? string.Empty,
                                Subtitle = $"作者：{o.Value<string>("authorName") ?? "-"} · VRChat 公开库",
                                Extra = o.Value<string>("description") ?? string.Empty,
                                ThumbnailUrl = o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl") ?? string.Empty
                            });
                        }
                    }
                }
                return list;
            }

            int page = Math.Max(0, offset / 24);
            var avatars = await SearchPublicAvatarsAsync(cfg, trimmed, "all", "all", page, ct).ConfigureAwait(false);
            foreach (PublicAvatarSearchCard a in avatars.Take(24))
            {
                list.Add(new SearchResultCard
                {
                    Kind = "avatar",
                    Id = a.Id,
                    Name = a.Name,
                    Subtitle = string.IsNullOrWhiteSpace(a.AuthorName) ? a.PlatformText : $"{a.AuthorName} · {a.PlatformText}",
                    Extra = a.Description,
                    ThumbnailUrl = a.ThumbnailUrl
                });
            }
            return list;
        }

        if (normalizedKind == "listing")
        {
            var (_, listings) = await FetchVrchatStoreAsync(cfg, string.Empty, ct).ConfigureAwait(false);
            foreach (StoreListingItem s in listings
                .Where(x => x.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                            x.Description.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                            x.ShelfTitle.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                .Skip(Math.Max(0, offset))
                .Take(24))
            {
                list.Add(new SearchResultCard
                {
                    Kind = "listing",
                    Id = s.ListingId,
                    Name = s.DisplayName,
                    Subtitle = $"{s.ShelfTitle} · {s.PriceText}",
                    Extra = s.Description
                });
            }
            return list;
        }

        int safeOffset = Math.Max(0, offset);
        string tagSuffix = !string.IsNullOrWhiteSpace(worldTag) && !string.Equals(worldTag, "all", StringComparison.OrdinalIgnoreCase)
            ? $"&tag={Uri.EscapeDataString(worldTag.Trim())}"
            : string.Empty;
        string url = normalizedKind switch
        {
            "world" => $"https://api.vrchat.cloud/api/1/worlds?search={q}&n=24&offset={safeOffset}&releaseStatus={(includeLabs ? "all" : "public")}{tagSuffix}",
            "group" => $"https://api.vrchat.cloud/api/1/groups?query={q}&n=24&offset={safeOffset}",
            _ => $"https://api.vrchat.cloud/api/1/users?search={q}&n=24&offset={safeOffset}{(sortByLastLogin ? "&sort=last_login&order=descending" : "")}"
        };

        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
        if (code != 200) return list;
        JArray? arr = TryParseArrayNoDateMutation(data);
        if (arr == null) return list;

        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            if (normalizedKind == "world")
            {
                list.Add(new SearchResultCard
                {
                    Kind = "world",
                    Id = o.Value<string>("id") ?? string.Empty,
                    Name = o.Value<string>("name") ?? string.Empty,
                    Subtitle = $"作者：{o.Value<string>("authorName") ?? "-"}",
                    Extra = $"在线 {o.Value<int?>("occupants") ?? 0} · 收藏 {o.Value<int?>("favorites") ?? 0}",
                    ThumbnailUrl = o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl") ?? string.Empty
                });
            }
            else if (normalizedKind == "group")
            {
                list.Add(new SearchResultCard
                {
                    Kind = "group",
                    Id = o.Value<string>("id") ?? string.Empty,
                    Name = o.Value<string>("name") ?? string.Empty,
                    Subtitle = $"{o.Value<string>("shortCode") ?? string.Empty} · {o.Value<int?>("memberCount") ?? 0} 名成员",
                    Extra = o.Value<string>("description") ?? string.Empty,
                    ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("iconUrl") ?? o.Value<string>("bannerUrl"), 128)
                });
            }
            else
            {
                var (rank, rankColor) = FriendItem.ResolveTrustFromTags(o["tags"]?.Values<string>());
                string userThumb = VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
                    o.Value<string>("userIcon"),
                    o.Value<string>("profilePicOverrideThumbnail"),
                    o.Value<string>("profilePicOverride"),
                    o.Value<string>("currentAvatarThumbnailImageUrl"),
                    o.Value<string>("currentAvatarImageUrl"),
                    128,
                    o.Value<string>("iconUrl"));
                list.Add(new SearchResultCard
                {
                    Kind = "user",
                    Id = o.Value<string>("id") ?? string.Empty,
                    Name = o.Value<string>("displayName") ?? string.Empty,
                    Subtitle = FriendItem.ResolveTrustRankZh(rank),
                    TrustColorHex = rankColor,
                    Extra = o.Value<string>("statusDescription") ?? o.Value<string>("bio") ?? string.Empty,
                    ThumbnailUrl = userThumb
                });
            }
        }
        return list;
    }

    public async Task<bool> UnfriendUserAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;
        var (code, _, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/auth/user/friends/{Uri.EscapeDataString(userId)}", "DELETE", ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<bool> HideNotificationAsync(DesktopConfig cfg, string notificationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return false;
        var (code, _, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/auth/user/notifications/{Uri.EscapeDataString(notificationId)}/hide", "PUT", new { }, ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<bool> DeleteModerationAsync(DesktopConfig cfg, string targetUserId, string type, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetUserId)) return false;
        var (code, _, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/auth/user/unplayermoderate", "PUT", new { moderated = targetUserId, type }, ct: ct).ConfigureAwait(false);
        if (code >= 200 && code < 300)
        {
            InvalidateModerationCache();
            return true;
        }
        return false;
    }

    public async Task<(bool Ok, string Message, ModerationRowItem? Created)> AddPlayerModerationAsync(
        DesktopConfig cfg,
        string targetUserId,
        string type,
        string? currentUserId = null,
        CancellationToken ct = default)
    {
        string id = (targetUserId ?? string.Empty).Trim();
        if (!id.StartsWith("usr_", StringComparison.OrdinalIgnoreCase) || id.Length < 12)
        {
            return (false, "请输入有效的 VRChat 用户编号（usr_ 开头）", null);
        }
        if (!string.IsNullOrWhiteSpace(currentUserId) && string.Equals(id, currentUserId, StringComparison.OrdinalIgnoreCase))
        {
            return (false, "不能屏蔽当前登录的自己", null);
        }
        var (code, data, err) = await ExecuteVrchatApiAsync(
            cfg,
            "https://api.vrchat.cloud/api/1/auth/user/playermoderations",
            "POST",
            new { moderated = id, type },
            ct: ct).ConfigureAwait(false);
        if (code < 200 || code >= 300)
        {
            return (false, string.IsNullOrWhiteSpace(err) ? $"VRChat API 返回 HTTP {code}" : err, null);
        }
        InvalidateModerationCache();
        JObject? o = TryParseJsonNoDateMutation(data);
        var created = new ModerationRowItem
        {
            TargetUserId = o?.Value<string>("targetUserId") ?? id,
            TargetDisplayName = o?.Value<string>("targetDisplayName") ?? id,
            SourceUserId = o?.Value<string>("sourceUserId") ?? (currentUserId ?? string.Empty),
            SourceDisplayName = o?.Value<string>("sourceDisplayName") ?? "我",
            IsOwnedByMe = true,
            Type = o?.Value<string>("type") ?? type,
            CreatedAt = o?.Value<string>("created") ?? DateTimeOffset.UtcNow.ToString("O")
        };
        return (true, "操作已生效", created);
    }

    public async Task<bool> DeleteFavoriteAsync(DesktopConfig cfg, string favoriteId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(favoriteId)) return false;
        var (code, _, _) = await ExecuteVrchatApiAsync(
            cfg,
            $"https://api.vrchat.cloud/api/1/favorites/{Uri.EscapeDataString(favoriteId)}",
            "DELETE",
            ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<(bool Ok, string Error)> DeleteCloudGameLogRowAsync(DesktopConfig cfg, GameLogRowItem row, CancellationToken ct = default)
    {
        if (row == null || !cfg.IsConfigured) return (false, "云端未配置或记录无效");
        string kind = string.IsNullOrWhiteSpace(row.Type) ? "Event" : row.Type.Trim();
        string path;
        if (row.Id > 0)
        {
            path = $"/api/gamelog?kind={Uri.EscapeDataString(kind)}&rowId={row.Id}";
        }
        else
        {
            // 1:1 Web `src/services/database/cloud/index.js:2376-2380` & Worker `eventsData.ts:1968-1989`:
            // legacy_gamelog_chunks uses negative virtual rowId (row.Id <= 0), which MUST include videoUrl / data / message
            // for VideoPlay / Event / External or the Worker silently skips deletion while returning HTTP 200.
            var qs = new List<string>
            {
                $"kind={Uri.EscapeDataString(kind)}",
                $"createdAt={Uri.EscapeDataString(row.CreatedAt ?? string.Empty)}",
                $"location={Uri.EscapeDataString(row.Location ?? string.Empty)}",
                $"userId={Uri.EscapeDataString(row.UserId ?? string.Empty)}",
                $"displayName={Uri.EscapeDataString(row.DisplayName ?? string.Empty)}"
            };
            if (!string.IsNullOrWhiteSpace(row.VideoUrl))
            {
                qs.Add($"videoUrl={Uri.EscapeDataString(row.VideoUrl)}");
            }
            if (string.Equals(kind, "Event", StringComparison.OrdinalIgnoreCase))
            {
                qs.Add($"data={Uri.EscapeDataString(row.Detail ?? string.Empty)}");
            }
            else if (string.Equals(kind, "External", StringComparison.OrdinalIgnoreCase))
            {
                qs.Add($"message={Uri.EscapeDataString(row.Detail ?? string.Empty)}");
            }
            else if (!string.IsNullOrWhiteSpace(row.Detail))
            {
                qs.Add($"data={Uri.EscapeDataString(row.Detail)}");
            }
            path = "/api/gamelog?" + string.Join("&", qs);
        }
        try
        {
            await CloudRequestAsync(cfg, HttpMethod.Delete, path, ct: ct).ConfigureAwait(false);
            return (true, string.Empty);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public async Task<(bool Ok, string Error)> DeleteCloudFriendLogRowAsync(DesktopConfig cfg, FriendLogRowItem row, CancellationToken ct = default)
    {
        if (row == null || !cfg.IsConfigured) return (false, "云端未配置或记录无效");
        string path = row.Id > 0
            ? $"/api/friend-log/history?rowId={row.Id}"
            : $"/api/friend-log/history?createdAt={Uri.EscapeDataString(row.CreatedAt ?? string.Empty)}&type={Uri.EscapeDataString(row.Type ?? string.Empty)}&userId={Uri.EscapeDataString(row.UserId ?? string.Empty)}";
        try
        {
            await CloudRequestAsync(cfg, HttpMethod.Delete, path, ct: ct).ConfigureAwait(false);
            return (true, string.Empty);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public async Task<JObject?> FetchUserPublicProfileAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}", "GET", ct: ct).ConfigureAwait(false);
        return code == 200 ? TryParseJsonNoDateMutation(data) : null;
    }

    public async Task<List<VrchatGalleryFileItem>> FetchVrchatGalleryFilesAsync(DesktopConfig cfg, string subTab, CancellationToken ct = default)
    {
        var list = new List<VrchatGalleryFileItem>();
        string cat = (subTab ?? "gallery").Trim().ToLowerInvariant();
        if (cat == "inventory")
        {
            var (code, data, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/inventory?n=60&offset=0", "GET", ct: ct).ConfigureAwait(false);
            if (code != 200) return list;
            JToken? root = TryParseJsonNoDateMutation(data) ?? (JToken?)TryParseArrayNoDateMutation(data);
            JArray? arr = root is JArray a ? a : root?["data"] as JArray ?? root?["items"] as JArray;
            if (arr == null) return list;
            foreach (JToken t in arr)
            {
                if (t is not JObject o) continue;
                list.Add(new VrchatGalleryFileItem
                {
                    Id = o.Value<string>("id") ?? string.Empty,
                    Category = "inventory",
                    Name = o.Value<string>("name") ?? "库存物品",
                    Subtitle = o.Value<string>("itemType") ?? o.Value<string>("description") ?? string.Empty,
                    ImageUrl = o.Value<string>("imageUrl") ?? string.Empty,
                    CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty
                });
            }
            return list;
        }

        string tag = cat switch
        {
            "icons" => "icon",
            "emojis" => "emoji",
            "stickers" => "sticker",
            "prints" => "print",
            _ => "gallery"
        };
        var (fCode, fData, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/files?tag={tag}&n=60&offset=0", "GET", ct: ct).ConfigureAwait(false);
        if (fCode != 200) return list;
        JArray? files = TryParseArrayNoDateMutation(fData);
        if (files == null) return list;
        foreach (JToken t in files)
        {
            if (t is not JObject o) continue;
            string fid = o.Value<string>("id") ?? string.Empty;
            var vers = o["versions"] as JArray;
            JToken? lastVerObj = vers != null && vers.Count > 0 ? vers[^1] : null;
            int latestVer = lastVerObj?["version"]?.Value<int?>() ?? Math.Max(1, vers?.Count ?? 1);
            string? explicitFileUrl = lastVerObj?["file"]?["url"]?.Value<string>();
            string imageUrl = !string.IsNullOrWhiteSpace(explicitFileUrl)
                ? explicitFileUrl
                : (string.IsNullOrWhiteSpace(fid) ? string.Empty : $"https://api.vrchat.cloud/api/1/file/{fid}/{Math.Max(1, latestVer)}/file");
            list.Add(new VrchatGalleryFileItem
            {
                Id = fid,
                Category = cat,
                Name = o.Value<string>("name") ?? fid,
                Subtitle = $"{o.Value<string>("mimeType") ?? "image/png"} · {tag}",
                ImageUrl = imageUrl,
                CreatedAt = lastVerObj?["created_at"]?.Value<string>() ?? string.Empty
            });
        }
        return list;
    }

    public async Task<bool> DeleteVrchatFileAsync(DesktopConfig cfg, string fileId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fileId)) return false;
        var (code, _, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/file/{Uri.EscapeDataString(fileId)}", "DELETE", ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<List<MutualFriendEdge>> FetchMutualFriendEdgesAsync(DesktopConfig cfg, IReadOnlyList<FriendItem> friends, CancellationToken ct = default)
    {
        var edges = new List<MutualFriendEdge>();
        var knownIds = new HashSet<string>(friends.Select(f => f.UserId), StringComparer.OrdinalIgnoreCase);
        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FriendItem f in friends.Take(20))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(f.UserId)) continue;
            var (code, data, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(f.UserId)}/mutuals/friends?n=50&offset=0", "GET", ct: ct).ConfigureAwait(false);
            if (code != 200) continue;
            JArray? arr = TryParseArrayNoDateMutation(data);
            if (arr == null) continue;
            int mutualCount = 0;
            foreach (JToken t in arr)
            {
                string? otherId = t["id"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(otherId) || !knownIds.Contains(otherId) || string.Equals(otherId, f.UserId, StringComparison.OrdinalIgnoreCase)) continue;
                mutualCount++;
                string pairKey = string.CompareOrdinal(f.UserId, otherId) < 0 ? $"{f.UserId}|{otherId}" : $"{otherId}|{f.UserId}";
                if (seenPairs.Add(pairKey))
                {
                    edges.Add(new MutualFriendEdge { SourceUserId = f.UserId, TargetUserId = otherId, Weight = 1 });
                }
            }
            f.SharedFriendsCount = Math.Max(f.SharedFriendsCount, mutualCount);
        }
        return edges;
    }

    public async Task<(bool Healthy, string StatusText)> FetchVrchatServiceStatusAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        try
        {
            var (code, data, _) = await ExecuteVrchatApiAsync(cfg, "https://status.vrchat.com/api/v2/status.json", "GET", ct: ct).ConfigureAwait(false);
            if (code == 200)
            {
                JObject? root = TryParseJsonNoDateMutation(data);
                string ind = root?["status"]?["indicator"]?.Value<string>() ?? "none";
                if (string.Equals(ind, "none", StringComparison.OrdinalIgnoreCase))
                    return (true, "服务器正常");
                return (false, ind.Equals("major", StringComparison.OrdinalIgnoreCase) ? "服务器故障" : "服务器波动");
            }
        }
        catch { /* fall back */ }
        return (true, "服务器正常");
    }

    public async Task<List<HotWorldVisitorItem>> FetchHotWorldDetailAsync(DesktopConfig cfg, string worldId, int days = 30, CancellationToken ct = default)
    {
        var list = new List<HotWorldVisitorItem>();
        if (string.IsNullOrWhiteSpace(worldId)) return list;
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, $"/api/feed/hot-worlds/detail?worldId={Uri.EscapeDataString(worldId)}&days={days}", ct: ct).ConfigureAwait(false);
        JArray? rows = data is JArray a ? a : data?["friends"] as JArray ?? data?["visitors"] as JArray ?? data?["items"] as JArray;
        if (rows == null) return list;
        foreach (JToken t in rows)
        {
            if (t is not JObject o) continue;
            list.Add(new HotWorldVisitorItem
            {
                UserId = o.Value<string>("userId") ?? o.Value<string>("user_id") ?? string.Empty,
                DisplayName = o.Value<string>("displayName") ?? o.Value<string>("display_name") ?? "Unknown",
                VisitCount = o.Value<int?>("visitCount") ?? o.Value<int?>("visits") ?? 1,
                LastVisitedText = FeedEntryItem.FormatShortTime(o.Value<string>("lastVisited") ?? o.Value<string>("last_visited") ?? o.Value<string>("created_at"))
            });
        }
        return list;
    }

    // --- Cloud Worker Data APIs ---
    public async Task<List<FeedEntryItem>> FetchCloudFeedPageAsync(DesktopConfig cfg, FeedQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        int clampedLimit = Math.Clamp(request.Limit <= 0 ? 21 : request.Limit, 1, 200);
        string search = (request.Search ?? string.Empty).Trim();
        var cleanTypes = (request.Types ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t) && !string.Equals(t.Trim(), "All", StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var cleanVips = (request.VipList ?? Array.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToArray();
        string dateFrom = (request.DateFrom ?? string.Empty).Trim();
        string dateTo = (request.DateTo ?? string.Empty).Trim();
        string beforeCreatedAt = (request.BeforeCreatedAt ?? string.Empty).Trim();

        JToken? data;
        if (!string.IsNullOrEmpty(search))
        {
            var qs = new List<string>
            {
                $"q={Uri.EscapeDataString(search)}",
                $"limit={clampedLimit}"
            };
            if (cleanTypes.Length > 0) qs.Add($"types={Uri.EscapeDataString(string.Join(",", cleanTypes))}");
            if (!string.IsNullOrEmpty(dateFrom)) qs.Add($"dateFrom={Uri.EscapeDataString(dateFrom)}");
            if (!string.IsNullOrEmpty(dateTo)) qs.Add($"dateTo={Uri.EscapeDataString(dateTo)}");
            data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/feed/search?" + string.Join("&", qs), ct: ct).ConfigureAwait(false);
        }
        else
        {
            bool hasAdvancedFilters =
                cleanTypes.Length > 0 ||
                cleanVips.Length > 0 ||
                !string.IsNullOrEmpty(dateFrom) ||
                !string.IsNullOrEmpty(dateTo) ||
                !string.IsNullOrEmpty(beforeCreatedAt);

            var body = new Dictionary<string, object>
            {
                ["types"] = cleanTypes,
                ["vipList"] = cleanVips,
                ["limit"] = clampedLimit
            };
            if (!string.IsNullOrEmpty(dateFrom)) body["dateFrom"] = dateFrom;
            if (!string.IsNullOrEmpty(dateTo)) body["dateTo"] = dateTo;
            if (!string.IsNullOrEmpty(beforeCreatedAt))
            {
                body["beforeCreatedAt"] = beforeCreatedAt;
                body["beforeInclusive"] = request.BeforeInclusive;
            }
            try
            {
                data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/feed/query", body, ct: ct).ConfigureAwait(false);
            }
            catch (CloudApiException ex) when (!hasAdvancedFilters && ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Graceful fallback for legacy Workers that only expose GET /api/feed?limit=...
                data = await CloudRequestAsync(cfg, HttpMethod.Get, $"/api/feed?limit={clampedLimit}", ct: ct).ConfigureAwait(false);
            }
        }

        var list = new List<FeedEntryItem>();
        JArray? rows = data is JArray a ? a : data?["entries"] as JArray ?? data?["items"] as JArray;
        if (rows == null) return list;
        foreach (JToken t in rows)
        {
            if (t is JObject o) list.Add(ParseFeedRow(o));
        }
        return list;
    }

    public Task<List<FeedEntryItem>> FetchCloudFeedAsync(DesktopConfig cfg, string? search = null, string? typeFilter = null, int limit = 21, CancellationToken ct = default)
    {
        var types = !string.IsNullOrWhiteSpace(typeFilter) && !string.Equals(typeFilter, "All", StringComparison.OrdinalIgnoreCase)
            ? new[] { typeFilter.Trim() }
            : Array.Empty<string>();
        return FetchCloudFeedPageAsync(cfg, new FeedQueryRequest
        {
            Search = search ?? string.Empty,
            Types = types,
            Limit = limit
        }, ct);
    }

    /// <summary>
    /// 1:1 Web `GET /api/history/dates?scope=...&amp;tzOffsetMinutes=...[&amp;month=YYYY-MM]` for recorded dates discovery.
    /// </summary>
    public async Task<HistoryDatesResponse?> FetchHistoryDatesAsync(
        DesktopConfig cfg,
        string scope,
        int tzOffsetMinutes,
        string? month = null,
        CancellationToken ct = default)
    {
        string cleanScope = (scope ?? string.Empty).Trim().ToLowerInvariant();
        if (cleanScope is not ("feed" or "gamelog" or "friendlog" or "notifications"))
        {
            return null;
        }
        int clampedTz = Math.Clamp(tzOffsetMinutes, -840, 840);
        var qs = new List<string>
        {
            $"scope={Uri.EscapeDataString(cleanScope)}",
            $"tzOffsetMinutes={clampedTz}"
        };
        if (!string.IsNullOrWhiteSpace(month))
        {
            qs.Add($"month={Uri.EscapeDataString(month.Trim())}");
        }

        JToken? data;
        try
        {
            data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/history/dates?" + string.Join("&", qs), ct: ct).ConfigureAwait(false);
        }
        catch (CloudApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (data is not JObject obj) return null;

        var res = new HistoryDatesResponse
        {
            Scope = obj.Value<string>("scope") ?? cleanScope,
            MinMonth = obj.Value<string>("minMonth") ?? string.Empty,
            MaxMonth = obj.Value<string>("maxMonth") ?? string.Empty,
            ActiveMonth = obj.Value<string>("activeMonth") ?? string.Empty,
            DaysPartial = obj.Value<bool?>("daysPartial") ?? false,
            LatestDay = obj.Value<string>("latestDay") ?? string.Empty,
            EarliestDay = obj.Value<string>("earliestDay") ?? string.Empty
        };

        if (obj["months"] is JArray monthsArr)
        {
            foreach (JToken t in monthsArr)
            {
                if (t is not JObject mo) continue;
                string ym = (mo.Value<string>("month") ?? string.Empty).Trim();
                if (ym.Length == 7)
                {
                    res.Months.Add(new HistoryDateMonthItem
                    {
                        Month = ym,
                        ApproxRows = Math.Max(0, mo.Value<int?>("approxRows") ?? 0)
                    });
                }
            }
        }
        if (obj["days"] is JArray daysArr)
        {
            foreach (JToken t in daysArr)
            {
                string d = (t?.Value<string>() ?? string.Empty).Trim();
                if (d.Length == 10) res.Days.Add(d);
            }
        }
        return res;
    }

    /// <summary>
    /// 1:1 Web `lookupGameLogDatabase` / `searchGameLogDatabase` / `getGameLogByLocation`:
    /// supports cursor pagination (`POST /api/gamelog/query`), 6-bucket search (`GET /api/gamelog/search`),
    /// and world/group prefix lookup (`GET /api/gamelog/by-location`).
    /// </summary>
    public async Task<List<GameLogRowItem>> FetchCloudGameLogPageAsync(
        DesktopConfig cfg,
        GameLogQueryRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        int clampedLimit = Math.Clamp(request.Limit <= 0 ? 21 : request.Limit, 1, 200);
        string search = (request.Search ?? string.Empty).Trim();
        string excludeUserId = (request.ExcludeUserId ?? string.Empty).Trim();
        var cleanTypes = (request.Types ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t) && !string.Equals(t.Trim(), "All", StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var cleanVips = (request.VipList ?? Array.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToArray();
        string dateFrom = (request.DateFrom ?? string.Empty).Trim();
        string dateTo = (request.DateTo ?? string.Empty).Trim();
        string beforeCreatedAt = (request.BeforeCreatedAt ?? string.Empty).Trim();

        if (!string.IsNullOrEmpty(search))
        {
            if (search.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase) ||
                search.StartsWith("grp_", StringComparison.OrdinalIgnoreCase))
            {
                var locQs = new List<string>
                {
                    $"location={Uri.EscapeDataString(search)}",
                    $"limit={Math.Min(clampedLimit, 100)}"
                };
                if (!string.IsNullOrEmpty(excludeUserId))
                {
                    locQs.Add($"excludeUserId={Uri.EscapeDataString(excludeUserId)}");
                }
                JToken? locData = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/gamelog/by-location?" + string.Join("&", locQs), ct: ct).ConfigureAwait(false);
                var locRows = ParseGameLogRowsFromArray(locData);
                return FilterGameLogSearchResultRows(locRows, cleanTypes, cleanVips);
            }

            var qs = new List<string>
            {
                $"q={Uri.EscapeDataString(search)}",
                $"limit={Math.Min(clampedLimit, 100)}"
            };
            if (!string.IsNullOrEmpty(excludeUserId))
            {
                qs.Add($"excludeUserId={Uri.EscapeDataString(excludeUserId)}");
            }
            JToken? searchData = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/gamelog/search?" + string.Join("&", qs), ct: ct).ConfigureAwait(false);
            var merged = ParseGameLogSearchObject(searchData);
            return FilterGameLogSearchResultRows(merged, cleanTypes, cleanVips);
        }

        var body = new Dictionary<string, object>
        {
            ["types"] = cleanTypes,
            ["vipList"] = cleanVips,
            ["limit"] = clampedLimit
        };
        if (!string.IsNullOrEmpty(dateFrom)) body["dateFrom"] = dateFrom;
        if (!string.IsNullOrEmpty(dateTo)) body["dateTo"] = dateTo;
        if (!string.IsNullOrEmpty(beforeCreatedAt))
        {
            body["beforeCreatedAt"] = beforeCreatedAt;
            body["beforeInclusive"] = request.BeforeInclusive;
        }

        JToken? data;
        try
        {
            data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/gamelog/query", body, ct: ct).ConfigureAwait(false);
        }
        catch (CloudApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && cleanVips.Length == 0)
        {
            // Legacy Worker fallback (`GET /api/gamelog` supports limit, types, dateFrom, dateTo, beforeCreatedAt, beforeInclusive).
            var legacyQs = new List<string> { $"limit={clampedLimit}" };
            if (cleanTypes.Length > 0)
            {
                legacyQs.Add($"types={Uri.EscapeDataString(string.Join(",", cleanTypes))}");
            }
            if (!string.IsNullOrEmpty(dateFrom))
            {
                legacyQs.Add($"dateFrom={Uri.EscapeDataString(dateFrom)}");
            }
            if (!string.IsNullOrEmpty(dateTo))
            {
                legacyQs.Add($"dateTo={Uri.EscapeDataString(dateTo)}");
            }
            if (!string.IsNullOrEmpty(beforeCreatedAt))
            {
                legacyQs.Add($"beforeCreatedAt={Uri.EscapeDataString(beforeCreatedAt)}");
                if (request.BeforeInclusive) legacyQs.Add("beforeInclusive=1");
            }
            data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/gamelog?" + string.Join("&", legacyQs), ct: ct).ConfigureAwait(false);
        }

        return ParseGameLogRowsFromArray(data);
    }

    public Task<List<GameLogRowItem>> FetchCloudGameLogAsync(DesktopConfig cfg, string? search = null, string? typeFilter = null, int limit = 60, CancellationToken ct = default)
    {
        var types = !string.IsNullOrWhiteSpace(typeFilter) && !string.Equals(typeFilter, "All", StringComparison.OrdinalIgnoreCase)
            ? new[] { typeFilter.Trim() }
            : Array.Empty<string>();
        return FetchCloudGameLogPageAsync(cfg, new GameLogQueryRequest
        {
            Search = search ?? string.Empty,
            Types = types,
            Limit = limit
        }, ct);
    }

    /// <summary>
    /// 1:1 Web `getSessionsLocationSegments` / `getSessionsLocationSegmentsByAnchor`
    /// (`GET /api/gamelog/stats?kind=sessions_segments&amp;beforeId=...&amp;limit=...[&amp;sinceDate=...]`).
    /// </summary>
    public async Task<List<Batch1ImageProcessor.GameLogLocationSegmentRaw>> FetchGameLogSessionsLocationsAsync(
        DesktopConfig cfg,
        long beforeId = 0,
        int limit = 25,
        string? sinceDate = null,
        CancellationToken ct = default)
    {
        int clamped = Math.Clamp(limit <= 0 ? 25 : limit, 1, 200);
        var qs = new List<string>
        {
            "kind=sessions_segments",
            $"limit={clamped}"
        };
        if (beforeId > 0) qs.Add($"beforeId={beforeId}");
        if (!string.IsNullOrWhiteSpace(sinceDate)) qs.Add($"sinceDate={Uri.EscapeDataString(sinceDate.Trim())}");

        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/gamelog/stats?" + string.Join("&", qs), ct: ct).ConfigureAwait(false);
        var list = new List<Batch1ImageProcessor.GameLogLocationSegmentRaw>();
        if (data is not JArray arr) return list;
        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            list.Add(new Batch1ImageProcessor.GameLogLocationSegmentRaw
            {
                Id = o.Value<long?>("id") ?? o.Value<long?>("rowId") ?? 0,
                CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
                Location = o.Value<string>("location") ?? string.Empty,
                WorldId = o.Value<string>("worldId") ?? o.Value<string>("world_id") ?? string.Empty,
                WorldName = o.Value<string>("worldName") ?? o.Value<string>("world_name") ?? string.Empty,
                GroupName = o.Value<string>("groupName") ?? o.Value<string>("group_name") ?? string.Empty,
                TimeMs = Math.Max(0, o.Value<long?>("time") ?? 0)
            });
        }
        return list;
    }

    /// <summary>
    /// 1:1 Web `getSessionsEventsForSegments` (`POST /api/gamelog/sessions/events`, chunked &lt;= 75 locations per call).
    /// </summary>
    public async Task<List<Batch1ImageProcessor.GameLogSessionRawEvent>> FetchGameLogSessionsEventsAsync(
        DesktopConfig cfg,
        IReadOnlyList<string> locationTags,
        string afterDate,
        string beforeDate,
        string selfUserId = "",
        CancellationToken ct = default)
    {
        var list = new List<Batch1ImageProcessor.GameLogSessionRawEvent>();
        if (locationTags == null || locationTags.Count == 0) return list;
        var unique = locationTags
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unique.Count == 0) return list;

        const int ChunkSize = 75;
        for (int i = 0; i < unique.Count; i += ChunkSize)
        {
            var chunk = unique.Skip(i).Take(ChunkSize).ToArray();
            var body = new Dictionary<string, object>
            {
                ["locations"] = chunk,
                ["afterDate"] = afterDate ?? string.Empty,
                ["beforeDate"] = beforeDate ?? string.Empty,
                ["selfUserId"] = selfUserId ?? string.Empty
            };
            JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/gamelog/sessions/events", body, ct: ct).ConfigureAwait(false);
            if (data is not JArray arr) continue;
            foreach (JToken t in arr)
            {
                if (t is not JObject o) continue;
                list.Add(new Batch1ImageProcessor.GameLogSessionRawEvent
                {
                    Type = o.Value<string>("type") ?? string.Empty,
                    CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
                    DisplayName = o.Value<string>("displayName") ?? o.Value<string>("display_name") ?? string.Empty,
                    UserId = o.Value<string>("userId") ?? o.Value<string>("user_id") ?? string.Empty,
                    Location = o.Value<string>("location") ?? string.Empty,
                    VideoUrl = o.Value<string>("videoUrl") ?? o.Value<string>("video_url") ?? string.Empty,
                    VideoName = o.Value<string>("videoName") ?? o.Value<string>("video_name") ?? string.Empty,
                    VideoId = o.Value<string>("videoId") ?? o.Value<string>("video_id") ?? string.Empty
                });
            }
        }
        return list;
    }

    private static List<GameLogRowItem> ParseGameLogRowsFromArray(JToken? data)
    {
        var list = new List<GameLogRowItem>();
        JArray? rows = data as JArray ?? data?["entries"] as JArray ?? data?["items"] as JArray;
        if (rows == null) return list;
        foreach (JToken t in rows)
        {
            if (t is JObject o) list.Add(ParseGameLogRow(o));
        }
        return list;
    }

    private static List<GameLogRowItem> ParseGameLogSearchObject(JToken? data)
    {
        if (data is JArray) return ParseGameLogRowsFromArray(data);
        if (data is not JObject obj) return new List<GameLogRowItem>();

        var merged = new List<GameLogRowItem>();
        static void AppendBucket(JToken? tok, string? forcedType, List<GameLogRowItem> dst)
        {
            if (tok is not JArray arr) return;
            foreach (JToken t in arr)
            {
                if (t is JObject o) dst.Add(ParseGameLogRow(o, forcedType));
            }
        }

        AppendBucket(obj["locationRows"], "Location", merged);
        AppendBucket(obj["joinLeaveRows"], null, merged);
        AppendBucket(obj["videoPlayRows"], "VideoPlay", merged);
        AppendBucket(obj["eventRows"], "Event", merged);
        AppendBucket(obj["portalSpawnRows"], "PortalSpawn", merged);
        AppendBucket(obj["externalRows"], "External", merged);

        merged.Sort((a, b) => string.CompareOrdinal(b.CreatedAt ?? string.Empty, a.CreatedAt ?? string.Empty));
        return merged;
    }

    private static List<GameLogRowItem> FilterGameLogSearchResultRows(
        List<GameLogRowItem> rows,
        string[] cleanTypes,
        string[] cleanVips)
    {
        if (cleanTypes.Length == 0 && cleanVips.Length == 0) return rows;
        var typeSet = cleanTypes.Length > 0 ? new HashSet<string>(cleanTypes, StringComparer.OrdinalIgnoreCase) : null;
        var vipSet = cleanVips.Length > 0 ? new HashSet<string>(cleanVips, StringComparer.OrdinalIgnoreCase) : null;
        return rows.Where(r =>
        {
            if (typeSet != null && !typeSet.Contains(r.Type)) return false;
            if (vipSet != null && !string.Equals(r.Type, "Location", StringComparison.OrdinalIgnoreCase) &&
                !vipSet.Contains(r.UserId))
            {
                return false;
            }
            return true;
        }).ToList();
    }

    private static GameLogRowItem ParseGameLogRow(JObject o, string? forcedType = null)
    {
        string type = !string.IsNullOrWhiteSpace(forcedType)
            ? forcedType!
            : (o.Value<string>("type") ?? string.Empty);
        string worldName = o.Value<string>("worldName") ?? o.Value<string>("world_name") ?? string.Empty;
        string worldId = o.Value<string>("worldId") ?? o.Value<string>("world_id") ?? string.Empty;
        string groupName = o.Value<string>("groupName") ?? o.Value<string>("group_name") ?? string.Empty;
        string location = o.Value<string>("location") ?? string.Empty;
        string instanceId = o.Value<string>("instanceId") ?? o.Value<string>("instance_id") ?? string.Empty;
        string videoUrl = o.Value<string>("videoUrl") ?? o.Value<string>("video_url") ?? string.Empty;
        string videoName = o.Value<string>("videoName") ?? o.Value<string>("video_name") ?? string.Empty;
        string videoId = o.Value<string>("videoId") ?? o.Value<string>("video_id") ?? string.Empty;
        string resourceUrl = o.Value<string>("resourceUrl") ?? o.Value<string>("resource_url") ?? string.Empty;
        string rawData = o.Value<string>("data") ?? o.Value<string>("message") ?? string.Empty;

        // 1:1 Web GameLog/columns.jsx: NEVER populate Detail with displayName for OnPlayerJoined/OnPlayerLeft
        string detail = type switch
        {
            "Location" => GameLogRowItem.FormatLocationDisplay(location, worldName, groupName),
            "OnPlayerJoined" or "OnPlayerLeft" => string.Empty,
            "VideoPlay" => !string.IsNullOrWhiteSpace(videoName) ? videoName : videoUrl,
            "StringLoad" or "ImageLoad" => !string.IsNullOrWhiteSpace(resourceUrl) ? resourceUrl : rawData,
            "Event" or "External" => rawData,
            "PortalSpawn" => !string.IsNullOrWhiteSpace(worldName) ? worldName : GameLogRowItem.FormatLocationDisplay(location, worldName, groupName),
            _ => rawData
        };

        return new GameLogRowItem
        {
            Id = o.Value<long?>("rowId") ?? o.Value<long?>("id") ?? 0,
            CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
            Type = type,
            DisplayName = o.Value<string>("displayName") ?? o.Value<string>("display_name") ?? string.Empty,
            UserId = o.Value<string>("userId") ?? o.Value<string>("user_id") ?? string.Empty,
            WorldId = worldId,
            WorldName = worldName,
            GroupName = groupName,
            Location = location,
            InstanceId = instanceId,
            VideoUrl = videoUrl,
            VideoName = videoName,
            VideoId = videoId,
            ResourceUrl = resourceUrl,
            Detail = detail,
            DurationMs = Math.Max(0, o.Value<long?>("time") ?? 0)
        };
    }

    public async Task<(string WorldName, string Location, string GroupName, long InstanceJoinedAtUtcMs, List<InstancePlayerItem> Players, HashSet<string> RecentlyLeftUserIds)> FetchCurrentInstancePlayersAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/gamelog/current-instance", ct: ct).ConfigureAwait(false);
        string worldName = string.Empty;
        string location = string.Empty;
        string groupName = string.Empty;
        long instanceJoinedMs = 0;
        var activeMap = new Dictionary<string, InstancePlayerItem>(StringComparer.OrdinalIgnoreCase);
        var recentlyLeft = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long recentLeaveCutoffMs = DateTimeOffset.UtcNow.AddSeconds(-120).ToUnixTimeMilliseconds();

        static long ParseUtcMs(string? iso) =>
            !string.IsNullOrWhiteSpace(iso) &&
            DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto)
                ? dto.ToUnixTimeMilliseconds()
                : 0;

        JArray? rows = data is JArray a ? a : data?["entries"] as JArray ?? data?["rows"] as JArray;
        if (rows != null)
        {
            foreach (JToken t in rows)
            {
                if (t is not JObject o) continue;
                string type = o.Value<string>("type") ?? string.Empty;
                if (type == "Location")
                {
                    worldName = o.Value<string>("worldName") ?? o.Value<string>("world_name") ?? worldName;
                    location = o.Value<string>("location") ?? location;
                    groupName = o.Value<string>("groupName") ?? o.Value<string>("group_name") ?? groupName;
                    long locMs = ParseUtcMs(o.Value<string>("created_at") ?? o.Value<string>("createdAt"));
                    if (locMs > 0) instanceJoinedMs = locMs;
                    activeMap.Clear();
                    recentlyLeft.Clear();
                }
                else if (type == "OnPlayerJoined")
                {
                    string dn = (o.Value<string>("displayName") ?? o.Value<string>("display_name") ?? string.Empty).Trim();
                    string uid = (o.Value<string>("userId") ?? o.Value<string>("user_id") ?? string.Empty).Trim();
                    string createdAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty;
                    long joinedMs = ParseUtcMs(createdAt);
                    if (instanceJoinedMs <= 0 && joinedMs > 0) instanceJoinedMs = joinedMs;
                    string key = !string.IsNullOrEmpty(uid) ? uid : dn;
                    if (!string.IsNullOrEmpty(key))
                    {
                        if (!string.IsNullOrEmpty(uid)) recentlyLeft.Remove(uid);
                        // Deduplicate legacy displayName-keyed entry when userId arrives later
                        if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(dn) && activeMap.ContainsKey(dn) && !string.Equals(dn, uid, StringComparison.OrdinalIgnoreCase))
                        {
                            activeMap.Remove(dn);
                        }
                        activeMap[key] = new InstancePlayerItem
                        {
                            UserId = uid,
                            DisplayName = string.IsNullOrEmpty(dn) ? uid : dn,
                            JoinedAt = createdAt,
                            JoinedAtUtcMs = joinedMs > 0 ? joinedMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        };
                    }
                }
                else if (type == "OnPlayerLeft")
                {
                    string dn = (o.Value<string>("displayName") ?? o.Value<string>("display_name") ?? string.Empty).Trim();
                    string uid = (o.Value<string>("userId") ?? o.Value<string>("user_id") ?? string.Empty).Trim();
                    long leftMs = ParseUtcMs(o.Value<string>("created_at") ?? o.Value<string>("createdAt"));
                    bool removed = false;
                    if (!string.IsNullOrEmpty(uid) && activeMap.Remove(uid)) removed = true;
                    if (!string.IsNullOrEmpty(dn) && activeMap.Remove(dn)) removed = true;
                    if (!removed && (!string.IsNullOrEmpty(dn) || !string.IsNullOrEmpty(uid)))
                    {
                        // Fallback scan by displayName or userId when join/leave had asymmetric keys
                        var matchedKeys = activeMap
                            .Where(kv =>
                                (!string.IsNullOrEmpty(uid) && string.Equals(kv.Value.UserId, uid, StringComparison.OrdinalIgnoreCase)) ||
                                (!string.IsNullOrEmpty(dn) && string.Equals(kv.Value.DisplayName, dn, StringComparison.OrdinalIgnoreCase)))
                            .Select(kv => kv.Key)
                            .ToList();
                        foreach (string mk in matchedKeys)
                        {
                            if (!string.IsNullOrWhiteSpace(activeMap[mk].UserId) && leftMs >= recentLeaveCutoffMs)
                            {
                                recentlyLeft.Add(activeMap[mk].UserId);
                            }
                            activeMap.Remove(mk);
                        }
                    }
                    if (!string.IsNullOrEmpty(uid) && leftMs >= recentLeaveCutoffMs)
                    {
                        recentlyLeft.Add(uid);
                    }
                }
            }
        }
        return (worldName, location, groupName, instanceJoinedMs, activeMap.Values.ToList(), recentlyLeft);
    }

    public async Task<List<FriendLogRowItem>> FetchFriendLogHistoryAsync(DesktopConfig cfg, int limit = 100, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, $"/api/friend-log/history?limit={limit}", ct: ct).ConfigureAwait(false);
        var list = new List<FriendLogRowItem>();
        JArray? rows = data is JArray a ? a : data?["entries"] as JArray;
        if (rows == null) return list;
        foreach (JToken t in rows)
        {
            if (t is not JObject o) continue;
            list.Add(new FriendLogRowItem
            {
                Id = o.Value<long?>("id") ?? 0,
                CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
                Type = o.Value<string>("type") ?? string.Empty,
                UserId = o.Value<string>("user_id") ?? o.Value<string>("userId") ?? string.Empty,
                DisplayName = o.Value<string>("display_name") ?? o.Value<string>("displayName") ?? string.Empty,
                PreviousValue = o.Value<string>("previous_display_name") ?? o.Value<string>("previous_trust_level") ?? string.Empty,
                NewValue = o.Value<string>("trust_level") ?? o.Value<string>("display_name") ?? string.Empty
            });
        }
        return list;
    }

    public async Task<List<ModerationRowItem>> FetchModerationListAsync(DesktopConfig cfg, string? currentUserId = null, CancellationToken ct = default)
    {
        var list = new List<ModerationRowItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string BuildModKey(string targetId, string type, string sourceId) =>
            $"{targetId.Trim()}|{type.Trim().ToLowerInvariant()}|{sourceId.Trim()}";

        // 1. Live VRChat player moderations (1:1 Web playerModerationRequest.getPlayerModerations)
        try
        {
            var (code, raw, _) = await ExecuteVrchatApiAsync(
                cfg,
                "https://api.vrchat.cloud/api/1/auth/user/playermoderations",
                "GET",
                ct: ct).ConfigureAwait(false);
            if (code == 200)
            {
                JArray? vrcRows = TryParseArrayNoDateMutation(raw);
                if (vrcRows != null)
                {
                    foreach (JToken t in vrcRows)
                    {
                        if (t is not JObject o) continue;
                        string targetId = (o.Value<string>("targetUserId") ?? o.Value<string>("user_id") ?? string.Empty).Trim();
                        string type = (o.Value<string>("type") ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(targetId) || string.IsNullOrEmpty(type)) continue;
                        string sourceId = (o.Value<string>("sourceUserId") ?? o.Value<string>("source_user_id") ?? string.Empty).Trim();
                        string sourceName = (o.Value<string>("sourceDisplayName") ?? o.Value<string>("source_display_name") ?? string.Empty).Trim();
                        bool ownedByMe = string.IsNullOrWhiteSpace(sourceId) ||
                                         string.IsNullOrWhiteSpace(currentUserId) ||
                                         string.Equals(sourceId, currentUserId, StringComparison.OrdinalIgnoreCase);
                        if (string.IsNullOrWhiteSpace(sourceName))
                        {
                            sourceName = ownedByMe ? "我" : sourceId;
                        }
                        if (!seen.Add(BuildModKey(targetId, type, ownedByMe ? "self" : sourceId))) continue;
                        list.Add(new ModerationRowItem
                        {
                            TargetUserId = targetId,
                            TargetDisplayName = o.Value<string>("targetDisplayName") ?? o.Value<string>("display_name") ?? targetId,
                            SourceUserId = sourceId,
                            SourceDisplayName = sourceName,
                            IsOwnedByMe = ownedByMe,
                            Type = type,
                            CreatedAt = o.Value<string>("created") ?? o.Value<string>("created_at") ?? string.Empty
                        });
                    }
                }
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { /* non-fatal; still merge cloud bootstrap moderations below */ }

        // 2. Cloud bootstrap persisted moderations (`GET /api/bootstrap?part=profiles` matching coreData.ts)
        if (cfg.IsConfigured)
        {
            JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=profiles", ct: ct).ConfigureAwait(false);
            JArray? rows = data?["moderations"] as JArray;
            if (rows != null)
            {
                foreach (JToken t in rows)
                {
                    if (t is not JObject o) continue;
                    string targetId = (o.Value<string>("user_id") ?? o.Value<string>("targetUserId") ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(targetId)) continue;
                    string targetName = o.Value<string>("display_name") ?? o.Value<string>("targetDisplayName") ?? targetId;
                    string createdAt = o.Value<string>("updated_at") ?? o.Value<string>("created_at") ?? string.Empty;

                    bool isBlocked = (o.Value<int?>("block") ?? 0) != 0;
                    bool isMuted = (o.Value<int?>("mute") ?? 0) != 0;
                    string explicitType = (o.Value<string>("type") ?? string.Empty).Trim();

                    void TryAddCloudMod(string modType)
                    {
                        if (!seen.Add(BuildModKey(targetId, modType, "self"))) return;
                        list.Add(new ModerationRowItem
                        {
                            TargetUserId = targetId,
                            TargetDisplayName = targetName,
                            SourceUserId = currentUserId ?? string.Empty,
                            SourceDisplayName = "我",
                            IsOwnedByMe = true,
                            Type = modType,
                            CreatedAt = createdAt
                        });
                    }

                    if (!string.IsNullOrEmpty(explicitType))
                    {
                        TryAddCloudMod(explicitType);
                    }
                    else
                    {
                        if (isBlocked) TryAddCloudMod("block");
                        if (isMuted) TryAddCloudMod("mute");
                    }
                }
            }
        }

        list.Sort((a, b) => string.CompareOrdinal(b.CreatedAt ?? string.Empty, a.CreatedAt ?? string.Empty));
        return list;
    }

    public async Task<List<NotificationRowItem>> FetchCloudNotificationsAsync(DesktopConfig cfg, int limit = 80, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, $"/api/notifications?limit={limit}", ct: ct).ConfigureAwait(false);
        return ParseNotificationsList(data);
    }

    private static List<NotificationRowItem> ParseNotificationsList(JToken? data)
    {
        var list = new List<NotificationRowItem>();
        if (data == null) return list;
        JArray? rows = data as JArray
                       ?? data["entries"] as JArray
                       ?? data["items"] as JArray
                       ?? data["notifications"] as JArray
                       ?? data["notificationsV2"] as JArray
                       ?? data["notificationsV1"] as JArray;
        if (rows == null) return list;
        foreach (JToken t in rows)
        {
            if (t is JObject o) list.Add(ParseNotificationRow(o));
        }
        return list;
    }

    /// <summary>
    /// Fetches cloud-synced local favorites via the real `GET /api/bootstrap?part=favorites` route
    /// (`coreData.ts` only accepts POST/PATCH/DELETE on `/api/favorites`, never GET).
    /// </summary>
    public async Task<LocalCloudFavoritesBundle> FetchCloudLocalFavoritesAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var bundle = new LocalCloudFavoritesBundle();
        if (!cfg.IsConfigured) return bundle;

        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=favorites", ct: ct).ConfigureAwait(false);
        if (data is not JObject obj) return bundle;
        bundle.CloudLoadSucceeded = true;

        static void ParseLocalArray(JToken? tok, string idKey, string category, List<FavoriteCardItem> dst)
        {
            if (tok is not JArray arr) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken t in arr)
            {
                if (t is not JObject o) continue;
                string targetId = (o.Value<string>(idKey) ?? o.Value<string>("target_id") ?? o.Value<string>("favoriteId") ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(targetId)) continue;
                string groupName = (o.Value<string>("group_name") ?? o.Value<string>("groupName") ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(groupName)) groupName = "默认分组";
                if (!seen.Add($"{groupName}|{targetId}")) continue;
                dst.Add(new FavoriteCardItem
                {
                    Id = targetId,
                    TargetId = targetId,
                    Category = category,
                    GroupName = groupName,
                    IsLocal = true,
                    Name = o.Value<string>("name") ?? targetId,
                    Subtitle = o.Value<string>("authorName") ?? o.Value<string>("memo") ?? string.Empty,
                    ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(o.Value<string>("thumbnailImageUrl"), 256)
                });
            }
        }

        ParseLocalArray(obj["favoriteFriends"], "user_id", "friend", bundle.Friends);
        ParseLocalArray(obj["favoriteWorlds"], "world_id", "world", bundle.Worlds);
        ParseLocalArray(obj["favoriteAvatars"], "avatar_id", "avatar", bundle.Avatars);
        return bundle;
    }

    /// <summary>
    /// Fetches live VRChat online favorite groups + friend/world/avatar favorites with 1:1 Web parity
    /// (`favorite/groups`, `favorites?type=*`, `worlds/favorites`, `avatars/favorites`).
    /// </summary>
    public async Task<OnlineFavoritesBundle> FetchOnlineFavoritesBundleAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var bundle = new OnlineFavoritesBundle();

        int maxFriendGroups = 3;
        int maxWorldGroups = 4;
        int maxVrcPlusWorldGroups = 0;
        int maxAvatarGroups = 1;
        int capFriend = 150;
        int capWorld = 100;
        int capVrcPlusWorld = 100;
        int capAvatar = 50;

        async Task<(bool Ok, List<JObject> Rows, string LastErr)> FetchPagedVrcArrayAsync(string basePath, int pageSize, int maxPages)
        {
            var collected = new List<JObject>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool anyOk = false;
            string lastErr = string.Empty;
            string sep = basePath.Contains('?', StringComparison.Ordinal) ? "&" : "?";

            for (int page = 0; page < maxPages; page++)
            {
                int offset = page * pageSize;
                string url = $"https://api.vrchat.cloud/api/1/{basePath}{sep}n={pageSize}&offset={offset}";
                var (code, raw, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
                if (code < 200 || code >= 300)
                {
                    lastErr = ExtractVrcErrorMessage(raw, code);
                    break;
                }
                anyOk = true;
                JArray? arr = TryParseArrayNoDateMutation(raw);
                if (arr == null || arr.Count == 0) break;

                int added = 0;
                int rowsWithId = 0;
                foreach (JToken t in arr)
                {
                    if (t is not JObject o) continue;
                    string id = (o.Value<string>("id") ?? o.Value<string>("favoriteId") ?? string.Empty).Trim();
                    string uniqueKey = !string.IsNullOrEmpty(id)
                        ? $"{id}|{o.Value<string>("type") ?? ""}|{o.Value<string>("name") ?? ""}"
                        : string.Empty;
                    if (!string.IsNullOrEmpty(uniqueKey))
                    {
                        rowsWithId++;
                        if (!seenIds.Add(uniqueKey)) continue;
                    }
                    collected.Add(o);
                    added++;
                }

                if (page > 0 && rowsWithId > 0 && added == 0) break;
                if (arr.Count < pageSize) break;
            }

            return (anyOk, collected, lastErr);
        }

        // Best-effort favorite limits lookup (exact capacities for VRC+ / standard accounts)
        try
        {
            var (limCode, limRaw, _) = await ExecuteVrchatApiAsync(
                cfg,
                "https://api.vrchat.cloud/api/1/auth/user/favoritelimits",
                "GET",
                ct: ct).ConfigureAwait(false);
            if (limCode == 200)
            {
                JObject? limObj = TryParseJsonNoDateMutation(limRaw);
                if (limObj?["maxFavoriteGroups"] is JObject mg)
                {
                    maxFriendGroups = Math.Clamp(mg.Value<int?>("friend") ?? maxFriendGroups, 1, 12);
                    maxWorldGroups = Math.Clamp(mg.Value<int?>("world") ?? maxWorldGroups, 1, 12);
                    maxVrcPlusWorldGroups = Math.Clamp(mg.Value<int?>("vrcPlusWorld") ?? maxVrcPlusWorldGroups, 0, 12);
                    maxAvatarGroups = Math.Clamp(mg.Value<int?>("avatar") ?? maxAvatarGroups, 1, 12);
                }
                if (limObj?["maxFavoritesPerGroup"] is JObject mp)
                {
                    capFriend = Math.Clamp(mp.Value<int?>("friend") ?? capFriend, 1, 500);
                    capWorld = Math.Clamp(mp.Value<int?>("world") ?? capWorld, 1, 500);
                    capVrcPlusWorld = Math.Clamp(mp.Value<int?>("vrcPlusWorld") ?? capVrcPlusWorld, 1, 500);
                    capAvatar = Math.Clamp(mp.Value<int?>("avatar") ?? capAvatar, 1, 500);
                }
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch { /* fallback to official defaults */ }

        var groupsTask = FetchPagedVrcArrayAsync("favorite/groups", 50, 8);
        // 1:1 Web favoriteCoordinator.js: fetch ALL favorite records in one paged `favorites` request (no `type` filter)
        // so `friend`, `world`, `vrcPlusWorld`, and `avatar` are captured together without missing VRC+ world groups.
        var allRawFavsTask = FetchPagedVrcArrayAsync("favorites", 100, 30);
        var worldFavsTask = FetchPagedVrcArrayAsync("worlds/favorites", 100, 12);

        await Task.WhenAll(groupsTask, allRawFavsTask, worldFavsTask).ConfigureAwait(false);

        static string FormatVisibilityZh(string? vis) => (vis ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "public" => "公开",
            "friends" => "仅好友可见",
            _ => "仅自己可见"
        };

        static string DefaultGroupDisplayName(string category, string rawType, string groupName, int slotIndex)
        {
            if (category == "friend") return $"好友分组 {slotIndex}";
            if (category == "avatar") return $"模型分组 {slotIndex}";
            return string.Equals(rawType, "vrcPlusWorld", StringComparison.OrdinalIgnoreCase)
                ? $"VRC+ 世界分组 {slotIndex}"
                : $"世界分组 {slotIndex}";
        }

        var groupMap = new Dictionary<string, FavoriteGroupSummary>(StringComparer.OrdinalIgnoreCase);
        var nextSlotByBucket = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int NextSlot(string bucket)
        {
            int next = nextSlotByBucket.GetValueOrDefault(bucket, 0) + 1;
            nextSlotByBucket[bucket] = next;
            return next;
        }

        void RegisterGroup(string category, string rawType, string groupName, string? displayName, string? visibility, int capacity, int? explicitSlot = null)
        {
            string cleanGroup = (groupName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanGroup)) return;
            string mapKey = $"{category}:{cleanGroup}";
            string slotBucket = string.Equals(rawType, "vrcPlusWorld", StringComparison.OrdinalIgnoreCase)
                ? "vrcPlusWorld"
                : category;
            if (!groupMap.TryGetValue(mapKey, out FavoriteGroupSummary? existing))
            {
                int slotIndex = explicitSlot ?? NextSlot(slotBucket);
                if (slotIndex > nextSlotByBucket.GetValueOrDefault(slotBucket, 0))
                {
                    nextSlotByBucket[slotBucket] = slotIndex;
                }
                string label = string.IsNullOrWhiteSpace(displayName)
                    ? DefaultGroupDisplayName(category, rawType, cleanGroup, slotIndex)
                    : displayName.Trim();
                existing = new FavoriteGroupSummary
                {
                    Key = $"online:{cleanGroup}",
                    GroupName = cleanGroup,
                    DisplayName = label,
                    Category = category,
                    RawType = rawType,
                    IsLocal = false,
                    VisibilityLabel = FormatVisibilityZh(visibility),
                    Capacity = capacity
                };
                groupMap[mapKey] = existing;
                bundle.Groups.Add(existing);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(displayName)) existing.DisplayName = displayName.Trim();
                if (!string.IsNullOrWhiteSpace(visibility)) existing.VisibilityLabel = FormatVisibilityZh(visibility);
                if (!string.IsNullOrWhiteSpace(rawType)) existing.RawType = rawType;
                existing.Capacity = capacity;
            }
        }

        // Seed official default group slots in deterministic order first so custom displayNames overwrite in-place.
        for (int i = 0; i < maxFriendGroups; i++)
        {
            RegisterGroup("friend", "friend", $"group_{i}", null, "private", capFriend, i + 1);
        }
        for (int i = 1; i <= maxWorldGroups; i++)
        {
            RegisterGroup("world", "world", $"worlds{i}", null, "private", capWorld, i);
        }
        for (int i = 1; i <= maxVrcPlusWorldGroups; i++)
        {
            RegisterGroup("world", "vrcPlusWorld", $"vrcPlusWorlds{i}", null, "private", capVrcPlusWorld, i);
        }
        for (int i = 1; i <= maxAvatarGroups; i++)
        {
            RegisterGroup("avatar", "avatar", $"avatars{i}", null, "private", capAvatar, i);
        }

        // Overlay actual VRChat favorite groups returned by `favorite/groups` (including custom names & vrcPlusWorld).
        var avatarTagList = new List<string>();
        var avatarTagSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddAvatarTag(string? tag)
        {
            string clean = (tag ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(clean) && avatarTagSeen.Add(clean))
            {
                avatarTagList.Add(clean);
            }
        }

        for (int i = 1; i <= maxAvatarGroups; i++) AddAvatarTag($"avatars{i}");

        foreach (JObject g in groupsTask.Result.Rows)
        {
            string rawType = (g.Value<string>("type") ?? string.Empty).Trim();
            string name = (g.Value<string>("name") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name)) continue;
            string cat = rawType.ToLowerInvariant() switch
            {
                "friend" => "friend",
                "avatar" => "avatar",
                "world" or "vrcplusworld" => "world",
                _ => string.Empty
            };
            if (string.IsNullOrEmpty(cat)) continue;
            if (cat == "avatar") AddAvatarTag(name);
            int cap = rawType.Equals("vrcPlusWorld", StringComparison.OrdinalIgnoreCase)
                ? capVrcPlusWorld
                : cat switch { "world" => capWorld, "avatar" => capAvatar, _ => capFriend };
            RegisterGroup(cat, rawType, name, g.Value<string>("displayName"), g.Value<string>("visibility"), cap);
        }

        // Partition raw `favorites` rows by type (`friend`, `world`, `vrcPlusWorld`, `avatar`)
        var friendRawRows = new List<JObject>();
        var worldRawRecordByTarget = new Dictionary<string, (string FavId, string GroupName, string RawType)>(StringComparer.OrdinalIgnoreCase);
        var avatarRawRecordsByGroupAndTarget = new Dictionary<string, (string FavId, string TargetId, string GroupName)>(StringComparer.OrdinalIgnoreCase);
        var avatarRawByTargetFallback = new Dictionary<string, (string FavId, string GroupName)>(StringComparer.OrdinalIgnoreCase);

        foreach (JObject r in allRawFavsTask.Result.Rows)
        {
            string rawType = (r.Value<string>("type") ?? string.Empty).Trim();
            string typeLower = rawType.ToLowerInvariant();
            string targetId = (r.Value<string>("favoriteId") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(targetId)) continue;
            string favId = (r.Value<string>("id") ?? targetId).Trim();

            var rowTags = new List<string>();
            if (r["tags"] is JArray tagsArr)
            {
                foreach (JToken t in tagsArr)
                {
                    string s = (t?.Value<string>() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s)) rowTags.Add(s);
                }
            }

            if (typeLower == "friend")
            {
                friendRawRows.Add(r);
            }
            else if (typeLower == "world" || typeLower == "vrcplusworld")
            {
                string normType = typeLower == "vrcplusworld" ? "vrcPlusWorld" : "world";
                string defGrp = normType == "vrcPlusWorld" ? "vrcPlusWorlds1" : "worlds1";
                string grp = rowTags.Count > 0 ? rowTags[0] : defGrp;
                if (grp.StartsWith("vrcPlus", StringComparison.OrdinalIgnoreCase)) normType = "vrcPlusWorld";
                worldRawRecordByTarget[targetId] = (favId, grp, normType);
            }
            else if (typeLower == "avatar")
            {
                if (rowTags.Count == 0) rowTags.Add("avatars1");
                foreach (string tag in rowTags)
                {
                    AddAvatarTag(tag);
                    avatarRawRecordsByGroupAndTarget[$"{tag}|{targetId}"] = (favId, targetId, tag);
                    avatarRawByTargetFallback.TryAdd(targetId, (favId, tag));
                }
            }
        }

        // 1:1 Web favoriteCoordinator.js: `avatars/favorites` response does NOT carry `favoriteGroup` or `favoriteId`,
        // so query `avatars/favorites?tag=<groupTag>` per avatar group tag and skip `releaseStatus == "hidden"`.
        var avatarTagTasks = avatarTagList
            .Select(async tag => (Tag: tag, Res: await FetchPagedVrcArrayAsync(
                $"avatars/favorites?tag={Uri.EscapeDataString(tag)}", 100, 8).ConfigureAwait(false)))
            .ToArray();
        var avatarTagResults = avatarTagTasks.Length > 0
            ? await Task.WhenAll(avatarTagTasks).ConfigureAwait(false)
            : Array.Empty<(string Tag, (bool Ok, List<JObject> Rows, string LastErr) Res)>();

        bool anyAvatarTagOk = avatarTagResults.Any(x => x.Res.Ok);
        bool anySucceeded = groupsTask.Result.Ok || allRawFavsTask.Result.Ok || worldFavsTask.Result.Ok || anyAvatarTagOk;
        bundle.OnlineLoadSucceeded = anySucceeded;
        if (!anySucceeded)
        {
            bundle.Groups.Clear();
            bundle.ErrorMessage = new[]
            {
                groupsTask.Result.LastErr,
                allRawFavsTask.Result.LastErr,
                worldFavsTask.Result.LastErr,
                avatarTagResults.Select(x => x.Res.LastErr).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty
            }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "无法读取 VRChat 在线收藏，请确认已登录 VRChat。";
            return bundle;
        }

        // 1. Friends favorites (`favorites` where type == friend)
        var seenFriendItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JObject o in friendRawRows)
        {
            string targetId = (o.Value<string>("favoriteId") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(targetId)) continue;
            string favRecordId = (o.Value<string>("id") ?? targetId).Trim();
            string grpName = o["tags"] is JArray tags && tags.Count > 0
                ? (tags[0]?.Value<string>() ?? "group_0").Trim()
                : "group_0";
            if (string.IsNullOrEmpty(grpName)) grpName = "group_0";
            if (!seenFriendItems.Add($"{grpName}|{targetId}")) continue;
            RegisterGroup("friend", "friend", grpName, null, null, capFriend);
            bundle.Items.Add(new FavoriteCardItem
            {
                Id = favRecordId,
                TargetId = targetId,
                Category = "friend",
                GroupName = grpName,
                IsLocal = false,
                Name = targetId
            });
        }

        // 2. World favorites (`worlds/favorites` enriched + fallback raw `favorites` world & vrcPlusWorld)
        var seenWorldTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JObject w in worldFavsTask.Result.Rows)
        {
            string wid = (w.Value<string>("id") ?? string.Empty).Trim();
            // 1:1 Web favoriteCoordinator.js: skip VRChat placeholder rows `{ id: "???", name: "???" }` for deleted/private worlds
            if (string.IsNullOrEmpty(wid) ||
                string.Equals(wid, "???", StringComparison.Ordinal) ||
                !wid.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string grpName = (w.Value<string>("favoriteGroup") ?? string.Empty).Trim();
            string favId = (w.Value<string>("favoriteId") ?? string.Empty).Trim();
            string rawType = string.Empty;
            if (worldRawRecordByTarget.TryGetValue(wid, out var rawRec))
            {
                if (string.IsNullOrEmpty(grpName)) grpName = rawRec.GroupName;
                if (string.IsNullOrEmpty(favId)) favId = rawRec.FavId;
                rawType = rawRec.RawType;
            }
            if (string.IsNullOrEmpty(grpName)) grpName = "worlds1";
            if (string.IsNullOrEmpty(favId)) favId = wid;
            if (string.IsNullOrEmpty(rawType))
            {
                rawType = grpName.StartsWith("vrcPlus", StringComparison.OrdinalIgnoreCase) ? "vrcPlusWorld" : "world";
            }
            if (!seenWorldTargets.Add($"{grpName}|{wid}")) continue;

            RegisterGroup("world", rawType, grpName, null, null, rawType == "vrcPlusWorld" ? capVrcPlusWorld : capWorld);
            int occ = w.Value<int?>("occupants") ?? 0;
            string author = w.Value<string>("authorName") ?? string.Empty;
            string subtitle = !string.IsNullOrWhiteSpace(author)
                ? (occ > 0 ? $"{author} · {occ} 人在线" : author)
                : (occ > 0 ? $"{occ} 人在线" : string.Empty);
            bundle.Items.Add(new FavoriteCardItem
            {
                Id = favId,
                TargetId = wid,
                Category = "world",
                GroupName = grpName,
                IsLocal = false,
                OnlineCount = occ,
                Name = w.Value<string>("name") ?? wid,
                Subtitle = subtitle,
                ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
                    w.Value<string>("thumbnailImageUrl") ?? w.Value<string>("imageUrl"), 256)
            });
        }
        foreach (var kv in worldRawRecordByTarget)
        {
            string wid = kv.Key;
            string grpName = kv.Value.GroupName;
            if (!seenWorldTargets.Add($"{grpName}|{wid}")) continue;
            string rawType = kv.Value.RawType;
            RegisterGroup("world", rawType, grpName, null, null, rawType == "vrcPlusWorld" ? capVrcPlusWorld : capWorld);
            bundle.Items.Add(new FavoriteCardItem
            {
                Id = kv.Value.FavId,
                TargetId = wid,
                Category = "world",
                GroupName = grpName,
                IsLocal = false,
                Name = wid,
                Subtitle = "私有或已下架世界"
            });
        }

        // 3. Avatar favorites (`avatars/favorites?tag=<groupTag>` enriched + fallback raw `favorites` type == avatar)
        var seenAvatarTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, res) in avatarTagResults)
        {
            foreach (JObject a in res.Rows)
            {
                string aid = (a.Value<string>("id") ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(aid) || string.Equals(aid, "???", StringComparison.Ordinal)) continue;
                string releaseStatus = (a.Value<string>("releaseStatus") ?? string.Empty).Trim();
                if (string.Equals(releaseStatus, "hidden", StringComparison.OrdinalIgnoreCase)) continue;

                string grpName = (a.Value<string>("favoriteGroup") ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(grpName)) grpName = tag;
                string favId = (a.Value<string>("favoriteId") ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(favId))
                {
                    if (avatarRawRecordsByGroupAndTarget.TryGetValue($"{grpName}|{aid}", out var exactRec))
                    {
                        favId = exactRec.FavId;
                    }
                    else if (avatarRawByTargetFallback.TryGetValue(aid, out var fbRec))
                    {
                        favId = fbRec.FavId;
                    }
                    else
                    {
                        favId = aid;
                    }
                }
                if (!seenAvatarTargets.Add($"{grpName}|{aid}")) continue;

                RegisterGroup("avatar", "avatar", grpName, null, null, capAvatar);
                bundle.Items.Add(new FavoriteCardItem
                {
                    Id = favId,
                    TargetId = aid,
                    Category = "avatar",
                    GroupName = grpName,
                    IsLocal = false,
                    Name = a.Value<string>("name") ?? aid,
                    Subtitle = a.Value<string>("authorName") ?? string.Empty,
                    ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
                        a.Value<string>("thumbnailImageUrl") ?? a.Value<string>("imageUrl"), 256)
                });
            }
        }
        foreach (var kv in avatarRawRecordsByGroupAndTarget)
        {
            string aid = kv.Value.TargetId;
            string grpName = kv.Value.GroupName;
            if (!seenAvatarTargets.Add($"{grpName}|{aid}")) continue;
            RegisterGroup("avatar", "avatar", grpName, null, null, capAvatar);
            bundle.Items.Add(new FavoriteCardItem
            {
                Id = kv.Value.FavId,
                TargetId = aid,
                Category = "avatar",
                GroupName = grpName,
                IsLocal = false,
                Name = aid,
                Subtitle = "私有或已下架模型"
            });
        }

        return bundle;
    }

    public async Task<List<FavoriteCardItem>> FetchCloudFavoritesAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var online = await FetchOnlineFavoritesBundleAsync(cfg, ct).ConfigureAwait(false);
        var local = await FetchCloudLocalFavoritesAsync(cfg, ct).ConfigureAwait(false);
        var list = new List<FavoriteCardItem>(online.Items.Count + local.Friends.Count + local.Worlds.Count + local.Avatars.Count);
        list.AddRange(online.Items);
        list.AddRange(local.Friends);
        list.AddRange(local.Worlds);
        list.AddRange(local.Avatars);
        return list;
    }

    public async Task<Dictionary<string, string>> FetchUserMemosAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        try
        {
            var (userMemos, _, _, _) = await FetchBootstrapMemosBundleAsync(cfg, ct).ConfigureAwait(false);
            return userMemos;
        }
        catch (CloudUnauthorizedException) { throw; }
        catch { /* non-fatal */ }
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public async Task SaveUserMemoAsync(DesktopConfig cfg, string userId, string memo, CancellationToken ct = default)
    {
        string cleanId = userId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(cleanId)) return;
        if (string.IsNullOrWhiteSpace(memo))
        {
            await CloudRequestAsync(
                cfg,
                HttpMethod.Delete,
                $"/api/memos?kind=user&id={Uri.EscapeDataString(cleanId)}",
                ct: ct).ConfigureAwait(false);
            return;
        }
        await CloudRequestAsync(cfg, HttpMethod.Put, "/api/memos", new
        {
            kind = "user",
            id = cleanId,
            memo
        }, ct).ConfigureAwait(false);
    }

    public async Task<List<HotWorldStatItem>> FetchHotWorldsAsync(DesktopConfig cfg, int days = 30, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, $"/api/feed/hot-worlds?days={days}&limit=20", ct: ct).ConfigureAwait(false);
        var list = new List<HotWorldStatItem>();
        JArray? rows = data is JArray a ? a : data?["worlds"] as JArray ?? data?["items"] as JArray;
        if (rows == null) return list;
        int maxVisits = 1;
        foreach (JToken t in rows)
        {
            if (t is not JObject o) continue;
            int visits = o.Value<int?>("visitCount") ?? o.Value<int?>("visits") ?? 0;
            if (visits > maxVisits) maxVisits = visits;
            list.Add(new HotWorldStatItem
            {
                WorldId = o.Value<string>("worldId") ?? string.Empty,
                WorldName = o.Value<string>("worldName") ?? o.Value<string>("worldId") ?? "Unknown",
                VisitCount = visits,
                UniqueFriends = o.Value<int?>("uniqueFriends") ?? 0,
                Trend = o.Value<string>("trend") ?? "stable"
            });
        }
        int rank = 1;
        foreach (var item in list)
        {
            item.Rank = rank++;
            item.Ratio = Math.Clamp((double)item.VisitCount / maxVisits, 0.05, 1.0);
        }
        return list;
    }

    public async Task<InstanceActivityFetchResult> FetchInstanceActivityAsync(
        DesktopConfig cfg,
        DateTimeOffset dateLocal,
        string? userId = null,
        string? displayName = null,
        CancellationToken ct = default)
    {
        var (start, nextMidnight) = Batch1ImageProcessor.GetLocalDayBounds(dateLocal);
        DateTimeOffset end = nextMidnight.AddMilliseconds(-1);
        var qs = new List<string>
        {
            $"startDate={Uri.EscapeDataString(start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))}",
            $"endDate={Uri.EscapeDataString(end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture))}"
        };
        if (!string.IsNullOrWhiteSpace(userId))
        {
            qs.Add($"userId={Uri.EscapeDataString(userId.Trim())}");
        }
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            qs.Add($"displayName={Uri.EscapeDataString(displayName.Trim())}");
        }
        string path = "/api/gamelog/instance-activity?" + string.Join("&", qs);
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, path, ct: ct).ConfigureAwait(false);
        return ParseInstanceActivityPayload(data);
    }

    public async Task<HashSet<string>> FetchInstanceActivityDatesAsync(
        DesktopConfig cfg,
        string? userId = null,
        CancellationToken ct = default)
    {
        string query = !string.IsNullOrWhiteSpace(userId)
            ? $"?userId={Uri.EscapeDataString(userId.Trim())}"
            : string.Empty;
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/gamelog/instance-activity/dates" + query, ct: ct).ConfigureAwait(false);
        return ParseInstanceActivityDatesPayload(data);
    }

    public static InstanceActivityFetchResult ParseInstanceActivityPayload(JToken? data)
    {
        var result = new InstanceActivityFetchResult();
        if (data is not JObject root) return result;

        static InstanceActivityPlayerRow? ParseRow(JToken tok, string fallbackLocation = "")
        {
            if (tok is not JObject o) return null;
            string createdRaw = (o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty).Trim();
            if (!DateTimeOffset.TryParse(createdRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset leaveTime))
            {
                return null;
            }
            string loc = (o.Value<string>("location") ?? fallbackLocation).Trim();
            if (string.IsNullOrWhiteSpace(loc) || string.Equals(loc, "traveling", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            // Worker returns `time` in milliseconds (exact 1:1 Web useInstanceActivityData.js: joinTime = created_at - time).
            long durationMs = Math.Max(0L, o.Value<long?>("time") ?? 0L);
            if (durationMs <= 0) durationMs = 1000L;
            DateTimeOffset joinTime = leaveTime.AddMilliseconds(-durationMs);
            return new InstanceActivityPlayerRow
            {
                Id = o.Value<long?>("id") ?? 0L,
                Location = loc,
                UserId = (o.Value<string>("user_id") ?? o.Value<string>("userId") ?? string.Empty).Trim(),
                DisplayName = (o.Value<string>("display_name") ?? o.Value<string>("displayName") ?? string.Empty).Trim(),
                JoinTime = joinTime,
                LeaveTime = leaveTime,
                DurationMs = durationMs,
                CreatedAtIso = createdRaw
            };
        }

        if (root["currentUserData"] is JArray currentArr)
        {
            foreach (JToken tok in currentArr)
            {
                InstanceActivityPlayerRow? row = ParseRow(tok);
                if (row != null) result.CurrentUserRows.Add(row);
            }
        }

        if (root["detailEntries"] is JArray detailArr)
        {
            foreach (JToken entry in detailArr)
            {
                if (entry is not JArray pair || pair.Count < 2) continue;
                string loc = (pair[0]?.Value<string>() ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(loc) || pair[1] is not JArray rowsArr) continue;
                var bucket = result.DetailByLocation.TryGetValue(loc, out List<InstanceActivityPlayerRow>? existing)
                    ? existing
                    : (result.DetailByLocation[loc] = new List<InstanceActivityPlayerRow>());
                foreach (JToken rowTok in rowsArr)
                {
                    InstanceActivityPlayerRow? row = ParseRow(rowTok, loc);
                    if (row != null) bucket.Add(row);
                }
            }
        }

        return result;
    }

    public static HashSet<string> ParseInstanceActivityDatesPayload(JToken? data, TimeZoneInfo? localTimeZone = null)
    {
        var dates = new HashSet<string>(StringComparer.Ordinal);
        JArray? arr = data as JArray ?? data?["dates"] as JArray;
        if (arr == null) return dates;
        TimeZoneInfo tz = localTimeZone ?? TimeZoneInfo.Local;
        foreach (JToken tok in arr)
        {
            string raw = (tok?.Value<string>() ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw.Length == 10 && DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                dates.Add(raw);
                continue;
            }
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dto))
            {
                DateTimeOffset local = TimeZoneInfo.ConvertTime(dto, tz);
                dates.Add(local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
        }
        return dates;
    }

    public async Task<List<CloudScreenshotItem>> FetchCloudScreenshotsAsync(DesktopConfig cfg, int limit = 40, CancellationToken ct = default)
    {
        if (!DualChannelSyncClient.TryNormalizeCloudUrl(cfg.CloudUrl, out string baseUrl)) return new List<CloudScreenshotItem>();
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, $"/api/screenshots?limit={limit}", ct: ct).ConfigureAwait(false);
        var list = new List<CloudScreenshotItem>();
        JArray? rows = data is JArray a ? a : data?["items"] as JArray ?? data?["screenshots"] as JArray;
        if (rows == null) return list;
        foreach (JToken t in rows)
        {
            if (t is not JObject o) continue;
            string id = o.Value<string>("id") ?? string.Empty;
            string rawUrl = o.Value<string>("url") ?? $"/api/media/screenshots/{Uri.EscapeDataString(id)}";
            string fullUrl = rawUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? rawUrl : baseUrl + rawUrl;
            list.Add(new CloudScreenshotItem
            {
                Id = id,
                TakenAt = o.Value<string>("taken_at") ?? o.Value<string>("created_at") ?? string.Empty,
                WorldName = o.Value<string>("world_name") ?? o.Value<string>("worldName") ?? string.Empty,
                FileName = o.Value<string>("local_filename") ?? id,
                ImageUrl = fullUrl
            });
        }
        return list;
    }

    public async Task<CloudTranslationResult> TranslateTextViaWorkersAiDetailedAsync(
        DesktopConfig cfg,
        string text,
        string targetLang,
        string sourceLang = "auto",
        string? model = null,
        string? customPrompt = null,
        CancellationToken ct = default)
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["text"] = text,
                ["sourceLang"] = string.IsNullOrWhiteSpace(sourceLang) ? "auto" : sourceLang.Trim(),
                ["targetLang"] = targetLang.Trim(),
                ["model"] = string.IsNullOrWhiteSpace(model) ? Batch1ImageProcessor.DefaultCloudflareAiModel : model.Trim()
            };
            if (!string.IsNullOrWhiteSpace(customPrompt))
            {
                payload["prompt"] = customPrompt.Trim();
            }

            JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/chat/translate/workers-ai", payload, ct).ConfigureAwait(false);
            string translated = data?["translatedText"]?.Value<string>()?.Trim()
                ?? data?["translation"]?.Value<string>()?.Trim()
                ?? string.Empty;
            WorkersAiDailyQuotaDto? quota = ParseWorkersAiQuota(data?["quota"] as JObject);
            if (string.IsNullOrEmpty(translated))
            {
                return new CloudTranslationResult { Ok = false, ErrorMessage = "Workers AI 返回了空译文。", Quota = quota };
            }
            return new CloudTranslationResult { Ok = true, TranslatedText = translated, Quota = quota };
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (CloudApiException apiEx)
        {
            bool exhausted = string.Equals(apiEx.ErrorCode, "WORKERS_AI_QUOTA_EXHAUSTED", StringComparison.OrdinalIgnoreCase);
            WorkersAiDailyQuotaDto? serverQuota = ParseWorkersAiQuota(apiEx.ErrorBody?["quota"] as JObject);
            if (exhausted && serverQuota != null)
            {
                serverQuota.Exhausted = true;
            }
            return new CloudTranslationResult
            {
                Ok = false,
                ErrorMessage = apiEx.Message,
                QuotaExhausted = exhausted,
                Quota = serverQuota ?? (exhausted
                    ? new WorkersAiDailyQuotaDto
                    {
                        DailyFreeNeurons = 10_000,
                        UsedNeurons = 10_000,
                        RemainingNeurons = 0,
                        RemainingPercent = 0,
                        Exhausted = true
                    }
                    : null)
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new CloudTranslationResult { Ok = false, ErrorMessage = TranslateNetworkException(ex) };
        }
    }

    /// <summary>
    /// 1:1 Web `advanced.js:translateText` supporting Cloudflare Workers AI, Google Translate, and OpenAI-compatible APIs.
    /// </summary>
    public async Task<CloudTranslationResult> TranslateTextUnifiedAsync(
        DesktopConfig cfg,
        CloudTranslationApiConfigDto apiCfg,
        string text,
        string targetLang,
        string sourceLang = "auto",
        string? promptOverride = null,
        bool allowWhenDisabled = false,
        bool isTestEndpoint = false,
        CancellationToken ct = default)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new CloudTranslationResult { Ok = false, ErrorMessage = "待翻译文本不能为空。" };
        }
        if (!apiCfg.TranslationApiEnabled && !allowWhenDisabled)
        {
            return new CloudTranslationResult { Ok = false, ErrorMessage = "翻译 API 未开启。" };
        }

        string provider = (apiCfg.TranslationApiType ?? "cloudflare").Trim().ToLowerInvariant();
        if (provider == "cloudflare")
        {
            string model = string.IsNullOrWhiteSpace(apiCfg.TranslationCloudflareModel)
                ? Batch1ImageProcessor.DefaultCloudflareAiModel
                : apiCfg.TranslationCloudflareModel.Trim();
            string prompt = !string.IsNullOrWhiteSpace(promptOverride)
                ? promptOverride.Trim()
                : (apiCfg.TranslationCloudflarePrompt ?? string.Empty).Trim();
            return await TranslateTextViaWorkersAiDetailedAsync(cfg, trimmed, targetLang, sourceLang, model, prompt, ct).ConfigureAwait(false);
        }

        if (provider == "google")
        {
            string key = (apiCfg.TranslationGoogleApiKey ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(key))
            {
                return new CloudTranslationResult { Ok = false, ErrorMessage = "尚未配置 Google 翻译 API 密钥。" };
            }
            try
            {
                string url = $"https://translation.googleapis.com/language/translate/v2?key={Uri.EscapeDataString(key)}";
                var opts = new JObject
                {
                    ["url"] = url,
                    ["method"] = "POST",
                    ["headers"] = new JObject
                    {
                        ["Content-Type"] = "application/json",
                        ["Referer"] = "https://vrcx.app"
                    },
                    ["body"] = JsonConvert.SerializeObject(new
                    {
                        q = trimmed,
                        target = targetLang.Trim(),
                        format = "text"
                    })
                };
                var (status, rawData, _) = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: true, ct).ConfigureAwait(false);
                if (status != 200)
                {
                    return new CloudTranslationResult { Ok = false, ErrorMessage = $"Google 翻译请求失败（HTTP {status}）。" };
                }
                JObject? root = TryParseJsonNoDateMutation(rawData);
                string translated = root?["data"]?["translations"]?[0]?["translatedText"]?.Value<string>()?.Trim() ?? string.Empty;
                return string.IsNullOrEmpty(translated)
                    ? new CloudTranslationResult { Ok = false, ErrorMessage = "Google 翻译返回了空结果。" }
                    : new CloudTranslationResult { Ok = true, TranslatedText = translated };
            }
            catch (CloudUnauthorizedException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new CloudTranslationResult { Ok = false, ErrorMessage = $"Google 翻译失败：{TranslateNetworkException(ex)}" };
            }
        }

        // OpenAI-compatible provider
        string endpoint = string.IsNullOrWhiteSpace(apiCfg.TranslationApiEndpoint)
            ? Batch1ImageProcessor.DefaultOpenAiEndpoint
            : apiCfg.TranslationApiEndpoint.Trim();
        string oaModel = (apiCfg.TranslationApiModel ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(oaModel))
        {
            return new CloudTranslationResult { Ok = false, ErrorMessage = "请填写 OpenAI API 端点和模型名称。" };
        }
        if (!Batch1ImageProcessor.IsValidPublicHttpsUrl(endpoint))
        {
            return new CloudTranslationResult { Ok = false, ErrorMessage = "API 端点必须是公网 https:// 地址（禁止 http://、本地或私网地址）。" };
        }

        string sysPrompt = !string.IsNullOrWhiteSpace(promptOverride)
            ? promptOverride.Trim()
            : (!string.IsNullOrWhiteSpace(apiCfg.TranslationApiPrompt)
                ? apiCfg.TranslationApiPrompt.Trim()
                : $"You are a translation assistant. Translate the user message into {targetLang}. Only return the translated text.");

        try
        {
            var headers = new JObject
            {
                ["Content-Type"] = "application/json",
                ["Referer"] = "https://vrcx.app",
                ["HTTP-Referer"] = "https://vrcx.app",
                ["X-Title"] = "VRCXD"
            };
            if (!string.IsNullOrWhiteSpace(apiCfg.TranslationApiKey))
            {
                headers["Authorization"] = "Bearer " + apiCfg.TranslationApiKey.Trim();
            }

            var opts = new JObject
            {
                ["url"] = endpoint,
                ["method"] = "POST",
                ["headers"] = headers,
                ["body"] = JsonConvert.SerializeObject(new
                {
                    model = oaModel,
                    messages = new[]
                    {
                        new { role = "system", content = sysPrompt },
                        new { role = "user", content = trimmed }
                    }
                })
            };
            if (isTestEndpoint)
            {
                opts["translationTestEndpoint"] = true;
            }
            var (status, rawData, _) = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: true, ct).ConfigureAwait(false);
            if (status != 200)
            {
                return new CloudTranslationResult { Ok = false, ErrorMessage = $"OpenAI 翻译请求失败（HTTP {status}）。" };
            }
            JObject? root = TryParseJsonNoDateMutation(rawData);
            string translated = root?["choices"]?[0]?["message"]?["content"]?.Value<string>()?.Trim() ?? string.Empty;
            return string.IsNullOrEmpty(translated)
                ? new CloudTranslationResult { Ok = false, ErrorMessage = "OpenAI 返回了空译文。" }
                : new CloudTranslationResult { Ok = true, TranslatedText = translated };
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new CloudTranslationResult { Ok = false, ErrorMessage = $"OpenAI 翻译失败：{TranslateNetworkException(ex)}" };
        }
    }

    public async Task<(bool Ok, List<string> Models, string Error)> FetchOpenAiTranslationModelsAsync(
        DesktopConfig cfg,
        string endpoint,
        string? apiKey,
        CancellationToken ct = default)
    {
        string modelsUrl = Batch1ImageProcessor.ResolveOpenAiModelsUrl(endpoint);
        if (string.IsNullOrEmpty(modelsUrl))
        {
            return (false, new List<string>(), "API 端点必须是公网 https:// 地址（禁止 http://、本地或私网地址）。");
        }
        try
        {
            var headers = new JObject();
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                headers["Authorization"] = "Bearer " + apiKey.Trim();
            }
            var opts = new JObject
            {
                ["url"] = modelsUrl,
                ["method"] = "GET",
                ["headers"] = headers,
                ["translationTestEndpoint"] = true
            };
            var (status, rawData, _) = await ExecuteViaCloudRelayAsync(cfg, opts, forceCloudDirect: true, ct).ConfigureAwait(false);
            if (status != 200)
            {
                return (false, new List<string>(), $"获取模型列表失败（HTTP {status}）。");
            }
            JToken? parsed = null;
            try { parsed = JToken.Parse(rawData); } catch { /* ignore */ }
            JArray? arr = parsed is JObject obj ? obj["data"] as JArray : parsed as JArray;
            if (arr == null)
            {
                return (false, new List<string>(), "接口返回格式异常，未能识别模型列表。");
            }
            var models = new List<string>();
            foreach (JToken tok in arr)
            {
                if (tok is not JObject mo) continue;
                string? id = mo["id"]?.Value<string>() ?? mo["name"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(id)) models.Add(id.Trim());
            }
            models = models.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            return (true, models, string.Empty);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, new List<string>(), $"获取模型列表失败：{TranslateNetworkException(ex)}");
        }
    }

    public async Task<ChatMessagesPageResult> FetchChatMessagesPageAsync(
        DesktopConfig cfg,
        int limit = 20,
        string? before = null,
        string? beforeId = null,
        bool heartbeat = true,
        CancellationToken ct = default)
    {
        var query = new List<string> { $"limit={Math.Clamp(limit, 1, 200)}" };
        if (!string.IsNullOrWhiteSpace(before))
        {
            query.Add("before=" + Uri.EscapeDataString(before.Trim()));
            query.Add("heartbeat=0");
            if (!string.IsNullOrWhiteSpace(beforeId))
            {
                query.Add("beforeId=" + Uri.EscapeDataString(beforeId.Trim()));
            }
        }
        else if (!heartbeat)
        {
            query.Add("heartbeat=0");
        }
        string path = "/api/chat/messages?" + string.Join("&", query);
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, path, ct: ct).ConfigureAwait(false);

        var result = new ChatMessagesPageResult
        {
            HasMore = data?["hasMore"]?.Value<bool>() ?? false,
            NextBefore = data?["nextBefore"]?.Value<string>() ?? string.Empty,
            NextBeforeId = data?["nextBeforeId"]?.Value<string>() ?? string.Empty,
            ChatDbDedicated = data?["chatDbDedicated"]?.Value<bool>() ?? true,
            Config = ParseChatTranslatorCloudConfig(data?["config"] as JObject),
            WorkersAiQuota = ParseWorkersAiQuota(data?["workersAiQuota"] as JObject)
        };
        if (data?["messages"] is JArray msgArr)
        {
            foreach (JToken t in msgArr)
            {
                if (t is JObject mo)
                {
                    result.Messages.Add(ParseOscChatMessage(mo));
                }
            }
        }
        if (data?["devices"] is JArray devArr)
        {
            result.Devices = new List<ChatAgentDeviceItem>();
            foreach (JToken t in devArr)
            {
                if (t is JObject dObj)
                {
                    result.Devices.Add(ParseChatAgentDevice(dObj));
                }
            }
        }
        return result;
    }

    public async Task<(ChatTranslatorCloudConfigDto? Config, bool ChatDbDedicated)> FetchChatTranslatorConfigAsync(
        DesktopConfig cfg,
        CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/chat/config", ct: ct).ConfigureAwait(false);
        return (
            ParseChatTranslatorCloudConfig(data?["config"] as JObject),
            data?["chatDbDedicated"]?.Value<bool>() ?? true
        );
    }

    public async Task<(ChatTranslatorCloudConfigDto? Config, bool ChatDbDedicated)> SaveChatTranslatorConfigAsync(
        DesktopConfig cfg,
        ChatTranslatorCloudConfigDto payload,
        CancellationToken ct = default)
    {
        var body = new
        {
            oscEnabled = payload.OscEnabled,
            oscSendPort = Batch1ImageProcessor.NormalizeOscPort(payload.OscSendPort, Batch1ImageProcessor.DefaultOscSendPort),
            oscListenEnabled = payload.OscListenEnabled,
            oscListenPort = Batch1ImageProcessor.NormalizeOscPort(payload.OscListenPort, Batch1ImageProcessor.DefaultOscListenPort),
            oscForwardToVrchat = payload.OscForwardToVrchat,
            translateEnabled = payload.TranslateEnabled,
            sourceLang = string.IsNullOrWhiteSpace(payload.SourceLang) ? "auto" : payload.SourceLang.Trim(),
            targetLang = string.IsNullOrWhiteSpace(payload.TargetLang) ? "en" : payload.TargetLang.Trim(),
            displayMode = Batch1ImageProcessor.NormalizeChatDisplayMode(payload.DisplayMode),
            immediate = payload.Immediate,
            playSfx = payload.PlaySfx,
            syncTyping = payload.SyncTyping,
            autoTranslateDesktop = payload.AutoTranslateDesktop,
            targetDeviceId = (payload.TargetDeviceId ?? string.Empty).Trim()
        };
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Put, "/api/chat/config", body, ct).ConfigureAwait(false);
        return (
            ParseChatTranslatorCloudConfig(data?["config"] as JObject),
            data?["chatDbDedicated"]?.Value<bool>() ?? true
        );
    }

    public async Task<CloudChatSendResult> SendCloudChatMessageAsync(
        DesktopConfig cfg,
        string sourceText,
        string translatedText,
        string sentText,
        string sourceLang,
        string targetLang,
        string displayMode,
        bool immediate,
        bool playSfx,
        int oscPort,
        string? targetDeviceId,
        bool sendToVrc = true,
        string? localDeliveryStatus = null,
        string? localErrorMessage = null,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["sourceText"] = sourceText,
            ["translatedText"] = translatedText,
            ["sentText"] = sentText,
            ["sourceLang"] = string.IsNullOrWhiteSpace(sourceLang) ? "auto" : sourceLang.Trim(),
            ["targetLang"] = string.Equals(displayMode, "source_only", StringComparison.OrdinalIgnoreCase) ? string.Empty : (targetLang ?? string.Empty).Trim(),
            ["displayMode"] = Batch1ImageProcessor.NormalizeChatDisplayMode(displayMode),
            ["immediate"] = immediate,
            ["playSfx"] = playSfx,
            ["oscPort"] = Batch1ImageProcessor.NormalizeOscPort(oscPort, Batch1ImageProcessor.DefaultOscSendPort),
            ["sendToVrc"] = sendToVrc
        };
        if (!string.IsNullOrWhiteSpace(targetDeviceId))
        {
            body["targetDeviceId"] = targetDeviceId.Trim();
        }
        if (!sendToVrc && !string.IsNullOrWhiteSpace(localDeliveryStatus))
        {
            body["localDeliveryStatus"] = localDeliveryStatus.Trim();
            if (!string.IsNullOrWhiteSpace(localErrorMessage))
            {
                body["localErrorMessage"] = localErrorMessage.Trim();
            }
        }
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/chat/send", body, ct).ConfigureAwait(false);
        OscChatMessageItem? msg = data?["message"] is JObject mo ? ParseOscChatMessage(mo) : null;
        string delivery = data?["deliveryStatus"]?.Value<string>() ?? "skipped";
        return new CloudChatSendResult
        {
            Ok = true,
            Message = msg,
            DeliveryStatus = delivery,
            ErrorMessage = msg?.ErrorMessage ?? string.Empty
        };
    }

    public async Task SendCloudChatTypingAsync(
        DesktopConfig cfg,
        bool typing,
        int oscPort,
        string? targetDeviceId,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["typing"] = typing,
            ["oscPort"] = Batch1ImageProcessor.NormalizeOscPort(oscPort, Batch1ImageProcessor.DefaultOscSendPort)
        };
        if (!string.IsNullOrWhiteSpace(targetDeviceId))
        {
            body["targetDeviceId"] = targetDeviceId.Trim();
        }
        await CloudRequestAsync(cfg, HttpMethod.Post, "/api/chat/typing", body, ct).ConfigureAwait(false);
    }

    public async Task<OscChatMessageItem?> PatchCloudChatMessageTranslationAsync(
        DesktopConfig cfg,
        string msgId,
        string translatedText,
        string targetLang,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(msgId)) return null;
        string path = "/api/chat/messages/" + Uri.EscapeDataString(msgId.Trim());
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Patch, path, new
        {
            translatedText,
            targetLang
        }, ct).ConfigureAwait(false);
        return data?["message"] is JObject mo ? ParseOscChatMessage(mo) : null;
    }

    public async Task<(bool Ok, string Error)> DeleteCloudChatMessageAsync(
        DesktopConfig cfg,
        string? msgId = null,
        CancellationToken ct = default)
    {
        try
        {
            string path = string.IsNullOrWhiteSpace(msgId)
                ? "/api/chat/messages"
                : "/api/chat/messages?id=" + Uri.EscapeDataString(msgId.Trim());
            await CloudRequestAsync(cfg, HttpMethod.Delete, path, ct: ct).ConfigureAwait(false);
            return (true, string.Empty);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (CloudApiException apiEx)
        {
            return (false, apiEx.Message);
        }
        catch (Exception ex)
        {
            return (false, TranslateNetworkException(ex));
        }
    }

    public async Task<CloudTranslationApiConfigDto?> FetchCloudTranslationApiConfigAsync(
        DesktopConfig cfg,
        CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=core", ct: ct).ConfigureAwait(false);
        if (data?["configs"] is not JObject configs) return null;

        static JToken? LookupConfigToken(JObject o, string rawKey)
        {
            string canonical = "config:" + rawKey.ToLowerInvariant();
            if (o.TryGetValue(canonical, StringComparison.OrdinalIgnoreCase, out JToken? v1) && v1 != null && v1.Type != JTokenType.Null)
                return v1;
            if (o.TryGetValue(rawKey, StringComparison.OrdinalIgnoreCase, out JToken? v2) && v2 != null && v2.Type != JTokenType.Null)
                return v2;
            return null;
        }

        static string GetStr(JObject o, string key, string fallback = "")
        {
            JToken? tok = LookupConfigToken(o, key);
            if (tok == null || tok.Type == JTokenType.Null) return fallback;
            string s = tok.Value<string>() ?? string.Empty;
            if (s == "undefined") return fallback;
            // Web configRepository stores raw strings or JSON-encoded strings in vrcx_config
            if (s.Length >= 2 && s.StartsWith('"') && s.EndsWith('"'))
            {
                try { return JsonConvert.DeserializeObject<string>(s) ?? s; } catch { /* keep raw */ }
            }
            return s;
        }

        static bool GetBool(JObject o, string key, bool fallback = false)
        {
            JToken? tok = LookupConfigToken(o, key);
            if (tok == null || tok.Type == JTokenType.Null) return fallback;
            if (tok.Type == JTokenType.Boolean) return tok.Value<bool>();
            string s = (tok.Value<string>() ?? string.Empty).Trim().Trim('"');
            if (bool.TryParse(s, out bool b)) return b;
            if (s == "1") return true;
            if (s == "0") return false;
            return fallback;
        }

        string apiType = GetStr(configs, "VRCX_translationAPIType", "cloudflare");
        if (string.IsNullOrWhiteSpace(apiType)) apiType = "cloudflare";
        string apiKey = GetStr(configs, "VRCX_translationAPIKey");
        string googleKey = GetStr(configs, "VRCX_translationGoogleApiKey");
        if (string.IsNullOrEmpty(googleKey) && string.Equals(apiType, "google", StringComparison.OrdinalIgnoreCase))
        {
            googleKey = apiKey;
        }
        string legacyModel = GetStr(configs, "VRCX_translationAPIModel");
        string cfModel = GetStr(configs, "VRCX_translationCloudflareModel");
        if (string.IsNullOrWhiteSpace(cfModel))
        {
            cfModel = legacyModel.StartsWith('@') ? legacyModel : Batch1ImageProcessor.DefaultCloudflareAiModel;
        }
        string endpoint = GetStr(configs, "VRCX_translationAPIEndpoint");
        if (string.IsNullOrWhiteSpace(endpoint)) endpoint = Batch1ImageProcessor.DefaultOpenAiEndpoint;
        string bioLang = GetStr(configs, "VRCX_bioLanguage", "zh-CN");
        if (string.IsNullOrWhiteSpace(bioLang)) bioLang = "zh-CN";

        return new CloudTranslationApiConfigDto
        {
            BioLanguage = bioLang,
            TranslationApiEnabled = GetBool(configs, "VRCX_translationAPI", fallback: true),
            TranslationApiType = apiType.Trim().ToLowerInvariant(),
            TranslationApiKey = apiKey,
            TranslationGoogleApiKey = googleKey,
            TranslationApiEndpoint = endpoint,
            TranslationApiModel = string.IsNullOrWhiteSpace(legacyModel) ? "gpt-4o-mini" : legacyModel,
            TranslationApiPrompt = GetStr(configs, "VRCX_translationAPIPrompt"),
            TranslationCloudflareModel = cfModel,
            TranslationCloudflarePrompt = GetStr(configs, "VRCX_translationCloudflarePrompt")
        };
    }

    public async Task SaveCloudTranslationApiConfigAsync(
        DesktopConfig cfg,
        CloudTranslationApiConfigDto apiCfg,
        CancellationToken ct = default)
    {
        // 1:1 Web `TranslationApiDialog.vue:361-403` + `src/services/config.js:transformKey` (`config:<lowercased>`):
        // Strictly isolate per-provider keys so saving one engine NEVER overwrites/clears other engines' saved API keys!
        string provider = string.IsNullOrWhiteSpace(apiCfg.TranslationApiType)
            ? "cloudflare"
            : apiCfg.TranslationApiType.Trim().ToLowerInvariant();
        if (provider is not ("cloudflare" or "google" or "openai"))
        {
            provider = "cloudflare";
        }

        var patch = new Dictionary<string, object>
        {
            ["config:vrcx_biolanguage"] = string.IsNullOrWhiteSpace(apiCfg.BioLanguage) ? "zh-CN" : apiCfg.BioLanguage.Trim(),
            ["config:vrcx_translationapitype"] = provider,
            ["config:vrcx_translationapi"] = apiCfg.TranslationApiEnabled ? "true" : "false"
        };

        if (provider == "cloudflare")
        {
            patch["config:vrcx_translationcloudflaremodel"] = string.IsNullOrWhiteSpace(apiCfg.TranslationCloudflareModel)
                ? Batch1ImageProcessor.DefaultCloudflareAiModel
                : apiCfg.TranslationCloudflareModel.Trim();
            patch["config:vrcx_translationcloudflareprompt"] = apiCfg.TranslationCloudflarePrompt ?? string.Empty;
        }
        else if (provider == "google")
        {
            patch["config:vrcx_translationgoogleapikey"] = apiCfg.TranslationGoogleApiKey ?? string.Empty;
        }
        else if (provider == "openai")
        {
            patch["config:vrcx_translationapiendpoint"] = string.IsNullOrWhiteSpace(apiCfg.TranslationApiEndpoint)
                ? Batch1ImageProcessor.DefaultOpenAiEndpoint
                : apiCfg.TranslationApiEndpoint.Trim();
            patch["config:vrcx_translationapikey"] = apiCfg.TranslationApiKey ?? string.Empty;
            patch["config:vrcx_translationapimodel"] = (apiCfg.TranslationApiModel ?? string.Empty).Trim();
            patch["config:vrcx_translationapiprompt"] = apiCfg.TranslationApiPrompt ?? string.Empty;
        }

        await CloudRequestAsync(cfg, HttpMethod.Put, "/api/config/bundle", new
        {
            bundleKey = "vrcx_config",
            patch
        }, ct).ConfigureAwait(false);
    }

    private static OscChatMessageItem ParseOscChatMessage(JObject o) => new()
    {
        Id = o.Value<string>("id") ?? string.Empty,
        DeviceId = o.Value<string>("deviceId") ?? o.Value<string>("device_id") ?? string.Empty,
        Direction = o.Value<string>("direction") ?? "web_to_vrc",
        SenderName = o.Value<string>("senderName") ?? string.Empty,
        SourceText = o.Value<string>("sourceText") ?? o.Value<string>("source_text") ?? string.Empty,
        TranslatedText = o.Value<string>("translatedText") ?? o.Value<string>("translated_text") ?? string.Empty,
        SentText = o.Value<string>("sentText") ?? o.Value<string>("sent_text") ?? string.Empty,
        SourceLang = o.Value<string>("sourceLang") ?? o.Value<string>("source_lang") ?? "auto",
        TargetLang = o.Value<string>("targetLang") ?? o.Value<string>("target_lang") ?? string.Empty,
        DisplayMode = Batch1ImageProcessor.NormalizeChatDisplayMode(o.Value<string>("displayMode") ?? o.Value<string>("display_mode")),
        OscPort = Batch1ImageProcessor.NormalizeOscPort(o.Value<int?>("oscPort") ?? o.Value<int?>("osc_port") ?? 9000, 9000),
        Immediate = o.Value<bool?>("immediate") ?? true,
        PlaySfx = o.Value<bool?>("playSfx") ?? o.Value<bool?>("play_sfx") ?? true,
        Status = o.Value<string>("status") ?? "synced",
        CmdId = o.Value<string>("cmdId") ?? o.Value<string>("cmd_id") ?? string.Empty,
        ErrorMessage = o.Value<string>("errorMessage") ?? o.Value<string>("error_message") ?? string.Empty,
        CreatedAt = o.Value<string>("createdAt") ?? o.Value<string>("created_at") ?? string.Empty
    };

    private static ChatAgentDeviceItem ParseChatAgentDevice(JObject o)
    {
        JObject? osc = o["osc"] as JObject;
        return new ChatAgentDeviceItem
        {
            DeviceId = o.Value<string>("deviceId") ?? o.Value<string>("device_id") ?? string.Empty,
            DeviceName = o.Value<string>("deviceName") ?? o.Value<string>("device_name") ?? "Windows PC",
            MachineName = o.Value<string>("machineName") ?? o.Value<string>("machine_name") ?? string.Empty,
            Online = o.Value<bool?>("online") ?? false,
            RealtimeConnected = o.Value<bool?>("realtimeConnected") ?? false,
            VrcRunning = o.Value<bool?>("vrcRunning") ?? false,
            LastSeenAt = o.Value<string>("lastSeenAt") ?? o.Value<string>("last_seen_at") ?? string.Empty,
            Osc = new ChatAgentOscState
            {
                Enabled = osc?.Value<bool?>("enabled") ?? true,
                SendPort = Batch1ImageProcessor.NormalizeOscPort(osc?.Value<int?>("sendPort") ?? 9000, 9000),
                ListenEnabled = osc?.Value<bool?>("listenEnabled") ?? false,
                ListenPort = Batch1ImageProcessor.NormalizeOscPort(osc?.Value<int?>("listenPort") ?? 9002, 9002),
                ForwardToVrchat = osc?.Value<bool?>("forwardToVrchat") ?? true,
                ListenError = osc?.Value<string>("listenError") ?? string.Empty
            }
        };
    }

    private static ChatTranslatorCloudConfigDto? ParseChatTranslatorCloudConfig(JObject? o)
    {
        if (o == null) return null;
        return new ChatTranslatorCloudConfigDto
        {
            OscEnabled = o.Value<bool?>("oscEnabled") ?? true,
            OscSendPort = Batch1ImageProcessor.NormalizeOscPort(o.Value<int?>("oscSendPort") ?? 9000, 9000),
            OscListenEnabled = o.Value<bool?>("oscListenEnabled") ?? false,
            OscListenPort = Batch1ImageProcessor.NormalizeOscPort(o.Value<int?>("oscListenPort") ?? 9002, 9002),
            OscForwardToVrchat = o.Value<bool?>("oscForwardToVrchat") ?? true,
            TranslateEnabled = o.Value<bool?>("translateEnabled") ?? false,
            SourceLang = o.Value<string>("sourceLang") ?? "auto",
            TargetLang = o.Value<string>("targetLang") ?? "en",
            DisplayMode = Batch1ImageProcessor.NormalizeChatDisplayMode(o.Value<string>("displayMode")),
            Immediate = o.Value<bool?>("immediate") ?? true,
            PlaySfx = o.Value<bool?>("playSfx") ?? true,
            SyncTyping = o.Value<bool?>("syncTyping") ?? false,
            AutoTranslateDesktop = o.Value<bool?>("autoTranslateDesktop") ?? false,
            TargetDeviceId = o.Value<string>("targetDeviceId") ?? string.Empty
        };
    }

    private static WorkersAiDailyQuotaDto? ParseWorkersAiQuota(JObject? o)
    {
        if (o == null) return null;
        double dailyFree = Math.Max(1, o.Value<double?>("dailyFreeNeurons") ?? 10_000);
        bool exhausted = o.Value<bool?>("exhausted") ?? false;
        double used = exhausted ? dailyFree : Math.Max(0, o.Value<double?>("usedNeurons") ?? 0);
        double remaining = exhausted ? 0 : Math.Max(0, o.Value<double?>("remainingNeurons") ?? (dailyFree - used));
        double pct = exhausted ? 0 : Math.Clamp(o.Value<double?>("remainingPercent") ?? Math.Round(remaining / dailyFree * 1000.0) / 10.0, 0, 100);
        return new WorkersAiDailyQuotaDto
        {
            UtcDate = o.Value<string>("utcDate") ?? string.Empty,
            ResetAtUtc = o.Value<string>("resetAtUtc") ?? string.Empty,
            AiBound = o.Value<bool?>("aiBound") ?? true,
            DailyFreeNeurons = dailyFree,
            UsedNeurons = Math.Round(used * 10.0) / 10.0,
            RemainingNeurons = Math.Round(remaining * 10.0) / 10.0,
            RemainingPercent = pct,
            RequestsToday = Math.Max(0, o.Value<int?>("requestsToday") ?? 0),
            CachedHitsToday = Math.Max(0, o.Value<int?>("cachedHitsToday") ?? 0),
            Exhausted = exhausted
        };
    }

    public async Task<(List<CloudDeviceItem> Devices, List<CloudDbQuotaItem> Quotas)> FetchCloudHubStatusAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var devices = new List<CloudDeviceItem>();
        var quotas = new List<CloudDbQuotaItem>();
        try
        {
            JToken? devData = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/agent/devices", ct: ct).ConfigureAwait(false);
            JArray? arr = devData is JArray a ? a : devData?["devices"] as JArray;
            if (arr != null)
            {
                foreach (JToken t in arr)
                {
                    if (t is not JObject o) continue;
                    string lastSeen = o.Value<string>("last_seen_at") ?? o.Value<string>("lastSeenAt") ?? string.Empty;
                    bool online = DateTimeOffset.TryParse(lastSeen, out DateTimeOffset dto) &&
                                  (DateTimeOffset.UtcNow - dto) < TimeSpan.FromMinutes(6);
                    devices.Add(new CloudDeviceItem
                    {
                        DeviceId = o.Value<string>("device_id") ?? o.Value<string>("deviceId") ?? string.Empty,
                        DeviceName = o.Value<string>("device_name") ?? o.Value<string>("deviceName") ?? "Windows PC",
                        LastSeenAt = lastSeen,
                        IsOnline = online
                    });
                }
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch { /* ignore */ }

        try
        {
            JToken? qData = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/admin/quota", ct: ct).ConfigureAwait(false);
            if (qData?["databases"] is JObject dbs)
            {
                foreach (JProperty prop in dbs.Properties())
                {
                    long bytes = prop.Value["sizeBytes"]?.Value<long?>() ?? prop.Value["bytes"]?.Value<long?>() ?? 0;
                    double pct = Math.Clamp(bytes / (500.0 * 1024 * 1024) * 100.0, 0, 100);
                    quotas.Add(new CloudDbQuotaItem
                    {
                        Name = prop.Name.ToUpperInvariant(),
                        SizeBytes = bytes,
                        UsagePercent = pct
                    });
                }
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch { /* ignore */ }

        return (devices, quotas);
    }

    // --- Parsing Helpers ---
    private static void PopulateFromInlineOrChunks(RssSnapshotBundle bundle, JObject inlineObj, string? kind)
    {
        if (inlineObj["onlineFriends"] is JArray fArr)
        {
            foreach (JToken t in fArr)
            {
                if (t is JObject o) bundle.Friends.Add(ParseFriendObject(o));
            }
        }
        if (inlineObj["recentFeeds"] is JArray feedArr)
        {
            foreach (JToken t in feedArr)
            {
                if (t is JObject o) bundle.Feed.Add(ParseFeedRow(o));
            }
        }
        if (inlineObj["notificationsV1"] is JArray n1)
        {
            foreach (JToken t in n1)
            {
                if (t is JObject o) bundle.Notifications.Add(ParseNotificationRow(o));
            }
        }
        if (inlineObj["notificationsV2"] is JArray n2)
        {
            foreach (JToken t in n2)
            {
                if (t is JObject o) bundle.Notifications.Add(ParseNotificationRow(o));
            }
        }
        if (inlineObj["presence"] is JObject pres)
        {
            bundle.TotalUptimeSeconds = pres["statsCounters"]?["cloud_total_uptime_seconds"]?.Value<long?>() ?? 0;
        }
    }

    private static void MergeRssChunk(RssSnapshotBundle bundle, string kind, JObject chunkObj)
    {
        JArray? items = chunkObj["items"] as JArray;
        switch (kind)
        {
            case "friends":
                if (items != null)
                {
                    foreach (JToken t in items)
                    {
                        if (t is JObject o) bundle.Friends.Add(ParseFriendObject(o));
                    }
                }
                break;
            case "feeds":
                if (items != null)
                {
                    foreach (JToken t in items)
                    {
                        if (t is JObject o) bundle.Feed.Add(ParseFeedRow(o));
                    }
                }
                break;
            case "notifications":
                var seenNotifIds = new HashSet<string>(bundle.Notifications.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
                void AppendNotifs(JArray? arr)
                {
                    if (arr == null) return;
                    foreach (JToken t in arr)
                    {
                        if (t is not JObject o) continue;
                        NotificationRowItem row = ParseNotificationRow(o);
                        if (string.IsNullOrEmpty(row.Id) || seenNotifIds.Add(row.Id))
                        {
                            bundle.Notifications.Add(row);
                        }
                    }
                }
                AppendNotifs(items);
                AppendNotifs(chunkObj["notificationsV1"] as JArray);
                AppendNotifs(chunkObj["notificationsV2"] as JArray);
                break;
            case "presence":
                bundle.TotalUptimeSeconds = chunkObj["statsCounters"]?["cloud_total_uptime_seconds"]?.Value<long?>() ?? bundle.TotalUptimeSeconds;
                break;
        }
    }

    public static FriendItem ParseFriendObject(JObject o)
    {
        string[] tags = o["tags"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray() ?? Array.Empty<string>();
        var (rank, color) = FriendItem.ResolveTrustFromTags(tags);
        string langs = string.Join(", ", tags
            .Where(t => t.StartsWith("language_", StringComparison.OrdinalIgnoreCase))
            .Select(t => t["language_".Length..].ToUpperInvariant())
            .Take(3));
        string loc = o.Value<string>("location") ?? "offline";
        string travelingTo = o.Value<string>("travelingToLocation") ?? o.Value<string>("traveling_to_location") ?? string.Empty;
        string worldId = loc.StartsWith("wrld_", StringComparison.Ordinal)
            ? loc.Split(':')[0]
            : (string.Equals(loc, "traveling", StringComparison.OrdinalIgnoreCase) && travelingTo.StartsWith("wrld_", StringComparison.Ordinal)
                ? travelingTo.Split(':')[0]
                : string.Empty);

        string iconUrl = o.Value<string>("iconUrl") ?? string.Empty;
        string userIcon = o.Value<string>("userIcon") ?? string.Empty;
        string ppoThumb = o.Value<string>("profilePicOverrideThumbnail") ?? string.Empty;
        string ppo = o.Value<string>("profilePicOverride") ?? string.Empty;
        string avatarThumb = o.Value<string>("currentAvatarThumbnailImageUrl") ?? string.Empty;
        string avatarImage = o.Value<string>("currentAvatarImageUrl") ?? string.Empty;

        string thumbUrl = VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(userIcon, ppoThumb, ppo, avatarThumb, avatarImage, 128, iconUrl);
        string fullUrl = VrchatImageUrlHelper.ResolveUserImageFullUrl(userIcon, ppo, avatarImage, avatarThumb, iconUrl);

        var bioLinks = o["bioLinks"]?.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
                       ?? new List<string>();

        return new FriendItem
        {
            UserId = o.Value<string>("id") ?? o.Value<string>("userId") ?? string.Empty,
            DisplayName = o.Value<string>("displayName") ?? o.Value<string>("username") ?? "Unknown",
            State = o.Value<string>("state") ?? string.Empty,
            Status = o.Value<string>("status") ?? "offline",
            StatusDescription = o.Value<string>("statusDescription") ?? string.Empty,
            Location = loc,
            TravelingToLocation = travelingTo,
            WorldId = worldId,
            WorldName = o.Value<string>("worldName") ?? string.Empty,
            Platform = o.Value<string>("platform") ?? string.Empty,
            LastPlatform = o.Value<string>("last_platform") ?? string.Empty,
            Bio = o.Value<string>("bio") ?? string.Empty,
            Note = o.Value<string>("note") ?? string.Empty,
            Pronouns = o.Value<string>("pronouns") ?? string.Empty,
            DeveloperType = o.Value<string>("developerType") ?? string.Empty,
            AgeVerified = o.Value<bool?>("ageVerified") ?? false,
            IsVrcPlus = tags.Any(t => string.Equals(t, "system_supporter", StringComparison.OrdinalIgnoreCase)),
            TrustRank = rank,
            TrustColorHex = color,
            UserIconUrl = !string.IsNullOrWhiteSpace(iconUrl) ? iconUrl : userIcon,
            ProfilePicOverrideUrl = ppo,
            CurrentAvatarImageUrl = avatarImage,
            AvatarThumbnailUrl = thumbUrl,
            FullAvatarImageUrl = fullUrl,
            BannerUrl = o.Value<string>("bannerUrl") ?? string.Empty,
            BannerColor = o.Value<string>("bannerColor") ?? string.Empty,
            LastLogin = o.Value<string>("last_login") ?? string.Empty,
            LastActivity = o.Value<string>("last_activity") ?? string.Empty,
            DateJoined = o.Value<string>("date_joined") ?? string.Empty,
            OnlineForMs = o.Value<long?>("$online_for") ?? 0,
            LocationAtMs = o.Value<long?>("$location_at") ?? 0,
            LanguagesLabel = langs,
            BioLinks = bioLinks,
            Tags = tags.ToList()
        };
    }

    private static CurrentUserProfile? ParseCurrentUser(JObject? o)
    {
        if (o == null) return null;
        string userId = (o.Value<string>("id") ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var tagList = o["tags"]?.Values<string>()
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToList() ?? new List<string>();
        var (rank, color) = FriendItem.ResolveTrustFromTags(tagList);
        bool isVrcPlus = o.Value<bool?>("isSupporter") == true ||
                         tagList.Any(t => string.Equals(t, "system_supporter", StringComparison.OrdinalIgnoreCase));
        string iconUrl = o.Value<string>("iconUrl") ?? string.Empty;
        string userIcon = o.Value<string>("userIcon") ?? string.Empty;
        string ppo = o.Value<string>("profilePicOverride") ?? string.Empty;
        string avatarThumb = o.Value<string>("currentAvatarThumbnailImageUrl") ?? string.Empty;
        string avatarImage = o.Value<string>("currentAvatarImageUrl") ?? string.Empty;
        string thumb = VrchatImageUrlHelper.ResolveUserAvatarThumbUrl(
            userIcon,
            o.Value<string>("profilePicOverrideThumbnail"),
            ppo,
            avatarThumb,
            avatarImage,
            128,
            iconUrl);
        string fullUrl = VrchatImageUrlHelper.ResolveUserImageFullUrl(userIcon, ppo, avatarImage, avatarThumb, iconUrl);
        string langs = string.Join(", ", tagList
            .Where(t => t.StartsWith("language_", StringComparison.OrdinalIgnoreCase))
            .Select(t => t["language_".Length..].ToUpperInvariant())
            .Take(3));
        var bioLinks = o["bioLinks"]?.Values<string>()
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .ToList() ?? new List<string>();
        string presenceWorld = o["presence"]?["world"]?.Value<string>() ?? string.Empty;
        string presenceInst = o["presence"]?["instance"]?.Value<string>() ?? string.Empty;
        string presenceLoc = !string.IsNullOrWhiteSpace(presenceWorld) && presenceWorld.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase)
            ? (!string.IsNullOrWhiteSpace(presenceInst) ? $"{presenceWorld}:{presenceInst}" : presenceWorld)
            : string.Empty;
        string rawLoc = o.Value<string>("location") ?? string.Empty;
        string effectiveLoc = !string.IsNullOrWhiteSpace(presenceLoc) ? presenceLoc : rawLoc;
        string platform = !string.IsNullOrWhiteSpace(o["presence"]?["platform"]?.Value<string>())
            ? o["presence"]!["platform"]!.Value<string>()!
            : (o.Value<string>("platform") ?? string.Empty);
        bool ageVerified = o.Value<bool?>("ageVerified") == true ||
                           string.Equals(o.Value<string>("ageVerificationStatus"), "18+", StringComparison.OrdinalIgnoreCase);

        return new CurrentUserProfile
        {
            UserId = userId,
            DisplayName = o.Value<string>("displayName") ?? string.Empty,
            Username = o.Value<string>("username") ?? string.Empty,
            Status = o.Value<string>("status") ?? "active",
            StatusDescription = o.Value<string>("statusDescription") ?? string.Empty,
            Bio = o.Value<string>("bio") ?? string.Empty,
            CurrentAvatarId = o.Value<string>("currentAvatar") ?? string.Empty,
            AvatarThumbnailUrl = thumb,
            FullAvatarImageUrl = fullUrl,
            Location = effectiveLoc,
            HomeLocation = o.Value<string>("homeLocation") ?? string.Empty,
            Platform = platform,
            LastPlatform = o.Value<string>("last_platform") ?? string.Empty,
            LanguagesLabel = langs,
            BioLinks = bioLinks,
            AgeVerified = ageVerified,
            HasSharedConnectionsOptOut = o.Value<bool?>("hasSharedConnectionsOptOut") ?? false,
            Note = o.Value<string>("note") ?? string.Empty,
            IsVrcPlusSupporter = isVrcPlus,
            TrustRank = rank,
            TrustColorHex = color,
            OnlineFriendIds = ParseStringSet(o["onlineFriends"]),
            ActiveFriendIds = ParseStringSet(o["activeFriends"]),
            OfflineFriendIds = ParseStringSet(o["offlineFriends"])
        };
    }

    private static HashSet<string> ParseStringSet(JToken? token)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (token is JArray arr)
        {
            foreach (JToken t in arr)
            {
                string s = t.ToString().Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    set.Add(s);
                }
            }
        }
        return set;
    }

    private static FeedEntryItem ParseFeedRow(JObject o)
    {
        static List<string> ParseLinks(JToken? tok)
        {
            var result = new List<string>();
            if (tok is JArray arr)
            {
                foreach (JToken item in arr)
                {
                    string? s = item.Type == JTokenType.String ? item.Value<string>() : null;
                    if (!string.IsNullOrWhiteSpace(s)) result.Add(s!.Trim());
                }
            }
            else if (tok?.Type == JTokenType.String)
            {
                string raw = tok.Value<string>() ?? string.Empty;
                if (raw.TrimStart().StartsWith('['))
                {
                    JArray? parsed = TryParseArrayNoDateMutation(raw);
                    if (parsed != null)
                    {
                        foreach (JToken item in parsed)
                        {
                            string? s = item.Type == JTokenType.String ? item.Value<string>() : null;
                            if (!string.IsNullOrWhiteSpace(s)) result.Add(s!.Trim());
                        }
                    }
                }
            }
            return result;
        }

        string type = o.Value<string>("type") ?? string.Empty;
        string worldName = o.Value<string>("worldName") ?? o.Value<string>("world_name") ?? string.Empty;
        string previousWorldName = o.Value<string>("previousWorldName") ?? o.Value<string>("previous_world_name") ?? string.Empty;
        string location = o.Value<string>("location") ?? string.Empty;
        string previousLocation = o.Value<string>("previousLocation") ?? o.Value<string>("previous_location") ?? string.Empty;
        string groupName = o.Value<string>("groupName") ?? o.Value<string>("group_name") ?? string.Empty;
        string status = o.Value<string>("status") ?? string.Empty;
        string previousStatus = o.Value<string>("previousStatus") ?? o.Value<string>("previous_status") ?? string.Empty;
        string statusDesc = o.Value<string>("statusDescription") ?? o.Value<string>("status_description") ?? string.Empty;
        string prevStatusDesc = o.Value<string>("previousStatusDescription") ?? o.Value<string>("previous_status_description") ?? string.Empty;
        string avatarName = o.Value<string>("avatarName") ?? o.Value<string>("avatar_name") ?? string.Empty;
        string prevAvatarName = o.Value<string>("previousAvatarName") ?? o.Value<string>("previous_avatar_name") ?? string.Empty;
        string bio = o.Value<string>("bio") ?? string.Empty;
        string prevBio = o.Value<string>("previousBio") ?? o.Value<string>("previous_bio") ?? string.Empty;
        long durationMs = o.Value<long?>("time") ?? 0;

        string detail = type switch
        {
            "GPS" => !string.IsNullOrWhiteSpace(worldName) ? worldName : location,
            "Status" => !string.IsNullOrWhiteSpace(statusDesc) ? statusDesc : status,
            "Bio" => bio,
            "Avatar" => avatarName,
            _ => !string.IsNullOrWhiteSpace(worldName) ? worldName : location
        };
        return new FeedEntryItem
        {
            Id = o.Value<long?>("rowId") ?? o.Value<long?>("id") ?? 0,
            CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
            Type = type,
            UserId = o.Value<string>("userId") ?? o.Value<string>("user_id") ?? string.Empty,
            DisplayName = o.Value<string>("displayName") ?? o.Value<string>("display_name") ?? string.Empty,
            Location = location,
            PreviousLocation = previousLocation,
            WorldName = worldName,
            PreviousWorldName = previousWorldName,
            GroupName = groupName,
            DurationMs = Math.Max(0, durationMs),
            Status = status,
            PreviousStatus = previousStatus,
            StatusDescription = statusDesc,
            PreviousStatusDescription = prevStatusDesc,
            AvatarName = avatarName,
            PreviousAvatarName = prevAvatarName,
            CurrentAvatarImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
                o.Value<string>("currentAvatarImageUrl") ?? o.Value<string>("current_avatar_image_url"), 256),
            CurrentAvatarThumbnailImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
                o.Value<string>("currentAvatarThumbnailImageUrl") ?? o.Value<string>("current_avatar_thumbnail_image_url") ?? o.Value<string>("currentAvatarImageUrl"), 128),
            PreviousCurrentAvatarImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
                o.Value<string>("previousCurrentAvatarImageUrl") ?? o.Value<string>("previous_current_avatar_image_url"), 256),
            PreviousCurrentAvatarThumbnailImageUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(
                o.Value<string>("previousCurrentAvatarThumbnailImageUrl") ?? o.Value<string>("previous_current_avatar_thumbnail_image_url") ?? o.Value<string>("previousCurrentAvatarImageUrl"), 128),
            Bio = bio,
            PreviousBio = prevBio,
            BioLinks = ParseLinks(o["bioLinks"] ?? o["bio_links"]),
            PreviousBioLinks = ParseLinks(o["previousBioLinks"] ?? o["previous_bio_links"]),
            Detail = detail
        };
    }

    private static NotificationRowItem ParseNotificationRow(JObject o)
    {
        JObject? detObj = o["details"] as JObject;
        string img = o.Value<string>("imageUrl") ?? detObj?.Value<string>("imageUrl") ?? detObj?.Value<string>("worldImageUrl") ?? string.Empty;
        string grpName = o.Value<string>("groupName") ?? detObj?.Value<string>("groupName") ?? string.Empty;
        return new NotificationRowItem
        {
            Id = o.Value<string>("id") ?? string.Empty,
            Version = o.Value<int?>("version") ?? 1,
            CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
            Type = o.Value<string>("type") ?? string.Empty,
            SenderUserId = o.Value<string>("senderUserId") ?? o.Value<string>("sender_user_id") ?? string.Empty,
            SenderUsername = o.Value<string>("senderUsername") ?? o.Value<string>("sender_username") ?? o.Value<string>("title") ?? string.Empty,
            GroupName = grpName,
            ImageUrl = img,
            Message = o.Value<string>("message") ?? string.Empty,
            Detail = o.Value<string>("details") is string ds ? ds : (o["details"]?.ToString(Formatting.None) ?? string.Empty)
        };
    }

    private static string ExtractVrcErrorMessage(string data, int status)
    {
        JObject? obj = TryParseJsonNoDateMutation(data);
        string? errMsg = obj?["error"]?["message"]?.Value<string>();
        return !string.IsNullOrWhiteSpace(errMsg) ? $"{errMsg} (HTTP {status})" : $"VRChat API error (HTTP {status})";
    }

    private static JObject? TryParseJsonNoDateMutation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var sr = new StringReader(text);
            using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
            return JToken.Load(jr) as JObject;
        }
        catch { return null; }
    }

    private static JArray? TryParseArrayNoDateMutation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var sr = new StringReader(text);
            using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
            return JToken.Load(jr) as JArray;
        }
        catch { return null; }
    }

    // --- Full 25-Tool Web Parity APIs (AvatarSearch, Groups, Store, Purchases, InviteMessages, Reports, InfoPush) ---

    public async Task<List<PublicAvatarSearchCard>> SearchPublicAvatarsAsync(
        DesktopConfig cfg,
        string query,
        string searchType = "all",
        string platform = "all",
        int page = 0,
        CancellationToken ct = default)
    {
        var list = new List<PublicAvatarSearchCard>();
        string q = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q)) return list;

        // Direct avatar ID lookup via official VRChat API
        if (q.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase))
        {
            var (code, data, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/avatars/{Uri.EscapeDataString(q)}", "GET", ct: ct).ConfigureAwait(false);
            if (code == 200)
            {
                JObject? o = TryParseJsonNoDateMutation(data);
                if (o != null && !string.IsNullOrWhiteSpace(o.Value<string>("id")))
                {
                    list.Add(new PublicAvatarSearchCard
                    {
                        Id = o.Value<string>("id") ?? string.Empty,
                        Name = o.Value<string>("name") ?? string.Empty,
                        AuthorName = o.Value<string>("authorName") ?? string.Empty,
                        Description = o.Value<string>("description") ?? string.Empty,
                        ReleaseStatus = o.Value<string>("releaseStatus") ?? "public",
                        PlatformText = "PC / Android",
                        ThumbnailUrl = o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl") ?? string.Empty
                    });
                }
            }
            return list;
        }

        // Public avatar index via avtrDB v2 (1:1 Web src/ipc-web/publicAvatarSearch.js: always query= + client filter)
        string qClean = q.Trim();
        string platParam = platform is "pc" or "android" or "ios" ? $"&platform={platform}" : string.Empty;
        string url = $"https://api.avtrdb.com/v2/avatar/search?query={Uri.EscapeDataString(qClean)}{platParam}&page={Math.Max(0, page)}&page_size=36";
        var (status, raw, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
        if (status < 200 || status >= 300) return list;
        JObject? root = TryParseJsonNoDateMutation(raw);
        JArray? arr = root?["avatars"] as JArray ?? TryParseArrayNoDateMutation(raw);
        if (arr == null) return list;

        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            string id = o.Value<string>("vrc_id") ?? o.Value<string>("id") ?? string.Empty;
            if (!id.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase)) continue;
            string authorId = o["author"]?["vrc_id"]?.Value<string>()
                              ?? o["author"]?["id"]?.Value<string>()
                              ?? o.Value<string>("author_id")
                              ?? o.Value<string>("authorId")
                              ?? string.Empty;
            string authorName = o["author"]?["name"]?.Value<string>()
                                ?? o.Value<string>("author_name")
                                ?? o.Value<string>("authorName")
                                ?? "-";

            if (string.Equals(searchType, "authorId", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(authorId, qClean, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (string.Equals(searchType, "author", StringComparison.OrdinalIgnoreCase) &&
                !authorName.Contains(qClean, StringComparison.OrdinalIgnoreCase) &&
                !authorId.Equals(qClean, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var platforms = new List<string>();
            if (o["platforms"] is JArray pa)
            {
                foreach (JToken p in pa) platforms.Add(p.ToString().ToUpperInvariant());
            }
            string rawImg = o.Value<string>("image_url") ?? o.Value<string>("thumbnailImageUrl") ?? o.Value<string>("imageUrl") ?? string.Empty;
            list.Add(new PublicAvatarSearchCard
            {
                Id = id,
                Name = o.Value<string>("name") ?? id,
                AuthorId = authorId,
                AuthorName = authorName,
                Description = o.Value<string>("description") ?? string.Empty,
                PlatformText = platforms.Count > 0 ? string.Join(" · ", platforms) : "PC",
                ReleaseStatus = "public",
                ThumbnailUrl = VrchatImageUrlHelper.ConvertFileUrlToImageUrl(rawImg, 256)
            });
        }
        return list;
    }

    public async Task<List<GroupCalendarEventItem>> FetchGroupCalendarAsync(DesktopConfig cfg, bool featuredOnly = false, CancellationToken ct = default)
    {
        var list = new List<GroupCalendarEventItem>();
        string endpoint = featuredOnly
            ? "https://api.vrchat.cloud/api/1/calendar/featured?n=60"
            : "https://api.vrchat.cloud/api/1/calendar?n=60";
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, endpoint, "GET", ct: ct).ConfigureAwait(false);
        if (code != 200) return list;

        JToken? root = TryParseJsonNoDateMutation(data) ?? (JToken?)TryParseArrayNoDateMutation(data);
        JArray? rows = root is JArray a ? a : root?["results"] as JArray ?? root?["events"] as JArray;
        if (rows == null) return list;

        foreach (JToken t in rows)
        {
            if (t is not JObject o) continue;
            list.Add(new GroupCalendarEventItem
            {
                EventId = o.Value<string>("id") ?? string.Empty,
                GroupId = o.Value<string>("ownerId") ?? o.Value<string>("groupId") ?? string.Empty,
                Title = o.Value<string>("title") ?? "Group Event",
                Description = o.Value<string>("description") ?? string.Empty,
                Category = o.Value<string>("category") ?? "event",
                StartsAt = o.Value<string>("startsAt") ?? string.Empty,
                EndsAt = o.Value<string>("endsAt") ?? string.Empty,
                AccessType = o.Value<string>("accessType") ?? "group"
            });
        }
        return list;
    }

    public async Task<List<GroupStatusRowItem>> FetchMyGroupsByStatusAsync(DesktopConfig cfg, string userId, string membershipStatus, CancellationToken ct = default)
    {
        var list = new List<GroupStatusRowItem>();
        if (string.IsNullOrWhiteSpace(userId)) return list;
        string url = $"https://api.vrchat.cloud/api/1/users/{Uri.EscapeDataString(userId)}/groups/{Uri.EscapeDataString(membershipStatus)}";
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
        if (code != 200) return list;
        JArray? arr = TryParseArrayNoDateMutation(data);
        if (arr == null) return list;

        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            list.Add(new GroupStatusRowItem
            {
                GroupId = o.Value<string>("id") ?? string.Empty,
                Name = o.Value<string>("name") ?? string.Empty,
                ShortCode = o.Value<string>("shortCode") ?? string.Empty,
                MemberCount = o.Value<int?>("memberCount") ?? 0,
                Description = o.Value<string>("description") ?? string.Empty,
                MembershipStatus = membershipStatus
            });
        }
        return list;
    }

    public async Task<bool> UnblockOrDeclineGroupAsync(DesktopConfig cfg, string groupId, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(userId)) return false;
        string url = $"https://api.vrchat.cloud/api/1/groups/{Uri.EscapeDataString(groupId)}/members/{Uri.EscapeDataString(userId)}";
        var (code, _, _) = await ExecuteVrchatApiAsync(cfg, url, "DELETE", ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<bool> JoinGroupAsync(DesktopConfig cfg, string groupId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return false;
        string url = $"https://api.vrchat.cloud/api/1/groups/{Uri.EscapeDataString(groupId)}/join";
        var (code, _, _) = await ExecuteVrchatApiAsync(cfg, url, "POST", new { }, ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<(int Credits, List<StoreListingItem> Listings)> FetchVrchatStoreAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        int credits = 0;
        var list = new List<StoreListingItem>();
        if (!string.IsNullOrWhiteSpace(userId))
        {
            var (balCode, balData, _) = await ExecuteVrchatApiAsync(cfg, $"https://api.vrchat.cloud/api/1/user/{Uri.EscapeDataString(userId)}/economy/balance", "GET", ct: ct).ConfigureAwait(false);
            if (balCode == 200)
            {
                JObject? balObj = TryParseJsonNoDateMutation(balData);
                credits = balObj?.Value<int?>("balance") ?? 0;
            }
        }

        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/economy/store/shelves?storeId=sto_e63726c2-a791-48f3-863c-8f4e2269923d", "GET", ct: ct).ConfigureAwait(false);
        if (code != 200)
        {
            (code, data, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/economy/store/shelves", "GET", ct: ct).ConfigureAwait(false);
        }
        if (code != 200) return (credits, list);

        JArray? shelves = TryParseArrayNoDateMutation(data);
        if (shelves == null) return (credits, list);
        foreach (JToken st in shelves)
        {
            if (st is not JObject shelf) continue;
            string shelfTitle = shelf.Value<string>("shelfTitle") ?? shelf.Value<string>("displayName") ?? "VRChat Store";
            if (shelf["listings"] is not JArray listings) continue;
            foreach (JToken lt in listings)
            {
                if (lt is not JObject l) continue;
                list.Add(new StoreListingItem
                {
                    ListingId = l.Value<string>("id") ?? string.Empty,
                    ShelfTitle = shelfTitle,
                    DisplayName = l.Value<string>("displayName") ?? string.Empty,
                    Subtitle = l.Value<string>("subtitle") ?? string.Empty,
                    Description = l.Value<string>("description") ?? string.Empty,
                    PriceCredits = l.Value<int?>("price") ?? 0,
                    IsOwned = l.Value<bool?>("owned") == true
                });
            }
        }
        return (credits, list);
    }

    public async Task<List<PurchaseTransactionItem>> FetchPurchaseHistoryAsync(DesktopConfig cfg, string userId, CancellationToken ct = default)
    {
        var list = new List<PurchaseTransactionItem>();
        if (string.IsNullOrWhiteSpace(userId)) return list;
        string url = $"https://api.vrchat.cloud/api/1/user/{Uri.EscapeDataString(userId)}/economy/transactions?n=60&offset=0";
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
        if (code != 200) return list;
        JToken? root = TryParseJsonNoDateMutation(data) ?? (JToken?)TryParseArrayNoDateMutation(data);
        JArray? rows = root is JArray a ? a : root?["transactions"] as JArray ?? root?["data"] as JArray;
        if (rows == null) return list;

        foreach (JToken t in rows)
        {
            if (t is not JObject o) continue;
            string amount = o.Value<string>("amount") ?? o["steam"]?.Value<string>("price") ?? o.Value<string>("totalPrice") ?? "-";
            list.Add(new PurchaseTransactionItem
            {
                TransactionId = o.Value<string>("id") ?? string.Empty,
                CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
                Status = o.Value<string>("status") ?? "completed",
                ItemName = o.Value<string>("description") ?? o["agreement"]?.Value<string>("name") ?? o.Value<string>("productId") ?? "VRChat Economy Item",
                AmountText = amount
            });
        }
        return list;
    }

    public async Task<List<InviteMessageSlotItem>> FetchInviteMessagesAsync(DesktopConfig cfg, string userId, string messageType, CancellationToken ct = default)
    {
        var list = new List<InviteMessageSlotItem>();
        if (string.IsNullOrWhiteSpace(userId)) return list;
        string url = $"https://api.vrchat.cloud/api/1/message/{Uri.EscapeDataString(userId)}/{Uri.EscapeDataString(messageType)}";
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, url, "GET", ct: ct).ConfigureAwait(false);
        if (code != 200) return list;
        JArray? arr = TryParseArrayNoDateMutation(data);
        if (arr == null) return list;
        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            list.Add(new InviteMessageSlotItem
            {
                MessageType = messageType,
                Slot = o.Value<int?>("slot") ?? 0,
                Message = o.Value<string>("message") ?? string.Empty,
                CanEdit = o.Value<bool?>("canBeUpdated") ?? true,
                RemainingCooldownMinutes = o.Value<int?>("remainingCooldownMinutes") ?? 0
            });
        }
        return list;
    }

    public async Task<bool> UpdateInviteMessageAsync(DesktopConfig cfg, string userId, string messageType, int slot, string message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;
        string url = $"https://api.vrchat.cloud/api/1/message/{Uri.EscapeDataString(userId)}/{Uri.EscapeDataString(messageType)}/{slot}";
        var (code, _, _) = await ExecuteVrchatApiAsync(cfg, url, "PUT", new { message }, ct: ct).ConfigureAwait(false);
        return code >= 200 && code < 300;
    }

    public async Task<List<ModerationReportRowItem>> FetchModerationReportsAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var list = new List<ModerationReportRowItem>();
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/moderationReports?n=60&offset=0", "GET", ct: ct).ConfigureAwait(false);
        if (code != 200) return list;
        JToken? root = TryParseJsonNoDateMutation(data) ?? (JToken?)TryParseArrayNoDateMutation(data);
        JArray? rows = root is JArray a ? a : root?["results"] as JArray ?? root?["reports"] as JArray;
        if (rows == null) return list;
        foreach (JToken t in rows)
        {
            if (t is not JObject o) continue;
            list.Add(new ModerationReportRowItem
            {
                Id = o.Value<string>("id") ?? string.Empty,
                CreatedAt = o.Value<string>("created_at") ?? o.Value<string>("createdAt") ?? string.Empty,
                Category = o.Value<string>("category") ?? o.Value<string>("type") ?? "report",
                Status = o.Value<string>("status") ?? "open",
                TargetDisplayName = o.Value<string>("targetName") ?? o.Value<string>("contentId") ?? "-",
                Description = o.Value<string>("reason") ?? o.Value<string>("description") ?? string.Empty
            });
        }
        return list;
    }

    public async Task<List<InfoPushRowItem>> FetchInfoPushesAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var list = new List<InfoPushRowItem>();
        var (code, data, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/infoPush?require=true&include=all", "GET", ct: ct).ConfigureAwait(false);
        if (code != 200) return list;
        JArray? arr = TryParseArrayNoDateMutation(data);
        if (arr == null) return list;
        foreach (JToken t in arr)
        {
            if (t is not JObject o) continue;
            JObject? payload = o["data"] as JObject;
            list.Add(new InfoPushRowItem
            {
                Id = o.Value<string>("id") ?? string.Empty,
                Category = o.Value<string>("releaseStatus") ?? o["tags"]?.First?.ToString() ?? "announcement",
                Title = payload?.Value<string>("name") ?? o.Value<string>("name") ?? "VRChat Announcement",
                Description = payload?.Value<string>("description") ?? o.Value<string>("description") ?? string.Empty,
                StartDate = o.Value<string>("startDate") ?? o.Value<string>("createdAt") ?? string.Empty,
                EndDate = o.Value<string>("endDate") ?? string.Empty
            });
        }
        return list;
    }

    private async Task<RssSnapshotBundle> PullLegacyFallbackSnapshotAsync(DesktopConfig cfg, CancellationToken ct)
    {
        var bundle = new RssSnapshotBundle
        {
            Changed = true,
            SyncedAt = DateTimeOffset.UtcNow.ToString("O"),
            SyncIntervalSeconds = 60,
            WebSyncIntervalSeconds = 300
        };

        // 1. Hydrate sync intervals & total uptime from legacy /api/bootstrap?part=core & ?part=presence
        try
        {
            JToken? coreData = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=core", ct: ct).ConfigureAwait(false);
            if (coreData is JObject coreObj)
            {
                bundle.SyncIntervalSeconds = coreObj.Value<int?>("syncIntervalSeconds") ?? bundle.SyncIntervalSeconds;
                bundle.WebSyncIntervalSeconds = coreObj.Value<int?>("webSyncIntervalSeconds") ?? bundle.WebSyncIntervalSeconds;
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch { /* best-effort legacy bootstrap core */ }

        try
        {
            JToken? presData = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=presence", ct: ct).ConfigureAwait(false);
            if (presData is JObject presObj)
            {
                long? topUptime = presObj.Value<long?>("totalUptimeSeconds");
                long? counterUptime = presObj["statsCounters"]?["cloud_total_uptime_seconds"]?.Value<long?>();
                bundle.TotalUptimeSeconds = topUptime ?? counterUptime ?? bundle.TotalUptimeSeconds;
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch { /* best-effort legacy bootstrap presence */ }

        try
        {
            List<FeedEntryItem> feed = await FetchCloudFeedAsync(cfg, limit: 21, ct: ct).ConfigureAwait(false);
            bundle.Feed.AddRange(feed);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch { /* best-effort legacy feed */ }

        try
        {
            List<NotificationRowItem> notifs = await FetchCloudNotificationsAsync(cfg, limit: 60, ct: ct).ConfigureAwait(false);
            bundle.Notifications.AddRange(notifs);
        }
        catch (CloudUnauthorizedException) { throw; }
        catch { /* best-effort legacy notifications */ }

        return bundle;
    }

    private static async Task<HttpResponseMessage> SendCloudHttpAsync(
        HttpClient client,
        DesktopConfig cfg,
        HttpMethod method,
        string absoluteUrl,
        object? jsonBody,
        bool includeSyncKey,
        CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        string targetUrl = absoluteUrl;
        HttpMethod currentMethod = method;
        object? currentBody = jsonBody;
        List<string>? carriedSetCookies = null;
        for (int hop = 0; hop < 3; hop++)
        {
            using var req = BuildAuthenticatedCloudRequest(cfg, currentMethod, targetUrl, currentBody, includeSyncKey);
            HttpResponseMessage res = await client.SendAsync(req, completion, ct).ConfigureAwait(false);
            if ((int)res.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                res.Headers.Location is Uri redirectUri)
            {
                Uri current = new(targetUrl);
                Uri next = redirectUri.IsAbsoluteUri ? redirectUri : new Uri(current, redirectUri);
                bool sameHost = string.Equals(current.Host, next.Host, StringComparison.OrdinalIgnoreCase);
                bool stdHttpToHttpsUpgrade = current.Scheme == Uri.UriSchemeHttp && next.Scheme == Uri.UriSchemeHttps &&
                                             current.IsDefaultPort && next.IsDefaultPort;
                bool sameSchemeAndPort = string.Equals(current.Scheme, next.Scheme, StringComparison.OrdinalIgnoreCase) &&
                                         current.Port == next.Port;
                // Strictly preserve Bearer/Cookie ONLY across same-host HTTP(80)->HTTPS(443) or same-origin host+scheme+port redirects
                if (sameHost && (stdHttpToHttpsUpgrade || (next.Scheme == Uri.UriSchemeHttps && sameSchemeAndPort) || sameSchemeAndPort))
                {
                    if (res.Headers.TryGetValues("Set-Cookie", out var hopCookies))
                    {
                        carriedSetCookies ??= new List<string>();
                        carriedSetCookies.AddRange(hopCookies);
                    }
                    if ((int)res.StatusCode == 303 && currentMethod != HttpMethod.Get && currentMethod != HttpMethod.Head)
                    {
                        currentMethod = HttpMethod.Get;
                        currentBody = null;
                    }
                    else if (((int)res.StatusCode is 301 or 302) && !stdHttpToHttpsUpgrade &&
                             currentMethod != HttpMethod.Get && currentMethod != HttpMethod.Head)
                    {
                        currentMethod = HttpMethod.Get;
                        currentBody = null;
                    }
                    res.Dispose();
                    targetUrl = next.AbsoluteUri;
                    continue;
                }
            }
            AppendCarriedSetCookies(res, carriedSetCookies);
            return res;
        }
        using var finalReq = BuildAuthenticatedCloudRequest(cfg, currentMethod, targetUrl, currentBody, includeSyncKey);
        HttpResponseMessage finalRes = await client.SendAsync(finalReq, completion, ct).ConfigureAwait(false);
        AppendCarriedSetCookies(finalRes, carriedSetCookies);
        return finalRes;
    }

    private static void AppendCarriedSetCookies(HttpResponseMessage res, List<string>? carriedSetCookies)
    {
        if (carriedSetCookies == null || carriedSetCookies.Count == 0) return;
        foreach (string raw in carriedSetCookies)
        {
            res.Headers.TryAddWithoutValidation("Set-Cookie", raw);
        }
    }

    private static HttpRequestMessage BuildAuthenticatedCloudRequest(
        DesktopConfig cfg,
        HttpMethod method,
        string url,
        object? jsonBody,
        bool includeSyncKey)
    {
        var req = new HttpRequestMessage(method, url);
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? targetUri))
        {
            req.Headers.TryAddWithoutValidation("Origin", targetUri.GetLeftPart(UriPartial.Authority));
        }
        if (includeSyncKey && cfg.CanRunSyncKey)
        {
            HmacSigner.ApplySyncAuthHeaders(req, cfg.ToAgentConfig());
            string rawSecret = (cfg.SyncSecret ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(rawSecret))
            {
                req.Headers.TryAddWithoutValidation("X-Sync-Key", rawSecret);
            }
        }
        else
        {
            string deviceId = HmacSigner.ResolveDeviceId(cfg.ToAgentConfig());
            req.Headers.TryAddWithoutValidation("X-Device-Id", deviceId);
        }
        if (!string.IsNullOrWhiteSpace(cfg.CloudSessionCookie))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cfg.CloudSessionCookie);
        }
        if (jsonBody != null && method != HttpMethod.Get && method != HttpMethod.Head)
        {
            string json = JsonConvert.SerializeObject(jsonBody);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return req;
    }

    private static string MergeSetCookies(string existingCookieHeader, HttpResponseMessage res)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(existingCookieHeader))
        {
            foreach (string part in existingCookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    string k = part[..eq].Trim();
                    string v = part[(eq + 1)..].Trim();
                    if (!string.IsNullOrEmpty(k)) map[k] = v;
                }
            }
        }
        if (res.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (string raw in setCookies)
            {
                string[] segments = raw.Split(';');
                string kv = segments[0].Trim();
                int eq = kv.IndexOf('=');
                if (eq > 0)
                {
                    string k = kv[..eq].Trim();
                    string v = kv[(eq + 1)..].Trim();
                    if (!string.IsNullOrEmpty(k))
                    {
                        bool expired = string.IsNullOrEmpty(v);
                        for (int s = 1; s < segments.Length && !expired; s++)
                        {
                            string attr = segments[s].Trim();
                            if (attr.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase) &&
                                long.TryParse(attr["Max-Age=".Length..].Trim(), out long maxAge) &&
                                maxAge <= 0)
                            {
                                expired = true;
                            }
                            else if (attr.StartsWith("Expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                            {
                                expired = true;
                            }
                        }
                        if (expired) map.Remove(k);
                        else map[k] = v;
                    }
                }
            }
        }
        return string.Join("; ", map.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static HttpClient BuildCloudHttpClient(DesktopConfig cfg)
    {
        SocketsHttpHandler handler = ProxyHttpClientFactory.CreateHandler(cfg.ProxyEnabled, cfg.ProxyAddress, TimeSpan.FromSeconds(15));
        handler.UseCookies = false;
        handler.AllowAutoRedirect = false;
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
    }

    public void Dispose()
    {
        _vrcDirect.CloudUnauthorizedDetected -= _directUnauthorizedHandler;
        if (_injectedCloudHttp == null)
        {
            lock (_httpLock)
            {
                try { _cloudHttp.Dispose(); } catch { /* ignore */ }
            }
        }
    }
}

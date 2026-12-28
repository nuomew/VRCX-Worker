using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VRCX.Desktop.Shared;
using VRCX.SyncPlugin;

namespace VRCX.Desktop.Services;

public sealed class CloudDevicePresenceEntry
{
    public string DeviceId { get; set; } = string.Empty;
    public bool VrcRunning { get; set; }
    public bool SteamVrRunning { get; set; }
    public DateTimeOffset? VrcStartedAtUtc { get; set; }
    public DateTimeOffset? SteamVrStartedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.MinValue;
}

public sealed class CloudPresenceSnapshot
{
    public int SyncIntervalSeconds { get; set; } = 60;
    public int WebSyncIntervalSeconds { get; set; } = 300;
    public bool IsStandaloneServer { get; set; }
    public long TotalUptimeSeconds { get; set; }
    public List<string> WsAgentsOnline { get; set; } = new();
    public List<string> HttpAgentsOnline { get; set; } = new();
    public Dictionary<string, long> DeviceLastSeenMs { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, CloudDevicePresenceEntry> DeviceStates { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Configs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CloudTwoFactorStatusDto
{
    public bool Enabled { get; set; }
    public bool EnvTotpConfigured { get; set; }
    public int DefaultTrustSeconds { get; set; } = 604800;
    public string TrustExpiresAt { get; set; } = string.Empty;
}

public sealed class CloudTwoFactorSetupDto
{
    public string SetupToken { get; set; } = string.Empty;
    public string Secret { get; set; } = string.Empty;
    public string OtpauthUrl { get; set; } = string.Empty;
    public int DefaultTrustSeconds { get; set; } = 604800;
}

public sealed class CloudStaticPasscodeStatusDto
{
    public bool Enabled { get; set; }
    public int DefaultTrustSeconds { get; set; } = 604800;
    public string TrustExpiresAt { get; set; } = string.Empty;
}

public sealed class CloudEmergencyTokensStatusDto
{
    public bool Enabled { get; set; }
    public bool KeyAvailable { get; set; } = true;
    public bool HasUsableTokens { get; set; }
    public bool CanResetWithoutVerification { get; set; }
    public bool StaticPasscodeGateEnabled { get; set; }
    public bool TotpGateEnabled { get; set; }
    public int RemainingCount { get; set; }
    public int TotalCount { get; set; }
    public List<string> Tokens { get; set; } = new();
}

public sealed class CloudTableSizesDto
{
    public long Gps { get; set; }
    public long Status { get; set; }
    public long Bio { get; set; }
    public long Avatar { get; set; }
    public long OnlineOffline { get; set; }
    public long FriendLogHistory { get; set; }
    public long Notification { get; set; }
    public long Location { get; set; }
    public long JoinLeave { get; set; }
    public long PortalSpawn { get; set; }
    public long VideoPlay { get; set; }
    public long Event { get; set; }
}

public sealed class CloudMysqlStatusDto
{
    public bool SavedEnabled { get; set; }
    public string Mode { get; set; } = "new_writes_only";
    public string ConnectionType { get; set; } = "direct";
    public bool HyperdriveBound { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 3306;
    public string Database { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string SslMode { get; set; } = "disabled";
    public string TablePrefix { get; set; } = "vrcx_";
    public bool HasSavedPassword { get; set; }
    public bool Connected { get; set; }
    public string MysqlVersion { get; set; } = string.Empty;
    public long UsedBytes { get; set; }
    public long TotalChunks { get; set; }
    public long TotalLogicalRows { get; set; }
    public long PendingChunks { get; set; }
    public long PendingRows { get; set; }
    public bool D1Drained { get; set; }
    public string Error { get; set; } = string.Empty;
}

public sealed class CloudObjectStorageStatusDto
{
    public bool R2Bound { get; set; }
    public long R2Bytes { get; set; }
    public long R2Objects { get; set; }
    public bool B2Enabled { get; set; }
    public bool HasSavedSecret { get; set; }
    public int ThresholdGb { get; set; } = 9;
    public string Endpoint { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public string AccessKeyId { get; set; } = string.Empty;
    public string KeyPrefix { get; set; } = string.Empty;
    public bool UseWorkerDirectProxy { get; set; } = true;
    public long B2Bytes { get; set; }
    public long B2Objects { get; set; }
    public bool OverflowActive { get; set; }
}

public sealed class CloudMigrationCategoryRow
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public long LocalRows { get; set; }
    public long CloudRows { get; set; }
    public string StatusText { get; set; } = string.Empty;
}

public sealed class CloudMigrationStateDto
{
    public bool LegacyDbBound { get; set; } = true;
    public long LegacyDbBytes { get; set; }
    public long LegacyDbLimitBytes { get; set; } = 500L * 1024 * 1024;
    public double LegacyDbPercent { get; set; }
    public int Concurrency { get; set; } = 2;
    public string SelectedDeviceId { get; set; } = string.Empty;
    public string SelectedAccountPrefix { get; set; } = string.Empty;
    public int OnlineDeviceCount { get; set; }
    public string JobStatus { get; set; } = string.Empty;
    public string JobSummary { get; set; } = string.Empty;
    public string ScannedAt { get; set; } = string.Empty;
    public List<CloudMigrationCategoryRow> Categories { get; set; } = new();
}

public sealed partial class CloudWorkerClient
{
    /// <summary>
    /// Fetches `/api/bootstrap?part=core` for cloud companion presence, deviceStates (vrcRunning/steamVrRunning),
    /// sync intervals, and persisted cloud `vrcx_config` preferences.
    /// </summary>
    public async Task<CloudPresenceSnapshot> FetchCloudCorePresenceAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/bootstrap?part=core", null, ct).ConfigureAwait(false);
        return ParseCloudCorePresence(data);
    }

    /// <summary>
    /// Heartbeats `POST /api/stats/uptime` (1:1 Web StatusBar.vue) to refresh cumulative cloud uptime,
    /// online companion counts, and live VRChat / SteamVR states across all connected VRCXD devices.
    /// </summary>
    public async Task<CloudPresenceSnapshot> PulseCloudUptimeAndPresenceAsync(
        DesktopConfig cfg,
        bool isClosing = false,
        CancellationToken ct = default)
    {
        string path = isClosing ? "/api/stats/uptime?closing=1" : "/api/stats/uptime";
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, path, new JObject(), ct).ConfigureAwait(false);
        return ParseCloudUptimePresence(data);
    }

    public static CloudPresenceSnapshot ParseCloudCorePresence(JToken? data)
    {
        var snap = new CloudPresenceSnapshot();
        if (data is not JObject root) return snap;

        snap.IsStandaloneServer = DualChannelSyncClient.DetectStandaloneServerJson(root);
        snap.SyncIntervalSeconds = snap.IsStandaloneServer ? 0 : Math.Clamp(root.Value<int?>("syncIntervalSeconds") ?? 60, 30, 3600);
        snap.WebSyncIntervalSeconds = snap.IsStandaloneServer ? 1 : Math.Clamp(root.Value<int?>("webSyncIntervalSeconds") ?? 300, 60, 3600);

        if (root["configs"] is JObject cfgs)
        {
            foreach (JProperty prop in cfgs.Properties())
            {
                snap.Configs[prop.Name] = prop.Value?.Type == JTokenType.Null ? string.Empty : prop.Value?.ToString() ?? string.Empty;
            }
        }

        if (root["agentStatus"] is JObject agent)
        {
            ParsePresenceFields(agent, snap);
        }
        return snap;
    }

    public static CloudPresenceSnapshot ParseCloudUptimePresence(JToken? data)
    {
        var snap = new CloudPresenceSnapshot();
        if (data is not JObject root) return snap;

        snap.IsStandaloneServer = DualChannelSyncClient.DetectStandaloneServerJson(root);
        snap.TotalUptimeSeconds = Math.Max(0, root.Value<long?>("totalUptimeSeconds") ?? 0);
        snap.SyncIntervalSeconds = snap.IsStandaloneServer ? 0 : Math.Clamp(root.Value<int?>("syncIntervalSeconds") ?? 60, 30, 3600);
        snap.WebSyncIntervalSeconds = snap.IsStandaloneServer ? 1 : Math.Clamp(root.Value<int?>("webSyncIntervalSeconds") ?? 300, 60, 3600);
        ParsePresenceFields(root, snap);
        return snap;
    }

    private static void ParsePresenceFields(JObject obj, CloudPresenceSnapshot snap)
    {
        if (obj["wsAgentsOnline"] is JArray wsArr)
        {
            foreach (JToken t in wsArr)
            {
                string id = (t.Value<string>() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(id) && !snap.WsAgentsOnline.Contains(id, StringComparer.Ordinal))
                    snap.WsAgentsOnline.Add(id);
            }
        }
        if (obj["wsAgentsOnlineHint"] is JArray wsHintArr)
        {
            foreach (JToken t in wsHintArr)
            {
                string id = (t.Value<string>() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(id) && !snap.WsAgentsOnline.Contains(id, StringComparer.Ordinal))
                    snap.WsAgentsOnline.Add(id);
            }
        }
        if (obj["httpAgentsOnline"] is JArray httpArr)
        {
            foreach (JToken t in httpArr)
            {
                string id = (t.Value<string>() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(id) && !snap.HttpAgentsOnline.Contains(id, StringComparer.Ordinal))
                    snap.HttpAgentsOnline.Add(id);
            }
        }
        // `/api/bootstrap?part=core` exposes aggregated `agentsOnline` alongside `wsAgentsOnline`/`httpAgentsOnline`
        if (obj["agentsOnline"] is JArray allOnlineArr)
        {
            foreach (JToken t in allOnlineArr)
            {
                string id = (t.Value<string>() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(id) &&
                    !snap.WsAgentsOnline.Contains(id, StringComparer.Ordinal) &&
                    !snap.HttpAgentsOnline.Contains(id, StringComparer.Ordinal))
                {
                    snap.HttpAgentsOnline.Add(id);
                }
            }
        }
        if (obj["deviceLastSeen"] is JObject lastSeenObj)
        {
            foreach (JProperty prop in lastSeenObj.Properties())
            {
                if (!string.IsNullOrWhiteSpace(prop.Name) && prop.Value != null &&
                    long.TryParse(prop.Value.ToString(), out long ms) && ms > 0)
                {
                    snap.DeviceLastSeenMs[prop.Name] = ms;
                }
            }
        }
        if (obj["deviceStates"] is JObject statesObj)
        {
            foreach (JProperty prop in statesObj.Properties())
            {
                if (string.IsNullOrWhiteSpace(prop.Name) || prop.Value is not JObject entryObj) continue;
                JObject stObj = entryObj["state"] as JObject ?? new JObject();
                DateTimeOffset? parsedUpdated = TryParseIso(entryObj.Value<string>("updatedAt"));
                DateTimeOffset updatedUtc = parsedUpdated ?? DateTimeOffset.MinValue;
                bool vrc = stObj.Value<bool?>("vrcRunning") == true || stObj.Value<bool?>("isGameRunning") == true;
                bool steam = stObj.Value<bool?>("steamVrRunning") == true || stObj.Value<bool?>("isVrRunning") == true;
                DateTimeOffset? vrcStart = TryParseIso(stObj.Value<string>("vrcStartedAt")) ?? (vrc ? parsedUpdated : null);
                DateTimeOffset? steamStart = TryParseIso(stObj.Value<string>("steamVrStartedAt")) ?? (steam ? parsedUpdated : null);
                snap.DeviceStates[prop.Name] = new CloudDevicePresenceEntry
                {
                    DeviceId = prop.Name,
                    VrcRunning = vrc,
                    SteamVrRunning = steam,
                    VrcStartedAtUtc = vrcStart,
                    SteamVrStartedAtUtc = steamStart,
                    UpdatedAtUtc = updatedUtc
                };
            }
        }
    }

    private static DateTimeOffset? TryParseIso(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw.Trim(), out DateTimeOffset dto) ? dto.ToUniversalTime() : null;
    }

    /// <summary>
    /// 1:1 Web `src/services/config.js:9-11` (`transformKey`): prefixes standard VRCX preference keys with
    /// `config:` + lowercase while preserving already-namespaced keys such as `cloud:webSyncIntervalSeconds`.
    /// </summary>
    public static string ToCloudConfigKey(string rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return string.Empty;
        string trimmed = rawKey.Trim();
        return trimmed.Contains(':', StringComparison.Ordinal)
            ? trimmed
            : "config:" + trimmed.ToLowerInvariant();
    }

    /// <summary>1:1 Web `src/components/statusBarUtils.js:185-191`: formats `>= 24h` as `Xd HH:MM:SS`.</summary>
    public static string FormatTotalUptimeSeconds(long elapsedSeconds)
    {
        long safe = Math.Max(0, elapsedSeconds);
        long days = safe / 86400;
        long rem = safe % 86400;
        TimeSpan ts = TimeSpan.FromSeconds(rem);
        int hours = (int)ts.TotalHours;
        string hhmmss = $"{hours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
        return days > 0 ? $"{days}d {hhmmss}" : hhmmss;
    }

    /// <summary>
    /// Normalizes font family preference keys to official Web `src/shared/constants/fonts.js` enum keys
    /// (`inter` | `system_ui` | `noto_sans` | `jetbrains_mono`) while accepting legacy aliases.
    /// </summary>
    public static string NormalizeCloudFontFamilyKey(string? raw)
    {
        return (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "system_ui" or "system" => "system_ui",
            "noto_sans" or "noto" or "noto_sans_sc" => "noto_sans",
            "jetbrains_mono" or "mono" => "jetbrains_mono",
            _ => "inter"
        };
    }

    /// <summary>
    /// 1:1 Web `src/stores/settings/general.js:87,126,177`: serializes comma/newline-separated favorite group names
    /// into a strict JSON string array (`["group_0", ...]`) so Web's `JSON.parse()` never throws SyntaxError.
    /// </summary>
    public static string SerializeVipFavoriteGroupsJson(string? rawInput)
    {
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string text = (rawInput ?? string.Empty).Trim();
        if (text.StartsWith("[", StringComparison.Ordinal))
        {
            try
            {
                if (JToken.Parse(text) is JArray arr)
                {
                    foreach (JToken tok in arr)
                    {
                        string s = (tok.Value<string>() ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(s) && seen.Add(s)) items.Add(s);
                    }
                    return Newtonsoft.Json.JsonConvert.SerializeObject(items);
                }
            }
            catch { /* fall through to delimiter split */ }
        }
        foreach (string part in text.Split(new[] { ',', '，', ';', '；', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string s = part.Trim();
            if (!string.IsNullOrEmpty(s) && seen.Add(s)) items.Add(s);
        }
        return Newtonsoft.Json.JsonConvert.SerializeObject(items);
    }

    /// <summary>Parses Web JSON array (`["group_0"]`) or legacy comma-separated string into display text.</summary>
    public static string ParseVipFavoriteGroupsDisplay(string? rawCloudValue)
    {
        string text = (rawCloudValue ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (text.StartsWith("[", StringComparison.Ordinal))
        {
            try
            {
                if (JToken.Parse(text) is JArray arr)
                {
                    return string.Join(", ", arr
                        .Select(t => (t.Value<string>() ?? string.Empty).Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .Distinct(StringComparer.Ordinal));
                }
            }
            catch { /* return raw fallback */ }
        }
        return text;
    }

    /// <summary>
    /// Persists an isolated subset of `vrcx_config` keys via `PUT /api/config/bundle` (never touches unrelated keys).
    /// </summary>
    public async Task SaveCloudConfigPatchAsync(DesktopConfig cfg, IDictionary<string, string> patch, CancellationToken ct = default)
    {
        if (patch == null || patch.Count == 0) return;
        var patchObj = new JObject();
        foreach (var kv in patch)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key))
            {
                patchObj[kv.Key] = kv.Value ?? string.Empty;
            }
        }
        var body = new JObject
        {
            ["bundleKey"] = "vrcx_config",
            ["patch"] = patchObj
        };
        await CloudRequestAsync(cfg, HttpMethod.Put, "/api/config/bundle", body, ct).ConfigureAwait(false);
    }

    // --- Cloud Security (2FA / Static Passphrase / Emergency Backup Tokens) ---

    public async Task<CloudTwoFactorStatusDto> FetchCloudTwoFactorStatusAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/auth/2fa/status", null, ct).ConfigureAwait(false);
        var obj = data as JObject ?? new JObject();
        return new CloudTwoFactorStatusDto
        {
            Enabled = obj.Value<bool?>("enabled") == true,
            EnvTotpConfigured = obj.Value<bool?>("envTotpConfigured") == true,
            DefaultTrustSeconds = Math.Clamp(obj.Value<int?>("defaultTrustSeconds") ?? 604800, 0, 2592000),
            TrustExpiresAt = obj.Value<string>("trustExpiresAt") ?? string.Empty
        };
    }

    public async Task<CloudTwoFactorSetupDto> StartCloudTwoFactorSetupAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/2fa/setup", new JObject(), ct).ConfigureAwait(false);
        var obj = data as JObject ?? new JObject();
        return new CloudTwoFactorSetupDto
        {
            SetupToken = obj.Value<string>("setupToken") ?? string.Empty,
            Secret = obj.Value<string>("secret") ?? string.Empty,
            OtpauthUrl = obj.Value<string>("otpauthUrl") ?? string.Empty,
            DefaultTrustSeconds = Math.Clamp(obj.Value<int?>("defaultTrustSeconds") ?? 604800, 0, 2592000)
        };
    }

    public async Task<CloudTwoFactorStatusDto> EnableCloudTwoFactorAsync(
        DesktopConfig cfg, string setupToken, string code, int defaultTrustSeconds, CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["setupToken"] = setupToken,
            ["code"] = (code ?? string.Empty).Replace(" ", string.Empty),
            ["defaultTrustSeconds"] = Math.Clamp(defaultTrustSeconds, 0, 2592000)
        };
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/2fa/enable", body, ct).ConfigureAwait(false);
        var obj = data as JObject ?? new JObject();
        return new CloudTwoFactorStatusDto
        {
            Enabled = true,
            DefaultTrustSeconds = Math.Clamp(obj.Value<int?>("defaultTrustSeconds") ?? defaultTrustSeconds, 0, 2592000),
            TrustExpiresAt = obj.Value<string>("trustExpiresAt") ?? string.Empty
        };
    }

    public async Task<CloudTwoFactorStatusDto> SaveCloudTwoFactorSettingsAsync(
        DesktopConfig cfg, int defaultTrustSeconds, bool applyToCurrentBrowser, CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["defaultTrustSeconds"] = Math.Clamp(defaultTrustSeconds, 0, 2592000),
            ["applyToCurrentBrowser"] = applyToCurrentBrowser
        };
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Put, "/api/auth/2fa/settings", body, ct).ConfigureAwait(false);
        var obj = data as JObject ?? new JObject();
        return new CloudTwoFactorStatusDto
        {
            Enabled = true,
            DefaultTrustSeconds = Math.Clamp(obj.Value<int?>("defaultTrustSeconds") ?? defaultTrustSeconds, 0, 2592000),
            TrustExpiresAt = obj.Value<string>("trustExpiresAt") ?? string.Empty
        };
    }

    public async Task<JObject> DisableCloudTwoFactorAsync(DesktopConfig cfg, string? code, string? emergencyToken, CancellationToken ct = default)
    {
        var body = new JObject();
        if (!string.IsNullOrWhiteSpace(emergencyToken))
            body["emergencyToken"] = emergencyToken.Trim().ToUpperInvariant();
        else
            body["code"] = (code ?? string.Empty).Replace(" ", string.Empty);
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/2fa/disable", body, ct).ConfigureAwait(false);
        return data as JObject ?? new JObject();
    }

    public Task RevokeAllCloudTwoFactorTrustAsync(DesktopConfig cfg, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/2fa/revoke-all", new JObject { ["keepCurrentBrowser"] = false }, ct);

    public async Task<CloudStaticPasscodeStatusDto> FetchCloudStaticPasscodeStatusAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/auth/static-passcode/status", null, ct).ConfigureAwait(false);
        var obj = data as JObject ?? new JObject();
        return new CloudStaticPasscodeStatusDto
        {
            Enabled = obj.Value<bool?>("enabled") == true,
            DefaultTrustSeconds = Math.Clamp(obj.Value<int?>("defaultTrustSeconds") ?? 604800, 0, 2592000),
            TrustExpiresAt = obj.Value<string>("trustExpiresAt") ?? string.Empty
        };
    }

    public async Task<CloudStaticPasscodeStatusDto> EnableCloudStaticPasscodeAsync(
        DesktopConfig cfg, string passphrase, string confirmPassphrase, int defaultTrustSeconds, CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["passphrase"] = passphrase,
            ["confirmPassphrase"] = confirmPassphrase,
            ["defaultTrustSeconds"] = Math.Clamp(defaultTrustSeconds, 0, 2592000)
        };
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/static-passcode/enable", body, ct).ConfigureAwait(false);
        var obj = data as JObject ?? new JObject();
        return new CloudStaticPasscodeStatusDto
        {
            Enabled = true,
            DefaultTrustSeconds = Math.Clamp(obj.Value<int?>("defaultTrustSeconds") ?? defaultTrustSeconds, 0, 2592000),
            TrustExpiresAt = obj.Value<string>("trustExpiresAt") ?? string.Empty
        };
    }

    public Task ChangeCloudStaticPasscodeAsync(
        DesktopConfig cfg, string currentPassphrase, string newPassphrase, string confirmPassphrase, CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["currentPassphrase"] = currentPassphrase,
            ["newPassphrase"] = newPassphrase,
            ["confirmPassphrase"] = confirmPassphrase
        };
        return CloudRequestAsync(cfg, HttpMethod.Put, "/api/auth/static-passcode/change", body, ct);
    }

    public async Task<CloudStaticPasscodeStatusDto> SaveCloudStaticPasscodeSettingsAsync(
        DesktopConfig cfg, int defaultTrustSeconds, bool applyToCurrentBrowser, CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["defaultTrustSeconds"] = Math.Clamp(defaultTrustSeconds, 0, 2592000),
            ["applyToCurrentBrowser"] = applyToCurrentBrowser
        };
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Put, "/api/auth/static-passcode/settings", body, ct).ConfigureAwait(false);
        var obj = data as JObject ?? new JObject();
        return new CloudStaticPasscodeStatusDto
        {
            Enabled = obj.Value<bool?>("enabled") ?? true,
            DefaultTrustSeconds = Math.Clamp(obj.Value<int?>("defaultTrustSeconds") ?? defaultTrustSeconds, 0, 2592000),
            TrustExpiresAt = obj.Value<string>("trustExpiresAt") ?? string.Empty
        };
    }

    public Task<JToken?> DisableCloudStaticPasscodeAsync(DesktopConfig cfg, string? passphrase, string? emergencyToken, CancellationToken ct = default)
    {
        var body = new JObject();
        if (!string.IsNullOrWhiteSpace(emergencyToken))
            body["emergencyToken"] = emergencyToken.Trim().ToUpperInvariant();
        else
            body["passphrase"] = passphrase ?? string.Empty;
        return CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/static-passcode/disable", body, ct);
    }

    public Task RevokeAllCloudStaticPasscodeTrustAsync(DesktopConfig cfg, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/static-passcode/revoke-all", new JObject { ["keepCurrentBrowser"] = false }, ct);

    public async Task<CloudEmergencyTokensStatusDto> FetchCloudEmergencyTokensStatusAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/auth/emergency-tokens/status", null, ct).ConfigureAwait(false);
        return ParseEmergencyTokensDto(data);
    }

    public async Task<CloudEmergencyTokensStatusDto> GenerateCloudEmergencyTokensAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/emergency-tokens/generate", new JObject(), ct).ConfigureAwait(false);
        return ParseEmergencyTokensDto(data);
    }

    public async Task<CloudEmergencyTokensStatusDto> ResetCloudEmergencyTokensAsync(
        DesktopConfig cfg, string? passphrase, string? totpCode, CancellationToken ct = default)
    {
        var body = new JObject();
        if (!string.IsNullOrWhiteSpace(passphrase)) body["passphrase"] = passphrase;
        if (!string.IsNullOrWhiteSpace(totpCode)) body["code"] = totpCode.Replace(" ", string.Empty);
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Post, "/api/auth/emergency-tokens/reset", body, ct).ConfigureAwait(false);
        return ParseEmergencyTokensDto(data);
    }

    private static CloudEmergencyTokensStatusDto ParseEmergencyTokensDto(JToken? data)
    {
        var obj = data as JObject ?? new JObject();
        int remaining = obj.Value<int?>("remainingCount") ?? 0;
        int total = obj.Value<int?>("totalCount") ?? 0;
        bool keyAvailable = obj.Value<bool?>("keyAvailable") ?? true;
        var dto = new CloudEmergencyTokensStatusDto
        {
            Enabled = obj.Value<bool?>("enabled") == true,
            KeyAvailable = keyAvailable,
            HasUsableTokens = obj.Value<bool?>("hasUsableTokens") ?? (remaining > 0 && keyAvailable),
            CanResetWithoutVerification = obj.Value<bool?>("canResetWithoutVerification") == true,
            StaticPasscodeGateEnabled = obj.Value<bool?>("staticPasscodeGateEnabled") == true,
            TotpGateEnabled = obj.Value<bool?>("totpGateEnabled") == true,
            RemainingCount = remaining,
            TotalCount = total
        };
        if (obj["tokens"] is JArray arr)
        {
            foreach (JToken t in arr)
            {
                string s = (t.Value<string>() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(s)) dto.Tokens.Add(s);
            }
        }
        return dto;
    }

    // --- Cloud Desktop Migration & Export ---

    public static readonly (string Key, string Label)[] OfficialMigrationCategories =
    {
        ("memos_notes", "备忘录与笔记"),
        ("favorites", "本地收藏"),
        ("avatar_history", "模型历史"),
        ("friend_log", "好友日志"),
        ("notifications", "通知记录"),
        ("moderation_profiles", "审核档案"),
        ("gamelog", "游戏日志"),
        ("feed", "好友动态"),
        ("settings", "配置与杂项")
    };

    public async Task<CloudMigrationStateDto> FetchCloudMigrationStateAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/migration/state", null, ct).ConfigureAwait(false);
        return ParseCloudMigrationState(data);
    }

    public static CloudMigrationStateDto ParseCloudMigrationState(JToken? data)
    {
        var obj = data as JObject ?? new JObject();
        var dto = new CloudMigrationStateDto
        {
            LegacyDbBound = obj.Value<bool?>("legacyDbBound") ?? true,
            LegacyDbBytes = obj.Value<long?>("legacyDbBytes") ?? 0,
            LegacyDbLimitBytes = obj.Value<long?>("legacyDbLimitBytes") ?? (500L * 1024 * 1024),
            LegacyDbPercent = obj.Value<double?>("legacyDbPercent") ?? 0,
            Concurrency = Math.Clamp(obj.Value<int?>("migrationConcurrency") ?? 2, 1, 8)
        };

        if (obj["devices"] is JArray devs)
        {
            foreach (JToken d in devs)
            {
                if (d is not JObject dobj) continue;
                bool online = dobj.Value<bool?>("online") == true;
                if (online) dto.OnlineDeviceCount++;
                if (string.IsNullOrEmpty(dto.SelectedDeviceId) || online)
                {
                    string did = dobj.Value<string>("deviceId") ?? string.Empty;
                    if (!string.IsNullOrEmpty(did) && (online || string.IsNullOrEmpty(dto.SelectedDeviceId)))
                        dto.SelectedDeviceId = did;
                }
            }
        }

        var inv = obj["inventory"] as JObject;
        dto.ScannedAt = inv?.Value<string>("scannedAt") ?? string.Empty;
        var localCounts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        static void AccumulateCategoryCounts(JToken? catToken, Dictionary<string, long> target)
        {
            if (catToken is JArray arr)
            {
                foreach (JToken item in arr)
                {
                    if (item is not JObject cobj) continue;
                    string key = (cobj.Value<string>("key") ?? string.Empty).Trim();
                    long rowCount = cobj.Value<long?>("rowCount") ?? 0;
                    if (!string.IsNullOrEmpty(key))
                    {
                        target[key] = target.TryGetValue(key, out long prev) ? prev + rowCount : rowCount;
                    }
                }
            }
            else if (catToken is JObject catObj)
            {
                foreach (JProperty p in catObj.Properties())
                {
                    long rowCount = p.Value?.Value<long?>() ?? 0;
                    target[p.Name] = target.TryGetValue(p.Name, out long prev) ? prev + rowCount : rowCount;
                }
            }
        }

        // Cloud backend splits inventory into `sharedCategories` (JArray) + per-account `accounts[i].categories` (JArray)
        AccumulateCategoryCounts(inv?["sharedCategories"], localCounts);
        if (inv?["accounts"] is JArray accs && accs.Count > 0 && accs[0] is JObject firstAcc)
        {
            dto.SelectedAccountPrefix = firstAcc.Value<string>("prefix") ?? string.Empty;
            AccumulateCategoryCounts(firstAcc["categories"], localCounts);
        }

        var imported = obj["importedStats"] as JObject ?? new JObject();
        foreach (var (key, label) in OfficialMigrationCategories)
        {
            long local = localCounts.TryGetValue(key, out long lv) ? lv : 0;
            long cloud = imported.Value<long?>(key) ?? 0;
            string status = local == 0 && cloud == 0 ? "空"
                : local > 0 && cloud == local ? "已同步"
                : cloud > 0 ? $"云端 {cloud:N0} / 本地 {local:N0}"
                : $"待迁移 ({local:N0})";
            dto.Categories.Add(new CloudMigrationCategoryRow
            {
                Key = key,
                Label = label,
                LocalRows = local,
                CloudRows = cloud,
                StatusText = status
            });
        }

        if (obj["job"] is JObject job)
        {
            dto.JobStatus = job.Value<string>("status") ?? string.Empty;
            long doneRows = job.Value<long?>("processedRows") ?? job.Value<long?>("rowsDone") ?? 0;
            long totalRows = job.Value<long?>("totalEstimatedRows") ?? job.Value<long?>("rowsTotal") ?? 0;
            string errMsg = job.Value<string>("errorMessage") ?? job.Value<string>("lastError") ?? string.Empty;
            dto.JobSummary = dto.JobStatus switch
            {
                "running" or "queued" => $"迁移进行中：{doneRows:N0} / {totalRows:N0} 条",
                "completed" => $"最近迁移已完成（共 {doneRows:N0} 条）",
                "incomplete_mismatch" => "检测到云端与本地条数不一致，可点击「修复缺漏」补齐",
                "cancelled" => "最近一次迁移任务已取消",
                "stopped_quota_limit" or "paused_daily_quota" => $"迁移因配额上限暂停（已完成 {doneRows:N0} / {totalRows:N0} 条）",
                "failed" => $"迁移失败：{(string.IsNullOrWhiteSpace(errMsg) ? "请重试" : errMsg)}",
                _ => "空闲"
            };
        }
        else
        {
            dto.JobSummary = "暂无进行中的迁移任务";
        }
        return dto;
    }

    public Task RequestCloudMigrationScanAsync(DesktopConfig cfg, string? deviceId, CancellationToken ct = default)
    {
        var body = new JObject();
        if (!string.IsNullOrWhiteSpace(deviceId)) body["deviceId"] = deviceId.Trim();
        return CloudRequestAsync(cfg, HttpMethod.Post, "/api/migration/scan", body, ct);
    }

    public Task<JToken?> StartCloudMigrationAsync(
        DesktopConfig cfg,
        string? deviceId,
        string? accountPrefix,
        IEnumerable<string> categories,
        int concurrency,
        bool repairMismatched,
        CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["accountPrefix"] = accountPrefix ?? string.Empty,
            ["categories"] = new JArray(categories),
            ["concurrency"] = Math.Clamp(concurrency, 1, 8),
            ["resume"] = true,
            ["repairMismatched"] = repairMismatched
        };
        if (!string.IsNullOrWhiteSpace(deviceId)) body["deviceId"] = deviceId.Trim();
        return CloudRequestAsync(cfg, HttpMethod.Post, "/api/migration/start", body, ct);
    }

    public Task CancelCloudMigrationAsync(DesktopConfig cfg, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Post, "/api/migration/cancel", new JObject(), ct);

    public Task<JToken?> FetchCloudExportSummaryAsync(DesktopConfig cfg, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Get, "/api/migration/export?scope=summary&includeLegacy=1", null, ct);

    // --- Cloud Storage (External MySQL 5.7+ / R2 & B2 / Compaction & Cleanup) ---

    public async Task<CloudMysqlStatusDto> FetchCloudMysqlStatusAsync(DesktopConfig cfg, bool forceRefresh = false, CancellationToken ct = default)
    {
        string path = forceRefresh ? "/api/storage/mysql/status?refresh=1" : "/api/storage/mysql/status";
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        return ParseCloudMysqlStatus(data);
    }

    public static string NormalizeExternalMysqlSslMode(string? raw)
    {
        return (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "verify" or "required" => "verify",
            "skip_verify" or "preferred" => "skip_verify",
            _ => "disabled"
        };
    }

    public async Task<CloudMysqlStatusDto> SaveCloudMysqlConfigAsync(
        DesktopConfig cfg,
        bool enabled,
        string mode,
        string connectionType,
        string host,
        int port,
        string database,
        string username,
        string? password,
        string sslMode,
        string tablePrefix,
        CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["enabled"] = enabled,
            ["mode"] = mode == "full_migrate" ? "full_migrate" : "new_writes_only",
            ["connectionType"] = string.Equals(connectionType, "hyperdrive", StringComparison.OrdinalIgnoreCase) ? "hyperdrive" : "direct",
            ["host"] = (host ?? string.Empty).Trim(),
            ["port"] = Math.Clamp(port <= 0 ? 3306 : port, 1, 65535),
            ["database"] = (database ?? string.Empty).Trim(),
            ["username"] = (username ?? string.Empty).Trim(),
            ["sslMode"] = NormalizeExternalMysqlSslMode(sslMode),
            ["tablePrefix"] = string.IsNullOrWhiteSpace(tablePrefix) ? "vrcx_" : tablePrefix.Trim()
        };
        if (!string.IsNullOrEmpty(password)) body["password"] = password;
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Put, "/api/storage/mysql/config", body, ct).ConfigureAwait(false);
        return ParseCloudMysqlStatus(data);
    }

    /// <summary>
    /// Disables external MySQL using the minimal `{ "enabled": false }` patch (1:1 Web CloudStorageSettings.vue),
    /// ensuring unsaved/dirty form drafts never fail validation or wipe saved credentials/migration progress.
    /// </summary>
    public Task<JToken?> DisableCloudMysqlConfigAsync(DesktopConfig cfg, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Put, "/api/storage/mysql/config", new JObject { ["enabled"] = false }, ct);

    public Task<JToken?> TestCloudMysqlConnectionAsync(
        DesktopConfig cfg, string connectionType, string host, int port, string database, string username, string? password, string sslMode, string tablePrefix, CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["connectionType"] = string.Equals(connectionType, "hyperdrive", StringComparison.OrdinalIgnoreCase) ? "hyperdrive" : "direct",
            ["host"] = (host ?? string.Empty).Trim(),
            ["port"] = Math.Clamp(port <= 0 ? 3306 : port, 1, 65535),
            ["database"] = (database ?? string.Empty).Trim(),
            ["username"] = (username ?? string.Empty).Trim(),
            ["sslMode"] = NormalizeExternalMysqlSslMode(sslMode),
            ["tablePrefix"] = string.IsNullOrWhiteSpace(tablePrefix) ? "vrcx_" : tablePrefix.Trim()
        };
        if (!string.IsNullOrEmpty(password)) body["password"] = password;
        return CloudRequestAsync(cfg, HttpMethod.Post, "/api/storage/mysql/test", body, ct);
    }

    public Task<JToken?> RunCloudMysqlMigrateBatchAsync(DesktopConfig cfg, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Post, "/api/storage/mysql/migrate", new JObject { ["maxChunks"] = 8, ["maxCacheRows"] = 80 }, ct);

    public static CloudMysqlStatusDto ParseCloudMysqlStatus(JToken? data)
    {
        var obj = data as JObject ?? new JObject();
        var cfgObj = obj["config"] as JObject ?? obj;
        var usage = obj["mysqlUsage"] as JObject;
        var pending = obj["d1Pending"] as JObject;
        var mig = obj["migration"] as JObject;
        return new CloudMysqlStatusDto
        {
            SavedEnabled = cfgObj.Value<bool?>("enabled") == true,
            Mode = cfgObj.Value<string>("mode") ?? "new_writes_only",
            ConnectionType = cfgObj.Value<string>("connectionType") ?? "direct",
            HyperdriveBound = cfgObj.Value<bool?>("hyperdriveBound") == true || obj.Value<bool?>("hyperdriveBound") == true,
            Host = cfgObj.Value<string>("host") ?? string.Empty,
            Port = cfgObj.Value<int?>("port") ?? 3306,
            Database = cfgObj.Value<string>("database") ?? string.Empty,
            Username = cfgObj.Value<string>("username") ?? string.Empty,
            SslMode = NormalizeExternalMysqlSslMode(cfgObj.Value<string>("sslMode")),
            TablePrefix = cfgObj.Value<string>("tablePrefix") ?? "vrcx_",
            HasSavedPassword = cfgObj.Value<bool?>("hasPassword") == true,
            Connected = usage?.Value<bool?>("connected") == true,
            MysqlVersion = usage?.Value<string>("mysqlVersion") ?? string.Empty,
            UsedBytes = usage?.Value<long?>("usedBytes") ?? 0,
            TotalChunks = usage?.Value<long?>("totalChunks") ?? 0,
            TotalLogicalRows = usage?.Value<long?>("totalLogicalRows") ?? 0,
            PendingChunks = pending?.Value<long?>("totalChunks") ?? 0,
            PendingRows = (pending?.Value<long?>("totalChunkRows") ?? 0) + (pending?.Value<long?>("totalBusinessRows") ?? 0),
            D1Drained = mig?.Value<bool?>("d1Drained") == true,
            Error = usage?.Value<string>("error") ?? string.Empty
        };
    }

    public async Task<CloudObjectStorageStatusDto> FetchCloudObjectStorageStatusAsync(DesktopConfig cfg, bool forceRefresh = false, CancellationToken ct = default)
    {
        string path = forceRefresh ? "/api/storage/status?refresh=1" : "/api/storage/status";
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        return ParseCloudObjectStorageStatus(data);
    }

    public static CloudObjectStorageStatusDto ParseCloudObjectStorageStatus(JToken? data)
    {
        var obj = data as JObject ?? new JObject();
        var r2 = obj["r2"] as JObject;
        var b2 = obj["b2"] as JObject;
        // Backend `/api/storage/status` returns `externalStorage` (cloud/src/routes/storageRoutes.ts:76)
        var b2Cfg = obj["externalStorage"] as JObject ?? obj["config"] as JObject;
        int thresholdGb = 9;
        long? thresholdBytes = b2Cfg?.Value<long?>("r2OverflowThresholdBytes");
        if (thresholdBytes.HasValue && thresholdBytes.Value > 0)
        {
            thresholdGb = Math.Clamp((int)Math.Round(thresholdBytes.Value / (1024d * 1024d * 1024d)), 1, 10);
        }
        else if (b2Cfg?.Value<int?>("r2OverflowThresholdGb") is int rawGb && rawGb > 0)
        {
            thresholdGb = Math.Clamp(rawGb, 1, 10);
        }

        return new CloudObjectStorageStatusDto
        {
            R2Bound = r2?.Value<bool?>("bound") == true || obj.Value<bool?>("r2Enabled") == true,
            R2Bytes = r2?.Value<long?>("usedBytes") ?? r2?.Value<long?>("bytes") ?? 0,
            R2Objects = r2?.Value<long?>("objectCount") ?? r2?.Value<long?>("objects") ?? 0,
            B2Enabled = b2Cfg?.Value<bool?>("enabled") == true,
            HasSavedSecret = b2Cfg?.Value<bool?>("hasSecretKey") == true || b2Cfg?.Value<bool?>("hasSecretAccessKey") == true,
            ThresholdGb = thresholdGb,
            Endpoint = b2Cfg?.Value<string>("endpoint") ?? string.Empty,
            Bucket = b2Cfg?.Value<string>("bucket") ?? string.Empty,
            Region = b2Cfg?.Value<string>("region") ?? string.Empty,
            AccessKeyId = b2Cfg?.Value<string>("accessKeyId") ?? string.Empty,
            KeyPrefix = b2Cfg?.Value<string>("keyPrefix") ?? string.Empty,
            UseWorkerDirectProxy = b2Cfg?.Value<bool?>("useWorkerDirectProxy") ?? true,
            B2Bytes = b2?.Value<long?>("usedBytes") ?? b2?.Value<long?>("bytes") ?? 0,
            B2Objects = b2?.Value<long?>("objectCount") ?? b2?.Value<long?>("objects") ?? 0,
            OverflowActive = obj.Value<bool?>("overflowActive") == true
        };
    }

    public Task<JToken?> SaveCloudObjectStorageConfigAsync(
        DesktopConfig cfg,
        bool enabled,
        int thresholdGb,
        string endpoint,
        string bucket,
        string region,
        string accessKeyId,
        string? secretAccessKey,
        string keyPrefix,
        bool useWorkerDirectProxy,
        CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["enabled"] = enabled,
            ["r2OverflowThresholdGb"] = Math.Clamp(thresholdGb, 1, 10),
            ["endpoint"] = (endpoint ?? string.Empty).Trim(),
            ["bucket"] = (bucket ?? string.Empty).Trim(),
            ["region"] = (region ?? string.Empty).Trim(),
            ["accessKeyId"] = (accessKeyId ?? string.Empty).Trim(),
            ["keyPrefix"] = (keyPrefix ?? string.Empty).Trim(),
            ["useWorkerDirectProxy"] = useWorkerDirectProxy
        };
        if (!string.IsNullOrEmpty(secretAccessKey)) body["secretAccessKey"] = secretAccessKey;
        return CloudRequestAsync(cfg, HttpMethod.Put, "/api/storage/config", body, ct);
    }

    /// <summary>
    /// Disables Backblaze B2 overflow storage using the minimal `{ "enabled": false }` patch (1:1 Web CloudStorageSettings.vue).
    /// </summary>
    public Task<JToken?> DisableCloudObjectStorageConfigAsync(DesktopConfig cfg, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Put, "/api/storage/config", new JObject { ["enabled"] = false }, ct);

    public Task<JToken?> TestCloudObjectStorageAsync(
        DesktopConfig cfg, string endpoint, string bucket, string region, string accessKeyId, string? secretAccessKey, string keyPrefix, CancellationToken ct = default)
    {
        var body = new JObject
        {
            ["endpoint"] = (endpoint ?? string.Empty).Trim(),
            ["bucket"] = (bucket ?? string.Empty).Trim(),
            ["region"] = (region ?? string.Empty).Trim(),
            ["accessKeyId"] = (accessKeyId ?? string.Empty).Trim(),
            ["keyPrefix"] = (keyPrefix ?? string.Empty).Trim()
        };
        if (!string.IsNullOrEmpty(secretAccessKey)) body["secretAccessKey"] = secretAccessKey;
        return CloudRequestAsync(cfg, HttpMethod.Post, "/api/storage/test", body, ct);
    }

    public Task<JToken?> RunCloudStorageCompactBatchAsync(DesktopConfig cfg, int retentionDays = 0, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Post, "/api/admin/storage/compact", new JObject
        {
            ["retentionDays"] = Math.Clamp(retentionDays, 0, 365),
            ["includeLegacy"] = true,
            ["maxChunksPerTable"] = 8
        }, ct);

    public Task<JToken?> FetchCloudCleanupPreviewAsync(DesktopConfig cfg, int months = 12, bool includeLegacy = true, CancellationToken ct = default) =>
        CloudRequestAsync(cfg, HttpMethod.Get, $"/api/admin/cleanup/preview?months={Math.Clamp(months, 1, 120)}&includeLegacy={(includeLegacy ? 1 : 0)}", null, ct);

    // --- Cloud Advanced Table Sizes & Diagnostics ---

    public async Task<CloudTableSizesDto> FetchCloudTableSizesAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        JToken? data = await CloudRequestAsync(cfg, HttpMethod.Get, "/api/stats/table-sizes", null, ct).ConfigureAwait(false);
        var sizes = (data as JObject)?["sizes"] as JObject ?? new JObject();
        long ReadSum(params string[] keys)
        {
            long sum = 0;
            foreach (string k in keys) sum += sizes.Value<long?>(k) ?? 0;
            return sum;
        }
        return new CloudTableSizesDto
        {
            Gps = ReadSum("feed_gps", "legacy_feed_gps"),
            Status = ReadSum("feed_status", "legacy_feed_status"),
            Bio = ReadSum("feed_bio", "legacy_feed_bio"),
            Avatar = ReadSum("feed_avatar", "legacy_feed_avatar"),
            OnlineOffline = ReadSum("feed_online_offline", "legacy_feed_online_offline"),
            FriendLogHistory = ReadSum("friend_log_history", "legacy_friend_log_history"),
            Notification = ReadSum("notifications", "notifications_v2", "legacy_notifications"),
            Location = ReadSum("gamelog_location", "legacy_gamelog_location"),
            JoinLeave = ReadSum("gamelog_join_leave", "legacy_gamelog_join_leave"),
            PortalSpawn = ReadSum("gamelog_portal_spawn", "legacy_gamelog_portal_spawn"),
            VideoPlay = ReadSum("gamelog_video_play", "legacy_gamelog_video_play"),
            Event = ReadSum("gamelog_event", "legacy_gamelog_event")
        };
    }

    public async Task<(long? Visits, long? ActiveInstances, string? Warning)> FetchVrchatVisitsAndInstancesAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        long? visits = null;
        long? instances = null;
        var errors = new List<string>();
        try
        {
            var (st, raw, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/visits", "GET", null, ct: ct).ConfigureAwait(false);
            if (st >= 200 && st < 300 && !string.IsNullOrWhiteSpace(raw) && long.TryParse(raw.Trim(), out long pv))
            {
                visits = pv;
            }
            else if (st < 200 || st >= 300)
            {
                errors.Add($"visits HTTP {st}");
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { errors.Add($"visits: {ex.Message}"); }

        try
        {
            // Official VRChat endpoint (matches src/api/instance.ts:117)
            var (st, raw, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/instances/count", "GET", null, ct: ct).ConfigureAwait(false);
            if (st >= 200 && st < 300 && !string.IsNullOrWhiteSpace(raw))
            {
                JToken parsed = JToken.Parse(raw);
                if (parsed is JObject io)
                {
                    instances = io.Value<long?>("instances") ?? io.Value<long?>("count");
                }
                else if (parsed.Type == JTokenType.Integer)
                {
                    instances = parsed.Value<long>();
                }
            }
            else if (st < 200 || st >= 300)
            {
                errors.Add($"instances/count HTTP {st}");
            }
        }
        catch (CloudUnauthorizedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { errors.Add($"instances/count: {ex.Message}"); }

        string? warning = errors.Count > 0 ? string.Join("；", errors) : null;
        return (visits, instances, warning);
    }

    public async Task<string> FetchVrchatConfigJsonAsync(DesktopConfig cfg, CancellationToken ct = default)
    {
        var (st, raw, _) = await ExecuteVrchatApiAsync(cfg, "https://api.vrchat.cloud/api/1/config", "GET", null, ct: ct).ConfigureAwait(false);
        if (st < 200 || st >= 300 || string.IsNullOrWhiteSpace(raw)) return "{}";
        try
        {
            return JToken.Parse(raw).ToString(Newtonsoft.Json.Formatting.Indented);
        }
        catch
        {
            return raw;
        }
    }
}

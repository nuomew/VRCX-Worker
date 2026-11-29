using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace VRCX.Agent.Core;

/// <summary>
/// Provides SHA-256 hashing and Bearer Sync Secret header attachment for VRCX.Agent HTTP API calls.
/// </summary>
public static class HmacSigner
{
    public static string Sha256Hex(string input)
    {
        return Sha256Hex(Encoding.UTF8.GetBytes(input ?? string.Empty));
    }

    public static string Sha256Hex(byte[] bytes)
    {
        byte[] hash = SHA256.HashData(bytes ?? Array.Empty<byte>());
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Validates and normalizes a Cloud Worker base URL, stripping any `#fragment`, `?query`,
    /// or trailing `/index.html` copied from a Web browser address bar before endpoint concatenation.
    /// </summary>
    public static bool TryNormalizeCloudUrl(string? rawUrl, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        string trimmed = (rawUrl ?? string.Empty).Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }
        try
        {
            var builder = new UriBuilder(uri)
            {
                Query = string.Empty,
                Fragment = string.Empty
            };
            string cleanPath = builder.Path.TrimEnd('/');
            if (cleanPath.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase))
            {
                cleanPath = cleanPath[..^"/index.html".Length];
                builder.Path = string.IsNullOrEmpty(cleanPath) ? "/" : cleanPath;
            }
            if ((builder.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && builder.Port == 443) ||
                (builder.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && builder.Port == 80))
            {
                builder.Port = -1;
            }
            normalizedUrl = builder.Uri.AbsoluteUri.TrimEnd('/');
            return !string.IsNullOrEmpty(normalizedUrl);
        }
        catch (UriFormatException)
        {
            normalizedUrl = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// Compares two Cloud Worker URLs by normalized origin (scheme + case-insensitive host + port).
    /// </summary>
    public static bool IsSameCloudOrigin(string? urlA, string? urlB)
    {
        if (!TryNormalizeCloudUrl(urlA, out string normA) ||
            !TryNormalizeCloudUrl(urlB, out string normB) ||
            !Uri.TryCreate(normA, UriKind.Absolute, out Uri? uriA) ||
            !Uri.TryCreate(normB, UriKind.Absolute, out Uri? uriB))
        {
            return false;
        }
        return string.Equals(uriA.Scheme, uriB.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uriA.Host, uriB.Host, StringComparison.OrdinalIgnoreCase) &&
               uriA.Port == uriB.Port;
    }

    public static bool IsHexString(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    /// <summary>
    /// Validates that a trimmed Sync Secret is either empty (open server) or strictly printable non-whitespace ASCII
    /// so outgoing HTTP Authorization headers never fail late with raw socket/header encoding exceptions.
    /// </summary>
    public static bool IsValidSyncSecret(string? rawSecret)
    {
        string secret = (rawSecret ?? string.Empty).Trim();
        for (int i = 0; i < secret.Length; i++)
        {
            char ch = secret[i];
            if (ch < 0x21 || ch > 0x7E)
            {
                return false;
            }
        }
        return true;
    }

    public static string ResolveDeviceId(AgentConfig config)
    {
        string deviceId = (config.DeviceId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(deviceId) || !IsValidSyncSecret(deviceId))
        {
            // Compute deterministic ASCII-safe fallback locally without mutating the caller's AgentConfig snapshot.
            string seed = $"{Environment.MachineName}:{Environment.UserName}";
            deviceId = "win-" + Sha256Hex(seed)[..12];
        }
        return deviceId;
    }

    /// <summary>
    /// Attaches ASCII-safe Bearer Sync Secret and X-Device-Id headers to outgoing Worker API calls.
    /// Human-readable UTF-8 device names are sent in the JSON body to avoid non-ASCII HTTP header errors on Windows.
    /// </summary>
    public static void ApplySyncAuthHeaders(HttpRequestMessage request, AgentConfig config)
    {
        string secret = (config.SyncSecret ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(secret))
        {
            if (!IsValidSyncSecret(secret))
            {
                throw new ArgumentException(AgentStrings.InvalidSyncSecretMessage, nameof(config));
            }
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }

        string deviceId = ResolveDeviceId(config);
        request.Headers.Remove("X-Device-Id");
        request.Headers.Add("X-Device-Id", deviceId);
    }
}

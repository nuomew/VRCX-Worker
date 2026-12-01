using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VRCX.Desktop.Shared;

public sealed class RssJsCacheMeta
{
    [JsonProperty("syncedAt")]
    public string SyncedAt { get; set; } = string.Empty;

    [JsonProperty("version")]
    public string Version { get; set; } = string.Empty;

    [JsonProperty("singleShot")]
    public bool SingleShot { get; set; }

    [JsonProperty("chunkKeys")]
    public List<string> ChunkKeys { get; set; } = new();

    [JsonProperty("updatedAt")]
    public string UpdatedAt { get; set; } = string.Empty;
}

/// <summary>
/// Atomic local cache for cloud-fetched RSS `.js` files (`manifest.js` + `chunk-*.js`).
/// Cloud remains the sole authoritative store; this cache lets `VRCX.Desktop` hydrate instantly
/// from pre-fetched chunks pulled by `VRCX.SyncPlugin` while checking cloud for incremental deltas.
/// </summary>
public sealed class RssJsLocalCache
{
    private const string RssJsMarker = "})(";
    private static readonly Regex SafeChunkKeyRegex = new(@"^[a-z0-9-]{1,48}$", RegexOptions.Compiled);

    public string CacheDirectory { get; }
    private readonly string _metaPath;
    private readonly string _manifestPath;
    private readonly object _lock = new();

    public RssJsLocalCache(string cacheDirectory)
    {
        CacheDirectory = cacheDirectory;
        Directory.CreateDirectory(CacheDirectory);
        _metaPath = Path.Combine(CacheDirectory, "cache-meta.json");
        _manifestPath = Path.Combine(CacheDirectory, "manifest.js");
    }

    public static bool IsSafeChunkKey(string? key)
    {
        return !string.IsNullOrWhiteSpace(key) && SafeChunkKeyRegex.IsMatch(key);
    }

    /// <summary>
    /// Extracts the JSON payload object from a VRCX Cloud RSS `.js` wrapper without evaluating JavaScript.
    /// </summary>
    public static (string Slot, JObject Payload) ParseRssJsPayload(string jsText)
    {
        if (string.IsNullOrWhiteSpace(jsText))
        {
            throw new FormatException("Empty RSS JS payload.");
        }
        int idx = jsText.IndexOf(RssJsMarker, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new FormatException("Unrecognized RSS JS wrapper format.");
        }
        string args = jsText.Substring(idx + RssJsMarker.Length).Trim();
        if (args.EndsWith(");", StringComparison.Ordinal))
        {
            args = args.Substring(0, args.Length - 2);
        }
        else if (args.EndsWith(")", StringComparison.Ordinal))
        {
            args = args.Substring(0, args.Length - 1);
        }
        using var stringReader = new StringReader($"[{args}]");
        using var jsonReader = new JsonTextReader(stringReader) { DateParseHandling = DateParseHandling.None };
        JArray arr = JArray.Load(jsonReader);
        if (arr.Count < 2 || arr[0]?.Type != JTokenType.String || arr[1] is not JObject obj)
        {
            throw new FormatException("Malformed RSS JS arguments.");
        }
        return (arr[0]!.Value<string>() ?? string.Empty, obj);
    }

    public RssJsCacheMeta LoadMeta()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_metaPath))
                {
                    return new RssJsCacheMeta();
                }
                string text = File.ReadAllText(_metaPath, Encoding.UTF8);
                return JsonConvert.DeserializeObject<RssJsCacheMeta>(text) ?? new RssJsCacheMeta();
            }
            catch
            {
                return new RssJsCacheMeta();
            }
        }
    }

    public void SaveManifestAndMeta(string manifestJs, RssJsCacheMeta meta)
    {
        lock (_lock)
        {
            AtomicWriteText(_manifestPath, manifestJs);
            meta.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
            AtomicWriteText(_metaPath, JsonConvert.SerializeObject(meta, Formatting.Indented));
        }
    }

    public void SaveChunkJs(string chunkKey, string chunkJs)
    {
        if (!IsSafeChunkKey(chunkKey))
        {
            throw new ArgumentException($"Invalid RSS chunk key: {chunkKey}", nameof(chunkKey));
        }
        lock (_lock)
        {
            AtomicWriteText(GetChunkFilePath(chunkKey), chunkJs);
        }
    }

    public void PruneStaleChunks(IEnumerable<string> activeChunkKeys)
    {
        var activeSet = new HashSet<string>(activeChunkKeys.Where(IsSafeChunkKey), StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (string file in Directory.EnumerateFiles(CacheDirectory, "chunk-*.js"))
            {
                string fileName = Path.GetFileNameWithoutExtension(file);
                string key = fileName.StartsWith("chunk-", StringComparison.Ordinal)
                    ? fileName.Substring("chunk-".Length)
                    : string.Empty;
                if (!activeSet.Contains(key))
                {
                    try { File.Delete(file); } catch { /* ignore */ }
                }
            }
        }
    }

    public bool HasManifestJs()
    {
        lock (_lock)
        {
            try
            {
                var fi = new FileInfo(_manifestPath);
                return fi.Exists && fi.Length > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool HasChunkJs(string chunkKey)
    {
        if (!IsSafeChunkKey(chunkKey))
        {
            return false;
        }
        lock (_lock)
        {
            try
            {
                var fi = new FileInfo(GetChunkFilePath(chunkKey));
                return fi.Exists && fi.Length > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TryReadManifestJs(out string manifestJs)
    {
        lock (_lock)
        {
            if (File.Exists(_manifestPath))
            {
                manifestJs = File.ReadAllText(_manifestPath, Encoding.UTF8);
                return !string.IsNullOrWhiteSpace(manifestJs);
            }
            manifestJs = string.Empty;
            return false;
        }
    }

    public bool TryReadChunkJs(string chunkKey, out string chunkJs)
    {
        chunkJs = string.Empty;
        if (!IsSafeChunkKey(chunkKey))
        {
            return false;
        }
        lock (_lock)
        {
            string path = GetChunkFilePath(chunkKey);
            if (!File.Exists(path))
            {
                return false;
            }
            chunkJs = File.ReadAllText(path, Encoding.UTF8);
            return !string.IsNullOrWhiteSpace(chunkJs);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            foreach (string file in Directory.EnumerateFiles(CacheDirectory, "*.js"))
            {
                try { File.Delete(file); } catch { /* ignore */ }
            }
            try { if (File.Exists(_metaPath)) File.Delete(_metaPath); } catch { /* ignore */ }
        }
    }

    private string GetChunkFilePath(string chunkKey) => Path.Combine(CacheDirectory, $"chunk-{chunkKey}.js");

    private static void AtomicWriteText(string targetPath, string content)
    {
        string tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            throw;
        }
    }
}

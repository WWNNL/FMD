using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FMD.Services;

/// <summary>
/// 加载器版本列表获取。数据源对齐 PCL：
/// Forge → BMCLAPI forge/minecraft/{mc}；NeoForge → 官方 maven API；
/// Fabric → meta.fabricmc.net；LiteLoader → dl.liteloader.com；Quilt → meta.quiltmc.org。
/// </summary>
public class LoaderVersionClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    // ── 每日缓存：version_cache.json（与 CacheStore 同目录约定），同日命中不重新联网 ──
    private readonly string _cachePath = Path.Combine(AppContext.BaseDirectory, "Data", "version_cache.json");
    private readonly Dictionary<string, CachedVersionList> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheLock = new();

    /// <summary>单条缓存：抓取日期 + 数据。</summary>
    public sealed class CachedVersionList
    {
        public string Date { get; set; } = "";   // yyyy-MM-dd
        public List<string> Data { get; set; } = [];
    }

    public LoaderVersionClient() => LoadCache();

    private void LoadCache()
    {
        lock (_cacheLock)
        {
            try
            {
                if (!File.Exists(_cachePath)) return;
                var dict = JsonSerializer.Deserialize<Dictionary<string, CachedVersionList>>(File.ReadAllText(_cachePath));
                if (dict != null)
                    foreach (var kv in dict) _cache[kv.Key] = kv.Value;
            }
            catch { /* 缓存损坏则忽略，重新联网获取 */ }
        }
    }

    private void SaveCache()
    {
        lock (_cacheLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                File.WriteAllText(_cachePath, JsonSerializer.Serialize(_cache, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* 缓存写入失败不影响主流程 */ }
        }
    }

    /// <summary>取当日缓存；无则联网获取并写缓存；联网失败时回退过期缓存。</summary>
    private async Task<List<string>> GetOrFetchAsync(string key, Func<Task<List<string>>> fetch)
    {
        lock (_cacheLock)
            if (_cache.TryGetValue(key, out var entry) && entry.Date == DateTime.Now.ToString("yyyy-MM-dd"))
                return entry.Data;
        try
        {
            var result = await fetch();
            lock (_cacheLock)
                _cache[key] = new CachedVersionList { Date = DateTime.Now.ToString("yyyy-MM-dd"), Data = result };
            SaveCache();
            return result;
        }
        catch
        {
            lock (_cacheLock)
                if (_cache.TryGetValue(key, out var stale)) return stale.Data;
            throw;
        }
    }

    /// <summary>获取指定 MC 版本 + 加载器的版本号列表（降序，每日缓存）。失败抛出异常。</summary>
    public async Task<List<string>> GetVersionsAsync(string loader, string mcVersion)
    {
        return loader.ToLowerInvariant() switch
        {
            "forge" => await GetOrFetchAsync($"forge:{mcVersion}", () => GetForgeVersionsAsync(mcVersion)),
            "neoforge" => await GetOrFetchAsync($"neoforge:{mcVersion}", () => GetNeoForgeVersionsAsync(mcVersion)),
            "fabric" => await GetOrFetchAsync("fabric", GetFabricVersionsAsync),
            "quilt" => await GetOrFetchAsync("quilt", GetQuiltVersionsAsync),
            "liteloader" => await GetOrFetchAsync($"liteloader:{mcVersion}", () => GetLiteLoaderVersionsAsync(mcVersion)),
            _ => [],
        };
    }

    /// <summary>MC 版本清单（每日缓存）：官方源（PCL 同款 launchermeta），失败回退 piston-meta。仅取正式版，降序。</summary>
    public Task<List<string>> GetMcVersionsAsync() => GetOrFetchAsync("mc", FetchMcVersionsAsync);

    private async Task<List<string>> FetchMcVersionsAsync()
    {
        string json;
        try
        {
            json = await Http.GetStringAsync("https://launchermeta.mojang.com/mc/game/version_manifest.json");
        }
        catch
        {
            json = await Http.GetStringAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");
        }
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("versions", out var versionsArr)) return [];
        var releases = new List<string>();
        foreach (var token in versionsArr.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Object) continue;
            if (!token.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() != "release") continue;
            if (token.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                releases.Add(id.GetString()!);
        }
        return SortDesc(releases);
    }

    /// <summary>Forge：BMCLAPI（与 PCL 相同）。mc 中的 "-" 换成 "_"（兼容 1.7.10-pre4 等）。</summary>
    private async Task<List<string>> GetForgeVersionsAsync(string mc)
    {
        var json = await Http.GetStringAsync($"https://bmclapi2.bangbang93.com/forge/minecraft/{mc.Replace("-", "_")}");
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        foreach (var token in doc.RootElement.EnumerateArray())
            if (token.ValueKind == JsonValueKind.Object && token.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                versions.Add(v.GetString()!);
        return SortDesc(versions);
    }

    /// <summary>
    /// NeoForge：BMCLAPI 镜像（与 PCL 默认源相同，两个包名：新 neoforge / 旧 forge 1.20.1-47.1.x）。
    /// 返回结果按版本号 → MC 版本映射过滤（20.4.x → 1.20.4，21.1.x → 1.21.1，Major ≥ 24 → 26.1.0 等）。
    /// </summary>
    private async Task<List<string>> GetNeoForgeVersionsAsync(string mc)
    {
        var names = new List<string>();
        foreach (var artifact in new[] { "neoforge", "forge" })
        {
            var json = await Http.GetStringAsync(
                $"https://bmclapi2.bangbang93.com/neoforge/meta/api/maven/details/releases/net/neoforged/{artifact}");
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("files", out var files)) continue;
            foreach (var token in files.EnumerateArray())
            {
                if (token.ValueKind != JsonValueKind.Object || !token.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) continue;
                var name = n.GetString()!;
                // 只保留版本号形态的条目（过滤 maven-metadata.xml 等，与 PCL 的正则过滤一致）
                if (Regex.IsMatch(name, @"^\d+\..+\.\d+"))
                    names.Add(name);
            }
        }
        // 47.1.82 在 PCL 中被显式排除（列表存在但不可下载）
        return SortDesc(names.Where(n => n != "47.1.82" && NeoForgeInherit(n) == mc).Distinct());
    }

    /// <summary>NeoForge API 版本名 → MC 版本映射（与 PCL 的 DlNeoForgeListEntry 构造逻辑一致）。</summary>
    private static string? NeoForgeInherit(string apiName)
    {
        if (apiName.Contains("1.20.1")) return "1.20.1";        // 1.20.1-47.1.99（Legacy）
        if (apiName.StartsWith("0.")) return null;              // 0.25w14craftmine.3-beta 等特殊版本
        var main = apiName.Split('-')[0];                       // 20.4.30 / 26.1.0.0
        var segs = main.Split('.');
        if (segs.Length < 2 || !int.TryParse(segs[0], out var major)) return null;
        var inherit = major >= 24
            ? string.Join('.', segs.Take(3))                    // 26.1.0.0 → 26.1.0
            : $"1.{major}.{segs[1]}";                           // 20.4.30 → 1.20.4
        if (inherit.EndsWith(".0")) inherit = inherit[..^2];    // 1.21.0 → 1.21
        return inherit;
    }

    /// <summary>Fabric：meta.fabricmc.net（与 PCL 相同），取 loader 数组的 version，稳定版优先。</summary>
    private async Task<List<string>> GetFabricVersionsAsync()
    {
        var json = await Http.GetStringAsync("https://meta.fabricmc.net/v2/versions");
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("loader", out var loaderArr)) return [];
        var stable = new List<string>();
        var unstable = new List<string>();
        foreach (var token in loaderArr.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Object || !token.TryGetProperty("version", out var v)) continue;
            var version = v.GetString();
            if (string.IsNullOrEmpty(version)) continue;
            var isStable = !token.TryGetProperty("stable", out var s) || s.ValueKind != JsonValueKind.False;
            if (isStable) stable.Add(version); else unstable.Add(version);
        }
        return SortDesc(stable).Concat(SortDesc(unstable)).ToList();
    }

    /// <summary>Quilt：官方 meta API（PCL 无 Quilt 安装列表，采用其官方源）。强制 HTTP/1.1：该站点在 HTTP/2 下响应极慢。</summary>
    private async Task<List<string>> GetQuiltVersionsAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://meta.quiltmc.org/v3/versions/loader")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var resp = await Http.SendAsync(req);
        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var versions = new List<string>();
        var root = doc.RootElement;
        // 返回形状为 [{ "version": "0.21.0", ... }]
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var token in root.EnumerateArray())
                if (token.ValueKind == JsonValueKind.Object && token.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                    versions.Add(v.GetString()!);
        }
        return SortDesc(versions);
    }

    /// <summary>LiteLoader：官方列表（与 PCL 相同），versions 的 key 即 MC 版本，过滤出与所选 MC 匹配的项。</summary>
    private async Task<List<string>> GetLiteLoaderVersionsAsync(string mc)
    {
        var json = await Http.GetStringAsync("https://dl.liteloader.com/versions/versions.json");
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("versions", out var versionsObj)) return [];
        var versions = new List<string>();
        foreach (var prop in versionsObj.EnumerateObject())
            if (prop.Name == mc)
                versions.Add(prop.Name);
        return SortDesc(versions);
    }

    /// <summary>按数字段降序排序版本号（47.3.0 > 47.2.0 > 21.1.247）。</summary>
    private static List<string> SortDesc(IEnumerable<string> versions)
        => versions.OrderByDescending(VersionKey).ToList();

    /// <summary>
    /// 提取最后一个「数字.数字.数字」段的前三段作为排序键。
    /// 兼容 legacy 命名（1.20.1-47.1.5 → 47.1.5）与普通版本号（26.1.0.0-alpha → 26.1.0）。
    /// </summary>
    private static long VersionKey(string v)
    {
        var matches = Regex.Matches(v, @"\d+(?:\.\d+)+");
        if (matches.Count == 0) return 0;
        var m = Regex.Match(matches[^1].Value, @"^(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return 0;
        long major = long.Parse(m.Groups[1].Value);
        long minor = m.Groups[2].Success ? long.Parse(m.Groups[2].Value) : 0;
        long build = m.Groups[3].Success ? long.Parse(m.Groups[3].Value) : 0;
        return major * 1000000 + minor * 1000 + build;
    }
}

using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FMD.Models;

namespace FMD.Services;

public class ModrinthClient
{
    private readonly HttpClient _http;
    private readonly CacheStore? _cache;
    private const string BaseUrl = "https://api.modrinth.com/v2";
    private static readonly TimeSpan RequestDelay = TimeSpan.FromMilliseconds(50);
    private const int BatchChunkSize = 100; // 每次最多发 100 个 SHA1

    /// <summary>本次会话累计的缓存命中项数（指纹 + 项目合计）。</summary>
    public int CacheHits { get; private set; }

    /// <summary>本次会话累计发起的网络 HTTP 请求数。</summary>
    public int NetworkQueries { get; private set; }

    public ModrinthClient(bool verbose = true, CacheStore? cache = null)
    {
        _http = new HttpClient();
        _http.DefaultRequestHeaders.Add("User-Agent", "FMD/1.0 (ModDependencyAnalyzer)");
        _http.Timeout = TimeSpan.FromSeconds(60);
        _cache = cache;
    }

    /// <summary>重置本次会话的统计计数（在每次 AnalyzeAsync 开始时调用）。</summary>
    public void ResetStats()
    {
        CacheHits = 0;
        NetworkQueries = 0;
    }

    /// <summary>
    /// 批量查询 SHA1，一次请求（或按 chunk 分几次）。
    /// 返回 SHA1 → VersionFile 的字典。
    /// </summary>
    public async Task<Dictionary<string, ModrinthVersionFile>> LookupBySha1BatchAsync(List<string> sha1s)
    {
        var result = new Dictionary<string, ModrinthVersionFile>();
        var toQuery = new List<string>();

        // 1. 先查缓存，命中跳过
        foreach (var sha1 in sha1s)
        {
            var cached = _cache?.TryGetVersionFile(sha1);
            if (cached != null)
            {
                result[sha1] = cached;
                CacheHits++;
            }
            else
            {
                toQuery.Add(sha1);
            }
        }

        if (toQuery.Count == 0)
        {
            Console.WriteLine($"[Cache] Hit {result.Count}/{sha1s.Count} (full)");
            return result;
        }
        Console.WriteLine($"[Cache] Hit {result.Count}/{sha1s.Count}, querying {toQuery.Count} from Modrinth");

        // 2. 未命中部分走网络
        for (int i = 0; i < toQuery.Count; i += BatchChunkSize)
        {
            var chunk = toQuery.Skip(i).Take(BatchChunkSize).ToList();
            var chunkResult = await LookupChunkAsync(chunk);
            foreach (var kv in chunkResult)
            {
                result[kv.Key] = kv.Value;
                _cache?.PutVersionFile(kv.Key, kv.Value);
            }
            await Task.Delay(RequestDelay);
        }

        return result;
    }

    private async Task<Dictionary<string, ModrinthVersionFile>> LookupChunkAsync(List<string> sha1s)
    {
        var result = new Dictionary<string, ModrinthVersionFile>();
        if (sha1s.Count == 0) return result;

        var hashes = sha1s.Select(s => s).ToList(); // unprefixed
        var body = JsonSerializer.Serialize(new { hashes, algorithm = "sha1" });
        var content = new StringContent(body, Encoding.UTF8, "application/json");

        try
        {
            NetworkQueries++;
            var response = await _http.PostAsync($"{BaseUrl}/version_files", content);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode || responseBody == "{}" || responseBody == "[]")
                return result;

            var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(responseBody);
            if (dict == null) return result;

            foreach (var sha1 in sha1s)
            {
                if (dict.TryGetValue(sha1, out var element) && element.ValueKind != JsonValueKind.Null)
                {
                    var file = element.Deserialize<ModrinthVersionFile>();
                    if (file != null) result[sha1] = file;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [API] Batch lookup error: {ex.Message}");
        }

        return result;
    }

    /// <summary>
    /// 批量获取项目信息。
    /// </summary>
    public async Task<Dictionary<string, ModrinthProject>> GetProjectsBatchAsync(List<string> projectIds)
    {
        var result = new Dictionary<string, ModrinthProject>();
        if (projectIds.Count == 0) return result;

        // 去重
        projectIds = projectIds.Distinct().ToList();

        // 1. 先查缓存
        var toQuery = new List<string>();
        foreach (var id in projectIds)
        {
            var cached = _cache?.TryGetProject(id);
            if (cached != null)
            {
                cached.Id = id;
                result[id] = cached;
                CacheHits++;
            }
            else
            {
                toQuery.Add(id);
            }
        }
        if (toQuery.Count == 0) return result;

        // 2. 未命中部分走网络
        for (int i = 0; i < toQuery.Count; i += BatchChunkSize)
        {
            var chunk = toQuery.Skip(i).Take(BatchChunkSize).ToList();
            var idsParam = string.Join("\",\"", chunk);
            var url = $"{BaseUrl}/projects?ids=[\"{idsParam}\"]";

            await Task.Delay(RequestDelay);
            try
            {
                NetworkQueries++;
                var response = await _http.GetAsync(url);
                if (!response.IsSuccessStatusCode) continue;

                var projects = await response.Content.ReadFromJsonAsync<List<ModrinthProject>>();
                if (projects != null)
                {
                    var fetched = new List<ModrinthProject>();
                    foreach (var p in projects)
                    {
                        result[p.Id] = p;
                        fetched.Add(p);
                    }
                    _cache?.PutProjects(fetched);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  [API] Batch projects error: {ex.Message}");
            }
        }

        return result;
    }

    /// <summary>
    /// 按 slug（或 project ID）查找单个项目。SHA1 未命中时的兜底方案。
    /// </summary>
    public async Task<ModrinthProject?> TryGetProjectBySlugAsync(string slug)
    {
        // 正缓存命中
        var cached = _cache?.TryGetProject(slug);
        if (cached != null)
        {
            CacheHits++;
            cached.Id = cached.Id.Length > 0 ? cached.Id : slug;
            return cached;
        }

        // 负缓存命中：该 slug 已确认 Modrinth 上不存在，直接返回 null（不发请求）
        if (_cache != null && _cache.IsMissingSlug(slug))
        {
            CacheHits++;
            return null;
        }

        try
        {
            NetworkQueries++;
            var response = await _http.GetAsync($"{BaseUrl}/project/{Uri.EscapeDataString(slug)}");
            if (!response.IsSuccessStatusCode)
            {
                // 404/其他：写入负缓存，避免重复请求
                _cache?.MarkSlugMissing(slug);
                return null;
            }
            var proj = await response.Content.ReadFromJsonAsync<ModrinthProject>();
            if (proj != null) _cache?.PutProject(proj);
            return proj;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [API] Slug lookup '{slug}' error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 获取项目在指定 MC 版本 + 加载器下的版本列表（按发布时间降序）。
    /// 用于展开缺失前置的"依赖的依赖"。
    /// </summary>
    public async Task<List<ModrinthVersion>> GetVersionsByProjectAsync(string projectId, string mcVersion, string loader)
    {
        var url = $"{BaseUrl}/project/{Uri.EscapeDataString(projectId)}/version" +
                  $"?game_versions=[\"{Uri.EscapeDataString(mcVersion)}\"]" +
                  $"&loaders=[\"{Uri.EscapeDataString(loader.ToLowerInvariant())}\"]";
        try
        {
            NetworkQueries++;
            var response = await _http.GetAsync(url);
            if (!response.IsSuccessStatusCode) return [];
            var versions = await response.Content.ReadFromJsonAsync<List<ModrinthVersion>>();
            return (versions ?? [])
                .OrderByDescending(v => v.DatePublished)
                .ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [API] Project versions '{projectId}' error: {ex.Message}");
            return [];
        }
    }

    /// <summary>并发按 slug 查项目，最大并发数由 MaxParallelism 控制（默认 8）。</summary>
    public async Task<List<ModrinthProject?>> TryGetProjectsBySlugBatchAsync(IEnumerable<string> slugs, int maxParallel = 8)
    {
        var list = slugs.ToList();
        var results = new ModrinthProject?[list.Count];
        using var semaphore = new SemaphoreSlim(maxParallel);
        var tasks = new List<Task>();
        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync();
                try { results[idx] = await TryGetProjectBySlugAsync(list[idx]); }
                finally { semaphore.Release(); }
            }));
        }
        await Task.WhenAll(tasks);
        return results.ToList();
    }
}

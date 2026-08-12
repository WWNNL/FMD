using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FMD.Models;

namespace FMD.Services;

public class ModrinthClient
{
    private readonly HttpClient _http;
    private const string BaseUrl = "https://api.modrinth.com/v2";
    private static readonly TimeSpan RequestDelay = TimeSpan.FromMilliseconds(50);
    private const int BatchChunkSize = 100; // 每次最多发 100 个 SHA1

    public ModrinthClient(bool verbose = true)
    {
        _http = new HttpClient();
        _http.DefaultRequestHeaders.Add("User-Agent", "FMD/1.0 (ModDependencyAnalyzer)");
        _http.Timeout = TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// 批量查询 SHA1，一次请求（或按 chunk 分几次）。
    /// 返回 SHA1 → VersionFile 的字典。
    /// </summary>
    public async Task<Dictionary<string, ModrinthVersionFile>> LookupBySha1BatchAsync(List<string> sha1s)
    {
        var result = new Dictionary<string, ModrinthVersionFile>();

        // 分 chunk 避免单次请求过大
        for (int i = 0; i < sha1s.Count; i += BatchChunkSize)
        {
            var chunk = sha1s.Skip(i).Take(BatchChunkSize).ToList();
            var chunkResult = await LookupChunkAsync(chunk);
            foreach (var kv in chunkResult)
                result[kv.Key] = kv.Value;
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

        for (int i = 0; i < projectIds.Count; i += BatchChunkSize)
        {
            var chunk = projectIds.Skip(i).Take(BatchChunkSize).ToList();
            var idsParam = string.Join("\",\"", chunk);
            var url = $"{BaseUrl}/projects?ids=[\"{idsParam}\"]";

            await Task.Delay(RequestDelay);
            try
            {
                var response = await _http.GetAsync(url);
                if (!response.IsSuccessStatusCode) continue;

                var projects = await response.Content.ReadFromJsonAsync<List<ModrinthProject>>();
                if (projects != null)
                    foreach (var p in projects)
                        result[p.Id] = p;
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
        try
        {
            await Task.Delay(RequestDelay);
            var response = await _http.GetAsync($"{BaseUrl}/project/{Uri.EscapeDataString(slug)}");
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<ModrinthProject>();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [API] Slug lookup '{slug}' error: {ex.Message}");
            return null;
        }
    }
}

using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace FMD.Services;

/// <summary>
/// CurseForge API v3 客户端。
/// 仅在用户配置 API KEY 时启用，作为 Modrinth 未命中时的兜底。
/// </summary>
public class CurseForgeClient
{
    private readonly HttpClient _http;
    private const string BaseUrl = "https://api.curseforge.com/v1";
    private static readonly TimeSpan RequestDelay = TimeSpan.FromMilliseconds(200);
    private string? _apiKey;

    /// <summary>本次会话累计的网络请求数。</summary>
    public int NetworkQueries { get; private set; }

    /// <summary>当前是否启用（有 KEY）。</summary>
    public bool Enabled => !string.IsNullOrEmpty(_apiKey);

    public CurseForgeClient()
    {
        _http = new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(60);
    }

    /// <summary>设置 API KEY。需要在首次请求前调用。</summary>
    public void SetApiKey(string apiKey)
    {
        _apiKey = apiKey;
    }

    /// <summary>
    /// 轻量测试连接：调用 GET /games（不消耗显著配额）。
    /// 返回 true 表示 KEY 有效。
    /// </summary>
    public async Task<bool> TestConnectionAsync()
    {
        if (string.IsNullOrEmpty(_apiKey)) return false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/games");
            req.Headers.Add("x-api-key", _apiKey);
            var resp = await _http.SendAsync(req);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 按指纹（CF murmur2 hash）查文件。
    /// 使用官方接口 POST /v1/fingerprints/432（432 = Minecraft gameId）。
    /// 返回 fingerprint → CfFile 字典。
    /// </summary>
    public async Task<Dictionary<uint, CfFile>> GetFilesByFingerprintAsync(IEnumerable<uint> fingerprints)
    {
        var result = new Dictionary<uint, CfFile>();
        if (!Enabled) return result;

        var fpList = fingerprints.Distinct().ToList();
        if (fpList.Count == 0) return result;

        try
        {
            await Task.Delay(RequestDelay);
            NetworkQueries++;
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/fingerprints/432");
            req.Headers.Add("x-api-key", _apiKey);
            req.Content = JsonContent.Create(new { fingerprints = fpList });

            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return result;

            var body = await resp.Content.ReadFromJsonAsync<CfFingerprintResponse>();
            foreach (var match in body?.Data?.ExactMatches ?? [])
            {
                if (match.File is { Fingerprint: not null } file)
                    result[file.Fingerprint.Value] = file;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [CF API] Fingerprint lookup error: {ex.Message}");
        }

        return result;
    }

    /// <summary>
    /// 计算 CurseForge 文件指纹：先移除空白字节（tab/换行/回车/空格），
    /// 再对剩余字节计算 MurmurHash2（种子 1）。与 PCL2 实现一致。
    /// </summary>
    public static uint ComputeCurseForgeHash(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        using var ms = new MemoryStream();
        int b;
        while ((b = fs.ReadByte()) != -1)
        {
            // 跳过空白字节（CF 文件存储时可能规范化换行符）
            if (b is 9 or 10 or 13 or 32) continue;
            ms.WriteByte((byte)b);
        }
        return MurmurHash2(ms.ToArray(), 1);
    }

    /// <summary>MurmurHash2（32 位，与 CurseForge 官方实现一致）。</summary>
    public static uint MurmurHash2(byte[] data, uint seed)
    {
        const uint m = 0x5BD1E995;
        int length = data.Length;
        uint h = seed ^ (uint)length;
        int i = 0;
        for (; i <= length - 4; i += 4)
        {
            uint k = (uint)(data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24);
            k *= m;
            k ^= k >> 24;
            k *= m;
            h *= m;
            h ^= k;
        }
        switch (length - i)
        {
            case 3:
                h ^= (uint)(data[i] | data[i + 1] << 8);
                h ^= (uint)(data[i + 2] << 16);
                h *= m;
                break;
            case 2:
                h ^= (uint)(data[i] | data[i + 1] << 8);
                h *= m;
                break;
            case 1:
                h ^= data[i];
                h *= m;
                break;
        }
        h ^= h >> 13;
        h *= m;
        h ^= h >> 15;
        return h;
    }

    /// <summary>
    /// 按 CF 项目 ID 查项目元数据（名字、slug、iconUrl）。
    /// PCL2 使用 POST /v1/mods 携带 modIds。
    /// </summary>
    public async Task<Dictionary<int, CfMod>> GetModsAsync(IEnumerable<int> modIds)
    {
        var result = new Dictionary<int, CfMod>();
        if (!Enabled) return result;

        var ids = modIds.Distinct().ToList();
        if (ids.Count == 0) return result;

        try
        {
            await Task.Delay(RequestDelay);
            NetworkQueries++;
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/mods");
            req.Headers.Add("x-api-key", _apiKey);
            req.Content = JsonContent.Create(new { modIds = ids });
            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return result;

            var body = await resp.Content.ReadFromJsonAsync<CfModsResponse>();
            if (body?.Data != null)
                foreach (var mod in body.Data)
                    result[mod.Id] = mod;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [CF API] GetMods error: {ex.Message}");
        }

        return result;
    }

    /// <summary>
    /// 按 CF 文件 ID 查文件详情（含依赖列表）。
    /// </summary>
    public async Task<Dictionary<int, CfFile>> GetFilesAsync(IEnumerable<int> fileIds)
    {
        var result = new Dictionary<int, CfFile>();
        if (!Enabled) return result;

        var ids = fileIds.Distinct().ToList();
        if (ids.Count == 0) return result;

        try
        {
            await Task.Delay(RequestDelay);
            NetworkQueries++;
            var idsParam = string.Join(",", ids);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/mods/files?fileIds={idsParam}");
            req.Headers.Add("x-api-key", _apiKey);
            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return result;

            var body = await resp.Content.ReadFromJsonAsync<CfFilesResponse>();
            if (body?.Data != null)
                foreach (var f in body.Data)
                    result[f.Id] = f;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [CF API] GetFiles error: {ex.Message}");
        }

        return result;
    }
}

// ── CF API 响应模型 ──

public class CfMod
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("gameId")]
    public int GameId { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("slug")]
    public string Slug { get; set; } = "";

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("logo")]
    public CfAsset? Logo { get; set; }
}

public class CfFile
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("modId")]
    public int ModId { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    [JsonPropertyName("fileFingerprint")]
    public uint? Fingerprint { get; set; }

    /// <summary>CF 文件的依赖（每个元素是 modId）</summary>
    [JsonPropertyName("dependencies")]
    public List<CfDependency>? Dependencies { get; set; }

    /// <summary>游戏版本列表（["1.20.1", "1.20.2"]）</summary>
    [JsonPropertyName("gameVersions")]
    public List<string>? GameVersions { get; set; }

    /// <summary>loaders 列表（forge/fabric/neoforge）</summary>
    [JsonPropertyName("sortableGameVersions")]
    public List<CfSortableGameVersion>? SortableGameVersions { get; set; }
}

public class CfDependency
{
    [JsonPropertyName("modId")]
    public int ModId { get; set; }

    /// <summary>CF relationType 整数：1=EmbeddedLibrary 2=OptionalDependency 3=RequiredDependency 4=Tool 5=Incompatible 6=Include</summary>
    [JsonPropertyName("relationType")]
    public int RelationType { get; set; }

    /// <summary>是否为强制依赖（requiredDependency）。</summary>
    public bool IsRequired => RelationType == 3;
}

public class CfAsset
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("thumbnailUrl")]
    public string? ThumbnailUrl { get; set; }
}

public class CfSortableGameVersion
{
    [JsonPropertyName("gameVersion")]
    public string? GameVersion { get; set; }

    [JsonPropertyName("gameVersionName")]
    public string? GameVersionName { get; set; }

    /// <summary>1=游戏版本 2=ModLoader 3=Java 版本等</summary>
    [JsonPropertyName("gameVersionTypeId")]
    public int GameVersionTypeId { get; set; }
}

public class CfModsResponse
{
    [JsonPropertyName("data")]
    public List<CfMod>? Data { get; set; }
}

public class CfFilesResponse
{
    [JsonPropertyName("data")]
    public List<CfFile>? Data { get; set; }
}

public class CfFingerprintResponse
{
    [JsonPropertyName("data")]
    public CfFingerprintData? Data { get; set; }
}

public class CfFingerprintData
{
    [JsonPropertyName("exactMatches")]
    public List<CfFingerprintMatch>? ExactMatches { get; set; }

    [JsonPropertyName("partialMatches")]
    public List<CfFingerprintMatch>? PartialMatches { get; set; }
}

public class CfFingerprintMatch
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("file")]
    public CfFile? File { get; set; }
}
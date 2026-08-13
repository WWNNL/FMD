using System.Text.Json;
using System.Text.Json.Serialization;
using FMD.Models;

namespace FMD.Services;

/// <summary>
/// 本地元数据缓存：指纹 → 项目、依赖信息。
/// 写入 Data/cache.json，线程安全（lock）。
/// 24h 后视为过期，后台异步刷新（不阻塞当前分析）。
/// </summary>
public class CacheStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private CacheData _data = new();
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    public CacheStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppContext.BaseDirectory, "Data", "cache.json");
    }

    public string FilePath => _path;

    /// <summary>加载缓存文件（不存在或损坏则返回空缓存）。</summary>
    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_path)) return;
                var json = File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize<CacheData>(json);
                if (loaded != null) _data = loaded;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Cache] Load failed: {ex.Message}");
                _data = new CacheData();
            }
        }
    }

    /// <summary>写回磁盘（线程安全）。</summary>
    public void Save()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                };
                File.WriteAllText(_path, JsonSerializer.Serialize(_data, options), System.Text.Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Cache] Save failed: {ex.Message}");
            }
        }
    }

    /// <summary>查询指纹对应的版本信息（命中且未过期返回完整 ModrinthVersionFile）。</summary>
    public ModrinthVersionFile? TryGetVersionFile(string sha1)
    {
        lock (_lock)
        {
            if (_data.Fingerprints.TryGetValue(sha1, out var entry) && !IsStale(entry.LastFetched))
                return entry.ToVersionFile();
            return null;
        }
    }

    /// <summary>记录完整指纹 → 版本信息。</summary>
    public void PutVersionFile(string sha1, ModrinthVersionFile vf)
    {
        lock (_lock)
        {
            _data.Fingerprints[sha1] = new CacheEntry
            {
                ProjectId = vf.ProjectId,
                VersionNumber = vf.VersionNumber,
                GameVersions = vf.GameVersions,
                Loaders = vf.Loaders,
                Dependencies = vf.Dependencies?
                    .Where(d => !string.IsNullOrEmpty(d.ProjectId))
                    .Select(d => new CacheDependency
                    {
                        ProjectId = d.ProjectId!,
                        DependencyType = d.DependencyType
                }).ToList(),
                LastFetched = DateTime.UtcNow.ToString("o")
            };
        }
    }

    /// <summary>查询项目缓存（未命中返回 null，过期不影响命中——保留旧值供刷新比对）。</summary>
    public ModrinthProject? TryGetProject(string projectId)
    {
        lock (_lock)
        {
            return _data.Projects.TryGetValue(projectId, out var entry) ? entry.ToProject() : null;
        }
    }

    /// <summary>查询负缓存：该 slug 是否已被确认在 Modrinth 上不存在。</summary>
    public bool IsMissingSlug(string slug)
    {
        lock (_lock)
        {
            return _data.MissingSlugs.Contains(slug);
        }
    }

    /// <summary>记录负缓存：slug 在 Modrinth 上不存在。</summary>
    public void MarkSlugMissing(string slug)
    {
        lock (_lock)
        {
            _data.MissingSlugs.Add(slug);
        }
    }

    /// <summary>记录项目信息。</summary>
    public void PutProject(ModrinthProject project)
    {
        if (string.IsNullOrEmpty(project.Id)) return;
        lock (_lock)
        {
            _data.Projects[project.Id] = CacheProject.FromProject(project);
        }
    }

    /// <summary>批量写入项目（线程安全，一次加锁）。</summary>
    public void PutProjects(IEnumerable<ModrinthProject> projects)
    {
        lock (_lock)
        {
            foreach (var p in projects)
                if (!string.IsNullOrEmpty(p.Id))
                    _data.Projects[p.Id] = CacheProject.FromProject(p);
        }
    }

    /// <summary>遍历所有过期条目（用于后台刷新）。</summary>
    public List<string> GetStaleProjectIds()
    {
        lock (_lock)
        {
            var stale = new List<string>();
            foreach (var (id, entry) in _data.Projects)
                if (IsStale(entry.LastFetched))
                    stale.Add(id);
            return stale;
        }
    }

    // ── CF 缓存（去掉 CF KEY 后依然可用）──

    /// <summary>查询 CF 指纹缓存（murmur2 → CfFile），未命中或过期返回 null。</summary>
    public CfFile? TryGetCfFile(uint cfHash)
    {
        lock (_lock)
        {
            var key = cfHash.ToString();
            return _data.CfFingerprints.TryGetValue(key, out var entry) && !IsStale(entry.LastFetched)
                ? entry.ToCfFile()
                : null;
        }
    }

    /// <summary>记录 CF 指纹 → CfFile。</summary>
    public void PutCfFile(uint cfHash, CfFile file)
    {
        lock (_lock)
        {
            _data.CfFingerprints[cfHash.ToString()] = CacheCfFile.FromCfFile(file);
        }
    }

    /// <summary>查询 CF 项目缓存（modId → CfMod），未命中返回 null。</summary>
    public CfMod? TryGetCfMod(int modId)
    {
        lock (_lock)
        {
            var key = modId.ToString();
            return _data.CfMods.TryGetValue(key, out var entry) && !IsStale(entry.LastFetched)
                ? entry.ToCfMod()
                : null;
        }
    }

    /// <summary>批量写入 CF 项目（线程安全，一次加锁）。</summary>
    public void PutCfMods(IEnumerable<CfMod> mods)
    {
        lock (_lock)
        {
            foreach (var m in mods)
                _data.CfMods[m.Id.ToString()] = CacheCfMod.FromCfMod(m);
        }
    }

    private static bool IsStale(string? lastFetched)
    {
        if (string.IsNullOrEmpty(lastFetched)) return true;
        if (!DateTime.TryParse(lastFetched, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t))
            return true;
        return DateTime.UtcNow - t.ToUniversalTime() > StaleAfter;
    }
}

// ── 序列化 DTO ──

public class CacheData
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 2;

    [JsonPropertyName("fingerprints")]
    public Dictionary<string, CacheEntry> Fingerprints { get; set; } = new();

    [JsonPropertyName("projects")]
    public Dictionary<string, CacheProject> Projects { get; set; }
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>负缓存：slug 查过但 Modrinth 上不存在。下次直接跳过。</summary>
    [JsonPropertyName("missingSlugs")]
    public HashSet<string> MissingSlugs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CF 指纹缓存：murmur2（十进制字符串）→ CF 文件信息。去掉 CF KEY 后依然可用。</summary>
    [JsonPropertyName("cfFingerprints")]
    public Dictionary<string, CacheCfFile> CfFingerprints { get; set; } = new();

    /// <summary>CF 项目缓存：CF modId（十进制字符串）→ CF 项目信息。</summary>
    [JsonPropertyName("cfMods")]
    public Dictionary<string, CacheCfMod> CfMods { get; set; } = new();
}

public class CacheEntry
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "modrinth";

    [JsonPropertyName("versionNumber")]
    public string? VersionNumber { get; set; }

    [JsonPropertyName("gameVersions")]
    public List<string>? GameVersions { get; set; }

    [JsonPropertyName("loaders")]
    public List<string>? Loaders { get; set; }

    [JsonPropertyName("dependencies")]
    public List<CacheDependency>? Dependencies { get; set; }

    [JsonPropertyName("lastFetched")]
    public string? LastFetched { get; set; }

    public ModrinthVersionFile ToVersionFile() => new()
    {
        ProjectId = ProjectId,
        VersionNumber = VersionNumber,
        GameVersions = GameVersions,
        Loaders = Loaders,
        Dependencies = Dependencies?.Select(d => new ModrinthDependency
        {
            ProjectId = d.ProjectId,
            DependencyType = d.DependencyType
        }).ToList()
    };
}

public class CacheDependency
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = "";

    [JsonPropertyName("dependencyType")]
    public string DependencyType { get; set; } = "";
}

public class CacheProject
{
    [JsonPropertyName("slug")]
    public string Slug { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("iconUrl")]
    public string? IconUrl { get; set; }

    [JsonPropertyName("loaders")]
    public List<string> Loaders { get; set; } = [];

    [JsonPropertyName("gameVersions")]
    public List<string> GameVersions { get; set; } = [];

    [JsonPropertyName("lastFetched")]
    public string? LastFetched { get; set; }

    public ModrinthProject ToProject() => new()
    {
        Id = "", // 由调用方按字典 key 设置
        Slug = Slug,
        Title = Title,
        IconUrl = IconUrl,
        Loaders = Loaders,
        GameVersions = GameVersions
    };

    public static CacheProject FromProject(ModrinthProject p) => new()
    {
        Slug = p.Slug,
        Title = p.Title,
        IconUrl = p.IconUrl,
        Loaders = p.Loaders,
        GameVersions = p.GameVersions,
        LastFetched = DateTime.UtcNow.ToString("o")
    };
}
/// <summary>CF 文件缓存 DTO（CfFile 的缓存子集）。</summary>
public class CacheCfFile
{
    [JsonPropertyName("modId")]
    public int ModId { get; set; }

    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    /// <summary>required 依赖（CF modId 列表）</summary>
    [JsonPropertyName("requiredDeps")]
    public List<int> RequiredDeps { get; set; } = [];

    [JsonPropertyName("gameVersions")]
    public List<string> GameVersions { get; set; } = [];

    /// <summary>loader 名称（从 sortableGameVersions 中 typeId==2 提取）</summary>
    [JsonPropertyName("loaders")]
    public List<string> Loaders { get; set; } = [];

    [JsonPropertyName("lastFetched")]
    public string? LastFetched { get; set; }

    public CfFile ToCfFile() => new()
    {
        ModId = ModId,
        FileName = FileName,
        Dependencies = RequiredDeps.Select(id => new CfDependency { ModId = id, RelationType = 3 }).ToList(),
        GameVersions = GameVersions,
        SortableGameVersions = Loaders.Select(l => new CfSortableGameVersion { GameVersionName = l, GameVersionTypeId = 2 }).ToList(),
    };

    public static CacheCfFile FromCfFile(CfFile f) => new()
    {
        ModId = f.ModId,
        FileName = f.FileName,
        RequiredDeps = (f.Dependencies ?? []).Where(d => d.IsRequired).Select(d => d.ModId).ToList(),
        GameVersions = f.GameVersions ?? [],
        Loaders = (f.SortableGameVersions ?? [])
            .Where(s => s.GameVersionTypeId == 2)
            .Select(s => s.GameVersionName ?? "")
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList(),
        LastFetched = DateTime.UtcNow.ToString("o")
    };
}

/// <summary>CF 项目缓存 DTO（CfMod 的缓存子集）。</summary>
public class CacheCfMod
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("slug")]
    public string Slug { get; set; } = "";

    [JsonPropertyName("logoUrl")]
    public string? LogoUrl { get; set; }

    [JsonPropertyName("lastFetched")]
    public string? LastFetched { get; set; }

    public CfMod ToCfMod() => new()
    {
        Name = Name,
        Slug = Slug,
        Logo = LogoUrl != null ? new CfAsset { Url = LogoUrl } : null,
    };

    public static CacheCfMod FromCfMod(CfMod m) => new()
    {
        Name = m.Name,
        Slug = m.Slug,
        LogoUrl = m.Logo?.Url,
        LastFetched = DateTime.UtcNow.ToString("o")
    };
}

using System.Text.Json.Serialization;

namespace FMD.Models;

/// <summary>
/// 最终的输出 JSON 根对象。
/// </summary>
public class ModOutputRoot
{
    [JsonPropertyName("mods")]
    public List<ModOutputModel> Mods { get; set; } = [];
}

/// <summary>
/// 单个 Mod 的输出信息。
/// </summary>
public class ModOutputModel
{
    /// <summary>Modrinth 项目 ID</summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>是否为「缺失前置」：被本地图中的 mod 依赖、但本地 jar 缺失的虚拟 mod。仅用于 UI 半透明渲染。</summary>
    [JsonPropertyName("isMissingDep")]
    public bool IsMissingDep { get; set; }

    /// <summary>是否为 slug 兜底识别的本地 mod（依赖未知，供展开传递依赖时使用）。不写入输出 JSON。</summary>
    [JsonIgnore]
    public bool IsSlugFallback { get; set; }

    /// <summary>本地 jar 的完整路径（仅本地节点；缺失前置为 null）。供右键删除本地文件使用，不写入输出 JSON。</summary>
    [JsonIgnore]
    public string? FilePath { get; set; }

    /// <summary>是否为重复安装的 mod（同一项目 ID 出现多个本地 jar）。UI 用黄色高亮框标记，不写入输出 JSON。</summary>
    [JsonIgnore]
    public bool IsDuplicate { get; set; }

    /// <summary>jar 内部声明的 MC 版本（fabric.mod.json / mods.toml，仅本地节点）。信息面板优先显示，不写入输出 JSON。</summary>
    [JsonIgnore]
    public List<string>? JarMcVersions { get; set; }

    /// <summary>jar 内部声明的 MC 版本区间原文（如 [1.21,1.22)）。信息面板优先显示区间，不写入输出 JSON。</summary>
    [JsonIgnore]
    public string? JarMcVersionRange { get; set; }

    /// <summary>文件名（如 jei-1.20.1-15.2.0.27.jar）</summary>
    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = "";

    /// <summary>Mod 图标 URL（Modrinth icon_url），未识别则为 null</summary>
    [JsonPropertyName("modIconUrl")]
    public string? ModIconUrl { get; set; }

    /// <summary>Mod 中文名（来自 WikiEntries 数据库），未匹配则为 null</summary>
    [JsonPropertyName("modChineseName")]
    public string? ModChineseName { get; set; }

    /// <summary>Mod 英文名（Modrinth title 或本地元数据）</summary>
    [JsonPropertyName("modName")]
    public string? ModName { get; set; }

    /// <summary>Mod 版本号（如 15.2.0.27）</summary>
    [JsonPropertyName("modVersion")]
    public string? ModVersion { get; set; }

    /// <summary>适配的 Minecraft 版本列表</summary>
    [JsonPropertyName("compatibleMcVersions")]
    public List<string> CompatibleMcVersions { get; set; } = [];

    /// <summary>适配的加载器列表（Forge / Fabric / NeoForge / LiteLoader）</summary>
    [JsonPropertyName("compatibleLoaders")]
    public List<string> CompatibleLoaders { get; set; } = [];

    /// <summary>【预留】适配的具体加载器版本（如 NeoForge 21.1.247）</summary>
    [JsonPropertyName("compatibleLoaderVersions")]
    public string? CompatibleLoaderVersions { get; set; }

    /// <summary>依赖的 Mod 列表</summary>
    [JsonPropertyName("dependencies")]
    public List<DependencyInfo> Dependencies { get; set; } = [];
}

/// <summary>
/// 依赖项信息。
/// </summary>
public class DependencyInfo
{
    /// <summary>Modrinth 项目 ID</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>依赖 Mod 名称（已解析，未解析则为 null）</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>【预留】依赖的版本区间（如 ">=15.0.0"）</summary>
    [JsonPropertyName("versionRange")]
    public string? VersionRange { get; set; }
}

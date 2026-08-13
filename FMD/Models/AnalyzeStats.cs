namespace FMD.Models;

/// <summary>
/// 一次分析的统计信息。供 UI 展示。
/// </summary>
public class AnalyzeStats
{
    /// <summary>总 Mod 数（含本地 + 缺失前置虚拟节点）</summary>
    public int TotalMods { get; set; }

    /// <summary>本地 jar 数（结果中 Id == null 的不算）</summary>
    public int LocalMods { get; set; }

    /// <summary>已识别 Mod 数（命中 Modrinth 或 slug 兜底，Id != null 且不是缺失前置）</summary>
    public int IdentifiedMods { get; set; }

    /// <summary>未识别 Mod 数（Id == null 且不是缺失前置）</summary>
    public int UnidentifiedMods { get; set; }

    /// <summary>缺失前置数（IsMissingDep == true 的虚拟节点）</summary>
    public int MissingDependencies { get; set; }

    /// <summary>Modrinth SHA1 反查命中数（本地 jar 在 Modrinth 上找到对应版本的个数）</summary>
    public int ModrinthHits { get; set; }

    /// <summary>CurseForge 指纹命中数（本地 jar 匹配到 CF 文件的个数，含缓存命中）</summary>
    public int CfHits { get; set; }

    /// <summary>本次分析中 Modrinth 查询的缓存命中数（指纹 + 项目合计）</summary>
    public int CacheHits { get; set; }

    /// <summary>本次分析中 Modrinth 网络查询次数</summary>
    public int NetworkQueries { get; set; }
}
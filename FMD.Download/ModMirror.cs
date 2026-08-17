namespace FMD.Download;

/// <summary>
/// Mod 下载镜像源。域名映射与 PCL 的 DlSourceModGet 保持一致（MCIMirror）。
/// </summary>
public static class ModMirror
{
    /// <summary>官方 URL → MCIMirror 镜像 URL。非 mod 域名原样返回。</summary>
    public static string ToMirror(string url)
        => url
            .Replace("api.modrinth.com", "mod.mcimirror.top/modrinth")
            .Replace("staging-api.modrinth.com", "mod.mcimirror.top/modrinth")
            .Replace("cdn.modrinth.com", "mod.mcimirror.top")
            .Replace("api.curseforge.com", "mod.mcimirror.top/curseforge")
            .Replace("edge.forgecdn.net", "mod.mcimirror.top")
            .Replace("mediafilez.forgecdn.net", "mod.mcimirror.top")
            .Replace("media.forgecdn.net", "mod.mcimirror.top");

    /// <summary>
    /// 生成下载源列表：默认镜像优先（与 PCL 默认设置一致），preferOfficial 时官方优先。
    /// 无镜像映射时仅返回官方源。
    /// </summary>
    public static List<string> BuildSources(string url, bool preferOfficial = false)
    {
        var mirror = ToMirror(url);
        if (string.Equals(mirror, url, StringComparison.OrdinalIgnoreCase))
            return [url];
        return preferOfficial ? [url, mirror] : [mirror, url];
    }
}

namespace FMD.Download;

/// <summary>高层下载入口：自动附加镜像源、构造校验规则。</summary>
public static class Downloader
{
    /// <summary>
    /// 下载单个文件（镜像优先，失败自动切换官方源）。
    /// sha1 / expectedSize 任一提供即启用下载后校验；校验失败或全部源失败抛出异常。
    /// </summary>
    public static Task DownloadAsync(string url, string localPath,
        string? sha1 = null, long? expectedSize = null,
        Action<DownloadProgress>? progress = null, CancellationToken ct = default,
        bool preferOfficial = false, int maxThreads = 4)
    {
        var check = sha1 != null || expectedSize != null
            ? new FileChecker { Sha1 = sha1, ExpectedSize = expectedSize }
            : null;
        var file = new DownloadFile(
            ModMirror.BuildSources(url, preferOfficial), localPath, check, progress, maxThreads);
        return file.DownloadAsync(ct);
    }
}

namespace FMD.Download;

/// <summary>下载状态。</summary>
public enum DownloadState
{
    /// <summary>正在探测文件大小 / 是否支持分段。</summary>
    Probing,
    /// <summary>正在下载。</summary>
    Downloading,
    /// <summary>正在校验文件（大小 / SHA1）。</summary>
    Verifying,
    /// <summary>下载完成并通过校验。</summary>
    Finished,
}

/// <summary>下载进度快照。</summary>
public sealed record DownloadProgress(long DoneBytes, long TotalBytes, long SpeedBytesPerSec, DownloadState State);

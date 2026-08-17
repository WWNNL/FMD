using System.Security.Cryptography;

namespace FMD.Download;

/// <summary>
/// 下载文件校验规则：大小（最小 / 精确）+ SHA1。
/// 校验信息在下载前由平台 API 提供（Modrinth 的 files[0].hashes.sha1、CF 的 fileLength）。
/// </summary>
public sealed class FileChecker
{
    /// <summary>期望的 SHA1（十六进制，大小写不敏感）。null 表示不校验。</summary>
    public string? Sha1 { get; init; }

    /// <summary>期望的精确大小。null 表示不校验。</summary>
    public long? ExpectedSize { get; init; }

    /// <summary>允许的最小大小（防止 CDN 返回错误页面等）。</summary>
    public long MinSize { get; init; }

    /// <summary>校验本地文件是否符合规则。</summary>
    public bool IsValid(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) return false;
        if (MinSize > 0 && fi.Length < MinSize) return false;
        if (ExpectedSize is > 0 && fi.Length != ExpectedSize) return false;
        if (!string.IsNullOrEmpty(Sha1) &&
            !ComputeSha1(path).Equals(Sha1, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>流式计算文件 SHA1（十六进制小写）。</summary>
    public static string ComputeSha1(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA1.HashData(fs)).ToLowerInvariant();
    }
}

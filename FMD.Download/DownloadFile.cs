using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace FMD.Download;

/// <summary>
/// 单文件下载任务（对齐 PCL 的 NetFile 设计）：
/// 多下载源自动切换 + 多线程 Range 分段 + 失败续传（从当前偏移重试）+ 大小/SHA1 校验 + 进度/速度回调。
/// </summary>
public sealed class DownloadFile
{
    private readonly List<string> _sources;
    private readonly string _localPath;
    private readonly FileChecker? _check;
    private readonly Action<DownloadProgress>? _progress;
    private readonly int _maxThreads;

    /// <summary>单段目标大小：超过则分段下载。</summary>
    private const long SegmentSize = 2 * 1024 * 1024;
    /// <summary>小于该大小的文件不分段。</summary>
    private const long MinSegmentedSize = 1 * 1024 * 1024;
    /// <summary>单次连接尝试的超时（失败后从当前偏移续传重试）。</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly object _sourceLock = new();
    private readonly List<SourceState> _sourceStates = [];
    private long _doneBytes;
    private long _speed;
    private long _totalSize;
    private readonly Stopwatch _watch = new();
    private long _lastReportedMs;
    private int _lastSourceIndex = -1;

    private sealed class SourceState
    {
        public required string Url;
        public int FailCount;
        public bool Failed;
        public bool NoRange;
    }

    private sealed class Segment
    {
        public required long Start;
        public required long End;
        public long Written; // 段内已写入字节数（续传依据）
    }

    public DownloadFile(List<string> sources, string localPath, FileChecker? check = null,
        Action<DownloadProgress>? progress = null, int maxThreads = 4)
    {
        _sources = sources.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _localPath = localPath;
        _check = check;
        _progress = progress;
        _maxThreads = Math.Clamp(maxThreads, 1, 8);
        _sourceStates = _sources.Select(s => new SourceState { Url = s }).ToList();
        _http = new HttpClient();
        _http.DefaultRequestHeaders.Add("User-Agent", "FMD.Download/1.0");
        _http.Timeout = Timeout.InfiniteTimeSpan; // 超时由每次尝试的 CTS 控制
    }

    /// <summary>执行下载。全部源失败或校验不通过时抛出异常。</summary>
    public async Task DownloadAsync(CancellationToken ct = default)
    {
        // 已存在且校验通过 → 直接完成
        if (File.Exists(_localPath) && (_check?.IsValid(_localPath) ?? true))
        {
            Report(DownloadState.Finished);
            return;
        }

        _watch.Start();
        Report(DownloadState.Probing);
        var (size, supportsRange) = await ProbeAsync(ct);

        _totalSize = size ?? _check?.ExpectedSize ?? 0;
        bool ok = supportsRange && size is > MinSegmentedSize
            ? await DownloadSegmentedAsync(size!.Value, ct)
            : false;
        if (!ok)
            ok = await DownloadWholeAsync(ct);

        if (!ok)
            throw new IOException($"所有下载源均失败：{_localPath}");

        // 校验；失败则清空换单线程整体重下一次（防分段时个别源返回错误内容）
        if (_check != null)
        {
            Report(DownloadState.Verifying);
            if (!_check.IsValid(_localPath))
            {
                File.Delete(_localPath);
                _doneBytes = 0;
                if (!await DownloadWholeAsync(ct, preferFreshSource: true) || !_check.IsValid(_localPath))
                    throw new IOException($"下载完成但校验失败（SHA1/大小不匹配）：{_localPath}");
            }
        }

        Report(DownloadState.Finished);
    }

    // ═══ 探测 ═══

    /// <summary>探测文件大小与是否支持分段（Range 0-0）。</summary>
    private async Task<(long? Size, bool SupportsRange)> ProbeAsync(CancellationToken ct)
    {
        foreach (var source in _sourceStates.ToList())
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, source.Url);
                req.Headers.Range = new RangeHeaderValue(0, 0);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange?.Length is { } total)
                    return (total, true);
                if (resp.IsSuccessStatusCode)
                    return (resp.Content.Headers.ContentLength, false);
            }
            catch
            {
                MarkFailed(source, 1);
            }
        }
        return (null, false);
    }

    // ═══ 分段下载 ═══

    private async Task<bool> DownloadSegmentedAsync(long size, CancellationToken ct)
    {
        var count = (int)Math.Min(_maxThreads, Math.Max(1, (size + SegmentSize - 1) / SegmentSize));
        var segments = new List<Segment>();
        for (int i = 0; i < count; i++)
        {
            var start = i * size / count;
            var end = i == count - 1 ? size - 1 : (i + 1) * size / count - 1;
            segments.Add(new Segment { Start = start, End = end });
        }

        // 预分配文件，各线程用 RandomAccess 写入固定偏移（线程安全，天然支持续传）
        FileStream? fs = null;
        try
        {
            fs = new FileStream(_localPath, FileMode.Create, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
            fs.SetLength(size);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Download] 无法创建文件 {_localPath}: {ex.Message}");
            return false;
        }

        try
        {
            var tasks = segments.Select(s => Task.Run(() => DownloadSegmentAsync(s, fs, ct))).ToArray();
            await Task.WhenAll(tasks);
            return segments.All(s => s.Written >= s.End - s.Start + 1);
        }
        finally
        {
            fs.Dispose();
        }
    }

    private async Task DownloadSegmentAsync(Segment seg, FileStream fs, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var offset = seg.Start + seg.Written;
            if (offset > seg.End) return; // 段已完成

            var source = GetSource();
            if (source == null) return; // 没有可用源 → 上层回退整体下载

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, source.Url);
                req.Headers.Range = new RangeHeaderValue(offset, seg.End);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(AttemptTimeout);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                cts.CancelAfter(Timeout.InfiniteTimeSpan); // 响应已开始：交给读取，不再限时

                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) // 416：段已齐
                {
                    seg.Written = seg.End - seg.Start + 1;
                    return;
                }
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    // 源不支持分段（或错误页面）→ 标记并让上层回退整体下载
                    MarkNoRange(source);
                    return;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                var buf = new byte[64 * 1024];
                while (true)
                {
                    var n = await stream.ReadAsync(buf, ct);
                    if (n == 0) break;
                    await RandomAccess.WriteAsync(fs.SafeFileHandle, buf.AsMemory(0, n), offset, ct);
                    offset += n;
                    seg.Written += n;
                    Interlocked.Add(ref _doneBytes, n);
                    Report(DownloadState.Downloading);
                }
                MarkSuccess(source);
                if (offset <= seg.End) continue; // 中途断流 → 从当前偏移续传重试
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // 用户取消
            }
            catch
            {
                MarkFailed(source, 1); // 连接失败/超时 → 换源重试
            }
        }
    }

    // ═══ 整体下载 ═══

    private async Task<bool> DownloadWholeAsync(CancellationToken ct, bool preferFreshSource = false)
    {
        var ordered = _sourceStates
            .OrderBy(s => preferFreshSource ? s.FailCount : 0)
            .ThenBy(s => _sources.IndexOf(s.Url))
            .ToList();
        foreach (var source in ordered)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, source.Url);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(AttemptTimeout);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                cts.CancelAfter(Timeout.InfiniteTimeSpan); // 响应已开始：交给读取，不再限时
                if (!resp.IsSuccessStatusCode)
                {
                    MarkFailed(source, 1);
                    continue;
                }
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = new FileStream(_localPath, FileMode.Create, FileAccess.Write,
                    FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                var buf = new byte[64 * 1024];
                while (true)
                {
                    var n = await stream.ReadAsync(buf, ct);
                    if (n == 0) break;
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    Interlocked.Add(ref _doneBytes, n);
                    Report(DownloadState.Downloading);
                }
                MarkSuccess(source);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch
            {
                MarkFailed(source, 1);
            }
        }
        return false;
    }

    // ═══ 源管理 ═══

    private SourceState? GetSource()
    {
        lock (_sourceLock)
        {
            var available = _sourceStates.Where(s => !s.Failed && !s.NoRange).ToList();
            if (available.Count == 0) return null;
            _lastSourceIndex = (_lastSourceIndex + 1) % available.Count;
            return available[_lastSourceIndex];
        }
    }

    private void MarkNoRange(SourceState source)
    {
        lock (_sourceLock) source.NoRange = true;
    }

    /// <summary>累计失败次数：连续 failCount 次失败则标记该源不可用。</summary>
    private void MarkFailed(SourceState source, int failCount)
    {
        lock (_sourceLock)
        {
            source.FailCount += failCount;
            if (source.FailCount >= 2) source.Failed = true;
        }
    }

    private void MarkSuccess(SourceState source)
    {
        lock (_sourceLock) source.FailCount = 0;
    }

    // ═══ 进度 ═══

    private void Report(DownloadState state)
    {
        if (_progress == null) return;
        // 状态变化必报；下载中限频 10 Hz
        if (state != DownloadState.Downloading)
        {
            _progress(new DownloadProgress(Interlocked.Read(ref _doneBytes), GetTotal(), _speed, state));
            return;
        }
        var now = _watch.ElapsedMilliseconds;
        if (now - _lastReportedMs < 100) return;
        _lastReportedMs = now;
        var elapsed = Math.Max(1, now);
        _speed = Interlocked.Read(ref _doneBytes) * 1000 / elapsed;
        _progress(new DownloadProgress(Interlocked.Read(ref _doneBytes), GetTotal(), _speed, state));
    }

    private long GetTotal() => _totalSize;
}

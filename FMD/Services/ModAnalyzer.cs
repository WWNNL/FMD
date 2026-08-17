using System.Security.Cryptography;
using FMD.Models;

namespace FMD.Services;

public class ModAnalyzer
{
    private readonly ModrinthClient _client;
    private readonly CurseForgeClient? _cfClient;
    private readonly CacheStore? _cache;
    private readonly WikiDatabase _wiki;
    private readonly JarMetadataReader _jarReader;

    /// <summary>最近一次分析的统计信息。</summary>
    public AnalyzeStats LastStats { get; private set; } = new();

    private static readonly Dictionary<string, string> LoaderMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["forge"] = "Forge", ["fabric"] = "Fabric", ["neoforge"] = "NeoForge",
        ["quilt"] = "Quilt", ["liteloader"] = "LiteLoader", ["rift"] = "Rift",
        ["javafml"] = "NeoForge",
    };

    private static readonly HashSet<string> ExcludedDeps = new(StringComparer.OrdinalIgnoreCase)
    {
        // Modrinth 项目 ID：Fabric API / Quilted Fabric API（与 PCL 的排除规则一致）
        "P7dR8mSH", "qvIfYCYJ",
    };

    /// <summary>统一依赖过滤：黑名单（精确集合）。依赖仅取自平台 API（对齐 PCL 方案），无需本地 modId 过滤。</summary>
    private static bool IsExcludedDep(string id)
    {
        if (string.IsNullOrEmpty(id)) return true;
        return ExcludedDeps.Contains(id);
    }

    /// <summary>CF 占位项目：名称或 slug 为自动生成的 project-{数字}（通常是已删除/未命名的项目），无有效信息。</summary>
    private static bool IsCfPlaceholder(CfMod? mod)
    {
        if (mod == null) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(mod.Name ?? "", @"^project-\d+$") ||
               System.Text.RegularExpressions.Regex.IsMatch(mod.Slug ?? "", @"^project-\d+$");
    }

    /// <summary>去掉加载器名前缀：neoforge-21.1.214 → 21.1.214；无连字符返回原样。</summary>
    private static string StripLoaderSuffix(string name)
    {
        var idx = name.IndexOf('-');
        return idx > 0 ? name[..idx] : name;
    }

    /// <summary>提取 CF 文件的具体加载器版本（type==2 项，多个用「、」连接；无则 null）。</summary>
    private static string? ExtractCfLoaderVersions(CfFile cfFile)
    {
        var versions = (cfFile.SortableGameVersions ?? [])
            .Where(s => s.GameVersionTypeId == 2 && !string.IsNullOrEmpty(s.GameVersionName))
            .Select(s => s.GameVersionName!)
            .Select(StripLoaderSuffix)
            .Where(v => v.Contains('.') && v.Any(char.IsDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return versions.Count > 0 ? string.Join("、", versions) : null;
    }

    public ModAnalyzer(ModrinthClient client, WikiDatabase wiki,
        CurseForgeClient? cfClient = null, CacheStore? cache = null)
    {
        _client = client;
        _cfClient = cfClient;
        _cache = cache;
        _wiki = wiki;
        _jarReader = new JarMetadataReader();
    }

    public async Task<List<ModOutputModel>> AnalyzeAsync(string folderPath,
        Action<int, int, string>? onProgress = null)
    {
        void Report(int done, int total, string msg)
        {
            Console.WriteLine($"[{done}/{total}] {msg}");
            onProgress?.Invoke(done, total, msg);
        }

        // 重置本次会话统计
        _client.ResetStats();

        if (!Directory.Exists(folderPath))
        {
            Console.Error.WriteLine($"[Error] Directory not found: {folderPath}");
            return [];
        }

        // 只扫描 mods 根目录（对齐 PCL 常规行为：星图 = 一个整合包，子文件夹里的文件不加载）
        var jarPaths = Directory.GetFiles(folderPath, "*.jar", SearchOption.TopDirectoryOnly);
        var total = jarPaths.Length;
        Console.WriteLine($"[Info] Found {total} .jar files");
        Report(0, total, "计算 SHA1...");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // ═══ 第一遍：计算所有 SHA1 + murmur2 + 读取本地元数据 ═══
        // murmur2 无条件计算：即使没有 CF KEY，也能从缓存命中之前 CF 查到的数据
        var cfEnabled = _cfClient != null;
        var jarInfos = new List<(string Path, string FileName, string Sha1, uint CfHash, JarMetadata? Meta)>();
        for (int i = 0; i < jarPaths.Length; i++)
        {
            var path = jarPaths[i];
            var sha1 = ComputeSha1(path);
            var meta = _jarReader.Read(path);
            var cfHash = CurseForgeClient.ComputeCurseForgeHash(path);
            jarInfos.Add((path, Path.GetFileName(path), sha1, cfHash, meta));
            if (i % 10 == 0) Report(i + 1, total, "计算 SHA1...");
        }
        Report(total, total, "SHA1 计算完成");

        // ═══ 批量查询 Modrinth ═══
        Report(0, total, "查询 Modrinth API...");
        var allSha1s = jarInfos.Select(j => j.Sha1).ToList();
        var versionFiles = await _client.LookupBySha1BatchAsync(allSha1s);
        Report(versionFiles.Count, total, $"Modrinth 命中 {versionFiles.Count}");

        // ═══ 批量获取项目信息 ═══
        var allProjectIds = versionFiles.Values.Select(v => v.ProjectId).Distinct().ToList();
        var allProjects = await _client.GetProjectsBatchAsync(allProjectIds);

        // ═══ 批量获取依赖项目名 ═══
        var allDepIds = versionFiles.Values
            .Where(v => v.Dependencies != null)
            .SelectMany(v => v.Dependencies!)
            .Where(d => d.DependencyType == "required" && !string.IsNullOrEmpty(d.ProjectId) && !IsExcludedDep(d.ProjectId!))
            .Select(d => d.ProjectId!)
            .Distinct()
            .ToList();
        var allDepProjects = await _client.GetProjectsBatchAsync(allDepIds);
        Console.WriteLine($"[Info] Dependency projects resolved: {allDepProjects.Count}");

        // ═══ CF 批量预取（交叉合并用，先查缓存——去掉 CF KEY 后缓存依然生效）═══
        // cfFiles: murmur2 → CfFile；cfMods: CF modId → CfMod；cfSlugToMrId: CF slug → Modrinth ID
        Dictionary<uint, CfFile> cfFiles = [];
        Dictionary<int, CfMod> cfMods = [];
        Dictionary<string, string> cfSlugToMrId = new(StringComparer.OrdinalIgnoreCase);

        // 1. 先无条件查 CF 缓存（不需要 KEY）
        var allCfHashes = jarInfos.Select(j => j.CfHash).Where(h => h != 0).Distinct().ToList();
        foreach (var h in allCfHashes)
        {
            var cachedFile = _cache?.TryGetCfFile(h);
            if (cachedFile != null) cfFiles[h] = cachedFile;
        }
        if (cfFiles.Count > 0)
        {
            var cachedModIds = new HashSet<int>(cfFiles.Values.Select(f => f.ModId));
            foreach (var f in cfFiles.Values)
                if (f.Dependencies != null)
                    foreach (var d in f.Dependencies.Where(d => d.IsRequired))
                        cachedModIds.Add(d.ModId);
            foreach (var id in cachedModIds)
            {
                var cachedMod = _cache?.TryGetCfMod(id);
                if (cachedMod != null) cfMods[id] = cachedMod;
            }
        }

        // 2. CF 启用时：未命中的查 API 并写回缓存
        if (cfEnabled && _cfClient != null)
        {
            Report(0, total, "查询 CurseForge API...");
            var toQuery = allCfHashes.Where(h => !cfFiles.ContainsKey(h)).ToList();
            var cacheHitCount = cfFiles.Count;
            if (toQuery.Count > 0)
            {
                var fresh = await _cfClient.GetFilesByFingerprintAsync(toQuery);
                foreach (var kv in fresh)
                {
                    cfFiles[kv.Key] = kv.Value;
                    _cache?.PutCfFile(kv.Key, kv.Value);
                }
            }
            Console.WriteLine($"[Info] CurseForge hits: {cfFiles.Count} (cache: {cacheHitCount}, fresh: {cfFiles.Count - cacheHitCount})");

            // 批量查所有 CF 项目（命中文件的项目 + 依赖项目）
            var cfModIds = new HashSet<int>(cfFiles.Values.Select(f => f.ModId));
            foreach (var f in cfFiles.Values)
                if (f.Dependencies != null)
                    foreach (var d in f.Dependencies.Where(d => d.IsRequired))
                        cfModIds.Add(d.ModId);
            var modsToQuery = cfModIds.Where(id => !cfMods.ContainsKey(id)).ToList();
            if (modsToQuery.Count > 0)
            {
                var freshMods = await _cfClient.GetModsAsync(modsToQuery);
                foreach (var kv in freshMods) cfMods[kv.Key] = kv.Value;
                _cache?.PutCfMods(freshMods.Values);
            }
        }

        // 3. 无条件构建 CF slug → Modrinth ID 映射（用 Modrinth API，不依赖 CF KEY）
        if (cfFiles.Count > 0)
        {
            var cfSlugs = cfMods.Values.Select(m => m.Slug).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
            var slugResults = await _client.TryGetProjectsBySlugBatchAsync(cfSlugs);
            for (int i = 0; i < cfSlugs.Count; i++)
                if (slugResults[i] != null)
                    cfSlugToMrId[cfSlugs[i]] = slugResults[i]!.Id;

            // 失败的 slug 重试：剥离 loader 后缀（yungs-api-neoforge → yungs-api）
            var retry = new List<(string Orig, string Stripped)>();
            for (int i = 0; i < cfSlugs.Count; i++)
            {
                if (slugResults[i] != null) continue;
                foreach (var suffix in new[] { "-neoforge", "-forge", "-fabric", "-quilt" })
                {
                    if (cfSlugs[i].EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        var stripped = cfSlugs[i][..^suffix.Length];
                        if (stripped.Length > 0) retry.Add((cfSlugs[i], stripped));
                        break;
                    }
                }
            }
            if (retry.Count > 0)
            {
                var retryResults = await _client.TryGetProjectsBySlugBatchAsync(retry.Select(r => r.Stripped));
                for (int i = 0; i < retry.Count; i++)
                    if (retryResults[i] != null)
                        cfSlugToMrId[retry[i].Orig] = retryResults[i]!.Id;
            }
        }

        // ═══ 组装结果 ═══
        var results = new List<ModOutputModel>();
        int index = 0;
        foreach (var info in jarInfos)
        {
            index++;
            Console.WriteLine($"[{index}/{jarInfos.Count}] {info.FileName}");

            var output = new ModOutputModel { FileName = info.FileName, FilePath = info.Path };
            // jar 内部声明的 MC 版本与区间（信息面板优先显示，比项目级版本列表更准确）
            if (info.Meta?.McVersions is { Count: > 0 } mv)
                output.JarMcVersions = mv;
            output.JarMcVersionRange = info.Meta?.McVersionRange;

            if (versionFiles.TryGetValue(info.Sha1, out var vf))
            {
                // Modrinth 命中
                output.Id = vf.ProjectId;
                output.ModVersion = vf.VersionNumber;
                output.CompatibleMcVersions = vf.GameVersions ?? [];
                output.CompatibleLoaders = (vf.Loaders ?? [])
                    .Select(l => LoaderMap.TryGetValue(l, out var m) ? m : l).ToList();

                // 项目信息（名称、图标、中文名）
                if (allProjects.TryGetValue(vf.ProjectId, out var project))
                {
                    output.ModName = project.Title;
                    output.ModIconUrl = project.IconUrl;
                    output.ModChineseName = _wiki.Lookup(project.Slug);
                }

                // 依赖
                if (vf.Dependencies != null)
                {
                    foreach (var depId in vf.Dependencies
                        .Where(d => d.DependencyType == "required" && !string.IsNullOrEmpty(d.ProjectId) && !IsExcludedDep(d.ProjectId!))
                        .Select(d => d.ProjectId!).Distinct())
                    {
                        var depName = allDepProjects.TryGetValue(depId, out var dp) ? dp.Title : null;
                        output.Dependencies.Add(new DependencyInfo { Id = depId, Name = depName, VersionRange = null });
                    }
                }

                // 依赖仅取自平台 API（对齐 PCL 方案），不读取本地 jar 元数据

                // CF 交叉合并：Modrinth 与 CF 都命中时，依赖/版本/loader 取并集
                if (info.CfHash != 0 && cfFiles.TryGetValue(info.CfHash, out var cfFile))
                {
                    MergeCfIntoOutput(output, cfFile, cfMods, cfSlugToMrId);
                }

                Console.WriteLine($"    ✓ [{(output.CompatibleLoaders.Count > 0 ? string.Join(", ", output.CompatibleLoaders) : "?")}] MC [{(output.CompatibleMcVersions.Count > 0 ? string.Join(", ", output.CompatibleMcVersions) : "?")}] {output.ModName} v{output.ModVersion}");
            }
            else
            {
                // Modrinth 未命中 → CF 兜底（如果启用，复用预取数据）
                if (info.CfHash != 0 && cfFiles.TryGetValue(info.CfHash, out var cfFileOnly))
                {
                    var cfMod = cfMods.TryGetValue(cfFileOnly.ModId, out var m) ? m : null;
                    if (cfMod != null)
                    {
                        var mrId = cfSlugToMrId.TryGetValue(cfMod.Slug, out var rid) ? rid : $"cf:{cfMod.Slug}";
                        output.Id = mrId;
                        output.ModName = cfMod.Name;
                        output.ModIconUrl = cfMod.Logo?.Url;
                        // 版本：CF 数据不带版本号，取 jar 内部声明（mods.toml）
                        if (info.Meta?.ModVersion != null && !info.Meta.ModVersion.Contains("${"))
                            output.ModVersion = info.Meta.ModVersion;
                        // loaders（gameVersionTypeId==2，去掉版本后缀：neoforge-21.1.214 → NeoForge）
                        output.CompatibleLoaders = (cfFileOnly.SortableGameVersions ?? [])
                            .Where(s => s.GameVersionTypeId == 2)
                            .Select(s => s.GameVersionName ?? "")
                            .Where(s => !string.IsNullOrEmpty(s))
                            .Select(l => LoaderMap.TryGetValue(StripLoaderSuffix(l).ToLowerInvariant(), out var mm) ? mm : l)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        // 具体加载器版本（neoforge-21.1.214 → 21.1.214）
                        output.CompatibleLoaderVersions = ExtractCfLoaderVersions(cfFileOnly);
                        output.CompatibleMcVersions = cfFileOnly.GameVersions ?? [];
                        // 依赖（required，翻译成 Modrinth ID）
                        foreach (var dep in cfFileOnly.Dependencies?.Where(d => d.IsRequired) ?? [])
                        {
                            // CF 占位项目（已删除/未命名，名称形如 project-1576061）：无有效信息，跳过
                            var cfDepMod = cfMods.TryGetValue(dep.ModId, out var dm0) ? dm0 : null;
                            if (IsCfPlaceholder(cfDepMod)) continue;
                            var depName = cfDepMod != null ? cfDepMod.Name : dep.ModId.ToString();
                            var depId = cfDepMod != null &&
                                        cfSlugToMrId.TryGetValue(cfDepMod.Slug, out var drid)
                                ? drid
                                : $"cf:{dep.ModId}";
                            if (IsExcludedDep(depId)) continue;
                            output.Dependencies.Add(new DependencyInfo { Id = depId, Name = depName });
                        }
                        Console.WriteLine($"    ⚙ CF hit: {cfMod.Name}");
                        results.Add(output);
                        continue;
                    }
                }

                // 本地元数据兜底（名字/版本/loader；依赖仅取自平台 API，对齐 PCL 方案）
                if (info.Meta != null)
                {
                    if (info.Meta.ModVersion != null && !info.Meta.ModVersion.Contains("${"))
                        output.ModVersion = info.Meta.ModVersion;
                    output.ModName = info.Meta.ModName;
                    output.CompatibleMcVersions = info.Meta.McVersions;
                    output.CompatibleLoaderVersions = info.Meta.LoaderVersionRange;
                    if (info.Meta.LoaderType != null)
                        output.CompatibleLoaders = [info.Meta.LoaderType];

                    Console.WriteLine($"    ⚠ Local [{output.CompatibleLoaders.FirstOrDefault() ?? "?"}] MC [{(output.CompatibleMcVersions.Count > 0 ? string.Join(", ", output.CompatibleMcVersions) : "?")}] {output.ModName ?? "?"}");
                }
                else
                {
                    Console.WriteLine("    ✗ Not found");
                }
            }

            // 补充 mod 版本（来自本地 mods.toml，如 CF 识别路径未携带版本号）
            if (string.IsNullOrEmpty(output.ModVersion) && info.Meta?.ModVersion != null && !info.Meta.ModVersion.Contains("${"))
                output.ModVersion = info.Meta.ModVersion;

            // 补充 loader version（来自本地 mods.toml）
            if (output.CompatibleLoaderVersions == null && info.Meta?.LoaderVersionRange != null)
                output.CompatibleLoaderVersions = info.Meta.LoaderVersionRange;

            // 中文名兜底
            output.ModChineseName ??= output.ModName != null ? _wiki.LookupByName(output.ModName) : null;

            if (output.ModChineseName != null)
                Console.WriteLine($"    CN: {output.ModChineseName}");
            if (output.Dependencies.Count > 0)
                Console.WriteLine($"    Deps: [{string.Join(", ", output.Dependencies.Select(d => d.Name ?? d.Id))}]");

            results.Add(output);
        }

        // ═══ Slug 兜底：SHA1 未命中的 mod 尝试用本地 modId / modName 查找项目 ═══
        for (int i = 0; i < results.Count; i++)
        {
            var result = results[i];
            if (!string.IsNullOrEmpty(result.Id)) continue;
            var meta = jarInfos[i].Meta;
            if (meta == null) continue;

            // 候选 slug：本地 modId、modName 转 slug
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(meta.ModId))
            {
                candidates.Add(meta.ModId);
                // camelCase → kebab-case: "sophisticatedBackpacks" → "sophisticated-backpacks"
                var slugified = System.Text.RegularExpressions.Regex.Replace(meta.ModId, "([a-z])([A-Z])", "$1-$2").ToLowerInvariant();
                if (slugified != meta.ModId) candidates.Add(slugified);
            }
            if (!string.IsNullOrEmpty(meta.ModName))
            {
                var nameSlug = meta.ModName.ToLowerInvariant().Replace(' ', '-');
                if (!candidates.Contains(nameSlug)) candidates.Add(nameSlug);
            }

            ModrinthProject? foundProject = null;
            // 并发查所有候选 slug，取第一个匹配的
            var t0 = System.Diagnostics.Stopwatch.StartNew();
            var lookupResults = await _client.TryGetProjectsBySlugBatchAsync(candidates);
            t0.Stop();
            if (t0.ElapsedMilliseconds > 100)
                Console.WriteLine($"    [Slug 慢] {result.FileName}: {t0.ElapsedMilliseconds}ms (candidates={candidates.Count})");
            for (int k = 0; k < candidates.Count; k++)
            {
                if (lookupResults[k] != null && VerifyProjectMatch(lookupResults[k]!, meta))
                {
                    foundProject = lookupResults[k];
                    break;
                }
            }

            if (foundProject != null)
            {
                result.Id = foundProject.Id;
                // 依赖未知（无 SHA1 命中、无版本数据），标记以便展开传递依赖时补查
                result.IsSlugFallback = true;
                result.ModName = foundProject.Title;
                result.ModIconUrl = foundProject.IconUrl;
                result.ModChineseName = _wiki.Lookup(foundProject.Slug)
                    ?? (foundProject.Title != null ? _wiki.LookupByName(foundProject.Title) : null);
                result.CompatibleLoaders = foundProject.Loaders
                    .Select(l => LoaderMap.TryGetValue(l, out var m) ? m : l).ToList();
                result.CompatibleMcVersions = foundProject.GameVersions;

                Console.WriteLine($"    ↳ Slug fallback hit: {foundProject.Slug} → {foundProject.Title}");
            }
        }

        // ═══ 本地元数据依赖补齐：jar 内声明但平台 API 漏标的 required 依赖 ═══
        // 仅保留能解析到真实项目的 modId（本地 modId / 已有节点名称 / slug 查询），
        // 解析不了的直接丢弃，避免虚假节点。
        {
            // 1. 本地 jar modId → 项目 ID
            var localModIdToProjectId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < results.Count && i < jarInfos.Count; i++)
            {
                var meta = jarInfos[i].Meta;
                if (string.IsNullOrEmpty(meta?.ModId)) continue;
                var pid = results[i].Id;
                if (string.IsNullOrEmpty(pid)) continue;
                localModIdToProjectId[meta.ModId] = pid;
            }
            // 2. 已有节点名称（归一化）→ 项目 ID
            var knownNameToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in results)
                if (!string.IsNullOrEmpty(r.Id) && !string.IsNullOrEmpty(r.ModName))
                    knownNameToId.TryAdd(NormalizeDepName(r.ModName), r.Id);

            // 3. 收集未解析的本地 required modId → slug 批量查询
            var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < results.Count && i < jarInfos.Count; i++)
            {
                var meta = jarInfos[i].Meta;
                if (meta == null || string.IsNullOrEmpty(results[i].Id)) continue;
                foreach (var dep in meta.Dependencies)
                {
                    if (!string.Equals(dep.DependencyType, "required", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(dep.ModId)) continue;
                    if (dep.ModId is "minecraft" or "forge" or "neoforge" or "javafml" or "java" or "fabricloader") continue;
                    if (localModIdToProjectId.ContainsKey(dep.ModId)) continue;
                    if (knownNameToId.ContainsKey(NormalizeDepName(dep.ModId))) continue;
                    unresolved.Add(dep.ModId);
                }
            }
            if (unresolved.Count > 0)
            {
                var unresolvedList = unresolved.ToList();
                var slugResults = await _client.TryGetProjectsBySlugBatchAsync(unresolvedList.Select(ToSlugCandidate));
                for (int k = 0; k < unresolvedList.Count; k++)
                    if (slugResults[k] != null)
                        localModIdToProjectId[unresolvedList[k]] = slugResults[k]!.Id;
            }

            // 4. 合并到结果（已按项目 ID 去重）
            for (int i = 0; i < results.Count && i < jarInfos.Count; i++)
            {
                var meta = jarInfos[i].Meta;
                var result = results[i];
                if (meta == null || string.IsNullOrEmpty(result.Id)) continue;
                foreach (var dep in meta.Dependencies)
                {
                    if (!string.Equals(dep.DependencyType, "required", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(dep.ModId)) continue;
                    if (!localModIdToProjectId.TryGetValue(dep.ModId, out var projectId)) continue;
                    if (result.Dependencies.Any(d => string.Equals(d.Id, projectId, StringComparison.OrdinalIgnoreCase))) continue;
                    var targetName = results.FirstOrDefault(r => string.Equals(r.Id, projectId, StringComparison.OrdinalIgnoreCase))?.ModName
                        ?? projectId;
                    result.Dependencies.Add(new DependencyInfo { Id = projectId, Name = targetName, VersionRange = dep.VersionRange });
                }
            }
        }

        // ═══ 依赖合并：合并同一 Id 的重复依赖（API 数据可能重复）═══
        foreach (var result in results)
        {
            var dedup = new Dictionary<string, DependencyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var dep in result.Dependencies)
            {
                if (string.IsNullOrEmpty(dep.Id))
                {
                    if (!dedup.ContainsKey("__empty_" + Guid.NewGuid()))
                        dedup["__empty_" + Guid.NewGuid()] = dep;
                    continue;
                }
                if (dedup.TryGetValue(dep.Id, out var existing))
                {
                    var merged = MergeVersionRanges(existing.VersionRange, dep.VersionRange);
                    var mergedName = !string.IsNullOrEmpty(dep.Name) && dep.Name != dep.Id ? dep.Name : existing.Name;
                    dedup[dep.Id] = new DependencyInfo
                    {
                        Id = existing.Id,
                        Name = mergedName,
                        VersionRange = merged
                    };
                }
                else
                {
                    dedup[dep.Id] = dep;
                }
            }
            result.Dependencies = dedup.Values.ToList();
        }

        // ═══ CF 数字依赖归一化：cf:数字 依赖按名称匹配已有节点 ═══
        // 例：FTB Quests 的 CF 依赖 cf:404468（FTB Teams）应映射到本地节点 cf:ftb-teams-forge
        var nodeNameToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in results)
        {
            if (r.ModName == null || r.Id == null) continue;
            var norm = NormalizeDepName(r.ModName);
            if (norm.Length == 0) continue;
            if (nodeNameToId.TryGetValue(norm, out var existingId))
            {
                // Modrinth ID 优先于 cf:slug
                var curIsCf = r.Id.StartsWith("cf:", StringComparison.OrdinalIgnoreCase);
                var exIsCf = existingId.StartsWith("cf:", StringComparison.OrdinalIgnoreCase);
                if (!curIsCf && exIsCf) nodeNameToId[norm] = r.Id;
            }
            else
            {
                nodeNameToId[norm] = r.Id;
            }
        }
        foreach (var r in results)
        {
            for (int i = 0; i < r.Dependencies.Count; i++)
            {
                var dep = r.Dependencies[i];
                if (!dep.Id.StartsWith("cf:", StringComparison.OrdinalIgnoreCase)) continue;
                // 只处理 cf:数字（未翻译成功的 CF 依赖）
                if (!dep.Id.AsSpan(3).ToString().All(char.IsDigit)) continue;
                var norm = NormalizeDepName(dep.Name ?? "");
                if (norm.Length > 0 && nodeNameToId.TryGetValue(norm, out var mappedId))
                    r.Dependencies[i] = new DependencyInfo
                    {
                        Id = mappedId,
                        Name = dep.Name,
                        VersionRange = dep.VersionRange
                    };
            }
        }

        // ═══ 缺失前置补齐 ═══
        // 收集本地已识别的 Modrinth 项目 ID + jar 本地 modId（兼容 slug 兜底场景）
        var presentProjectIds = new HashSet<string>(
            results.Where(r => r.Id != null).Select(r => r.Id!),
            StringComparer.OrdinalIgnoreCase);
        // 找出所有 required 依赖中、本地不存在的 Modrinth 项目 ID
        var missingProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in results)
            foreach (var dep in result.Dependencies)
                if (!string.IsNullOrEmpty(dep.Id) && !presentProjectIds.Contains(dep.Id))
                    missingProjectIds.Add(dep.Id);

        if (missingProjectIds.Count > 0)
        {
            Console.WriteLine($"[Info] Missing dependencies (not in local mods): {missingProjectIds.Count}");
            // 已经有 allDepProjects；如果仍有缺失，再补查一次（防御性）
            var needLookup = missingProjectIds.Where(id => !allDepProjects.ContainsKey(id)).ToList();
            if (needLookup.Count > 0)
            {
                var extra = await _client.GetProjectsBatchAsync(needLookup);
                foreach (var kv in extra) allDepProjects[kv.Key] = kv.Value;
            }
            // 构造虚拟 ModOutputModel（用 Modrinth 项目信息填充，标记 IsMissingDep）
            foreach (var missingId in missingProjectIds)
            {
                if (results.Any(r => string.Equals(r.Id, missingId, StringComparison.OrdinalIgnoreCase)))
                    continue;
                results.Add(CreateMissingNode(missingId, allDepProjects.GetValueOrDefault(missingId), results));
                presentProjectIds.Add(missingId);
            }
        }

        // ═══ 依赖名回填：缺失前置补齐后节点已齐，名称仍为原始 ID 的换成节点名 ═══
        foreach (var result in results)
        {
            for (int j = 0; j < result.Dependencies.Count; j++)
            {
                var dep = result.Dependencies[j];
                if (dep.Name == null || string.Equals(dep.Name, dep.Id, StringComparison.OrdinalIgnoreCase))
                {
                    var node = results.FirstOrDefault(r => string.Equals(r.Id, dep.Id, StringComparison.OrdinalIgnoreCase));
                    if (node?.ModName != null && !string.Equals(node.ModName, dep.Id, StringComparison.OrdinalIgnoreCase))
                        result.Dependencies[j] = new DependencyInfo
                        {
                            Id = dep.Id,
                            Name = node.ModName,
                            VersionRange = dep.VersionRange
                        };
                }
            }
        }

        // 计算本次分析统计
        LastStats = new AnalyzeStats
        {
            TotalMods = results.Count,
            LocalMods = results.Count(m => !m.IsMissingDep),
            IdentifiedMods = results.Count(m => !string.IsNullOrEmpty(m.Id) && !m.IsMissingDep),
            UnidentifiedMods = results.Count(m => string.IsNullOrEmpty(m.Id) && !m.IsMissingDep),
            MissingDependencies = results.Count(m => m.IsMissingDep),
            ModrinthHits = versionFiles.Count,
            CfHits = cfFiles.Count,
            CacheHits = _client.CacheHits,
            NetworkQueries = _client.NetworkQueries,
        };
        sw.Stop();
        Console.WriteLine($"[Timing] AnalyzeAsync 总耗时: {sw.ElapsedMilliseconds} ms");

        return results;
    }

    /// <summary>
    /// 展开「依赖的依赖」：为缺失前置节点（及 slug 兜底识别、依赖未知的本地节点）
    /// 按指定 MC 版本 + 加载器选取代表版本，拉取其 required 依赖，逐层补齐（BFS + 防环）。
    /// 调用后 LastStats 的节点计数已同步刷新。
    /// </summary>
    public async Task ExpandMissingDependenciesAsync(List<ModOutputModel> results, string mcVersion, string loader,
        Action<int, int, string>? onProgress = null)
    {
        const int maxDepth = 5;

        void Report(int done, int total, string msg)
        {
            Console.WriteLine($"  [展开 {done}/{total}] {msg}");
            onProgress?.Invoke(done, total, msg);
        }

        // 队列起点：缺失前置节点 + slug 兜底识别的本地节点（依赖未知）
        var queue = new Queue<(ModOutputModel Node, int Depth)>();
        foreach (var r in results)
            if (r.IsMissingDep || r.IsSlugFallback)
                queue.Enqueue((r, 0));
        if (queue.Count == 0) return;

        var knownIds = new HashSet<string>(
            results.Where(r => !string.IsNullOrEmpty(r.Id)).Select(r => r.Id!),
            StringComparer.OrdinalIgnoreCase);
        var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectCache = new Dictionary<string, ModrinthProject>(StringComparer.OrdinalIgnoreCase);
        int done = 0, total = queue.Count;

        while (queue.Count > 0)
        {
            var (node, depth) = queue.Dequeue();
            done++;
            Report(done, total, $"{node.ModName ?? node.Id}");

            var id = node.Id;
            if (string.IsNullOrEmpty(id) || id.StartsWith("cf:", StringComparison.OrdinalIgnoreCase)) continue;
            if (!processed.Add(id)) continue;
            if (depth >= maxDepth) continue;

            // 代表版本：优先按节点版本号精确匹配（slug 兜底节点有 ModVersion），否则取最新
            var versions = await _client.GetVersionsByProjectAsync(id, mcVersion, loader);
            var version = PickRepresentativeVersion(versions, node.ModVersion);
            if (version == null) continue;

            // required 依赖（与主流程相同的 PCL 排除规则）
            var depIds = version.Dependencies
                .Where(d => d.DependencyType == "required" && !string.IsNullOrEmpty(d.ProjectId) && !IsExcludedDep(d.ProjectId!))
                .Select(d => d.ProjectId!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (depIds.Count == 0) continue;

            // 批量解析新增依赖的项目信息（名字/图标/中文名）
            var needLookup = depIds.Where(d => !projectCache.ContainsKey(d) && !knownIds.Contains(d)).ToList();
            if (needLookup.Count > 0)
            {
                var fetched = await _client.GetProjectsBatchAsync(needLookup);
                foreach (var kv in fetched) projectCache[kv.Key] = kv.Value;
            }

            foreach (var depId in depIds)
            {
                if (depId.Equals(id, StringComparison.OrdinalIgnoreCase)) continue; // 自依赖防环
                if (node.Dependencies.Any(d => string.Equals(d.Id, depId, StringComparison.OrdinalIgnoreCase))) continue;

                if (knownIds.Contains(depId))
                {
                    // 目标节点已存在：直接加边
                    var targetName = results.FirstOrDefault(r => string.Equals(r.Id, depId, StringComparison.OrdinalIgnoreCase))?.ModName;
                    node.Dependencies.Add(new DependencyInfo { Id = depId, Name = targetName, VersionRange = null });
                }
                else
                {
                    // 新建缺失节点并入队
                    var proj = projectCache.GetValueOrDefault(depId);
                    var missing = CreateMissingNode(depId, proj, results);
                    node.Dependencies.Add(new DependencyInfo { Id = depId, Name = missing.ModName, VersionRange = null });
                    results.Add(missing);
                    knownIds.Add(depId);
                    queue.Enqueue((missing, depth + 1));
                    total = Math.Max(total, done + queue.Count);
                }
            }
        }

        // 依赖去重（展开产生的重复边合并）
        foreach (var result in results)
        {
            var dedup = new Dictionary<string, DependencyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var dep in result.Dependencies)
            {
                if (string.IsNullOrEmpty(dep.Id)) continue;
                if (dedup.TryGetValue(dep.Id, out var existing))
                {
                    var mergedName = !string.IsNullOrEmpty(dep.Name) && dep.Name != dep.Id ? dep.Name : existing.Name;
                    dedup[dep.Id] = new DependencyInfo
                    {
                        Id = existing.Id,
                        Name = mergedName,
                        VersionRange = MergeVersionRanges(existing.VersionRange, dep.VersionRange)
                    };
                }
                else
                {
                    dedup[dep.Id] = dep;
                }
            }
            result.Dependencies = dedup.Values.ToList();
        }

        // 刷新节点计数（ModrinthHits / CfHits 等会话统计不变）
        LastStats.TotalMods = results.Count;
        LastStats.LocalMods = results.Count(m => !m.IsMissingDep);
        LastStats.IdentifiedMods = results.Count(m => !string.IsNullOrEmpty(m.Id) && !m.IsMissingDep);
        LastStats.UnidentifiedMods = results.Count(m => string.IsNullOrEmpty(m.Id) && !m.IsMissingDep);
        LastStats.MissingDependencies = results.Count(m => m.IsMissingDep);
    }

    /// <summary>选代表版本：优先版本号匹配（精确或结尾匹配，本地版本可能无 MC 前缀），否则取最新。</summary>
    private static ModrinthVersion? PickRepresentativeVersion(List<ModrinthVersion> versions, string? modVersion)
    {
        if (versions.Count == 0) return null;
        if (!string.IsNullOrEmpty(modVersion))
        {
            var exact = versions.FirstOrDefault(v =>
                string.Equals(v.VersionNumber, modVersion, StringComparison.OrdinalIgnoreCase) ||
                v.VersionNumber.EndsWith($"-{modVersion}", StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }
        return versions[0]; // 已按 date_published 降序
    }

    /// <summary>构造缺失前置虚拟节点（名字优先级：项目 Title → 依赖里记录的 name → ID）。</summary>
    private ModOutputModel CreateMissingNode(string id, ModrinthProject? proj, List<ModOutputModel> results)
    {
        return new ModOutputModel
        {
            Id = id,
            FileName = proj?.Slug != null ? $"<missing: {proj.Slug}>" : $"<missing: {id}>",
            ModName = proj?.Title
                ?? results.SelectMany(r => r.Dependencies)
                    .FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))?.Name
                ?? id,
            ModIconUrl = proj?.IconUrl,
            ModChineseName = proj != null ? _wiki.Lookup(proj.Slug) : null,
            IsMissingDep = true,
            CompatibleLoaders = proj?.Loaders
                .Select(l => LoaderMap.TryGetValue(l, out var m) ? m : l).ToList() ?? [],
            CompatibleMcVersions = proj?.GameVersions ?? [],
        };
    }

    /// <summary>
    /// 把 CF 数据交叉合并进 Modrinth 命中的 output：
    /// 依赖/版本/loader 取并集（按 Modrinth ID 去重），图标 Modrinth 优先 CF 兜底。
    /// </summary>
    private void MergeCfIntoOutput(ModOutputModel output, CfFile cfFile,
        Dictionary<int, CfMod> cfMods, Dictionary<string, string> cfSlugToMrId)
    {
        // 依赖并集（CF required → 翻译成 Modrinth ID）
        if (cfFile.Dependencies != null)
        {
            var existingIds = new HashSet<string>(output.Dependencies.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var dep in cfFile.Dependencies.Where(d => d.IsRequired))
            {
                // CF 占位项目（已删除/未命名，名称形如 project-1576061）：无有效信息，跳过
                var cfDepMod = cfMods.TryGetValue(dep.ModId, out var dm) ? dm : null;
                if (IsCfPlaceholder(cfDepMod)) continue;
                var name = cfDepMod != null ? cfDepMod.Name : dep.ModId.ToString();
                // 先按名称匹配已有依赖：同名 = 同一个 mod，复用已有 Modrinth ID（处理 CF/Modrinth slug 不一致的情况）
                var existingByName = output.Dependencies.FirstOrDefault(d =>
                    !string.IsNullOrEmpty(d.Name) &&
                    NormalizeDepName(d.Name) == NormalizeDepName(name));
                if (existingByName != null && !existingByName.Id.StartsWith("cf:", StringComparison.OrdinalIgnoreCase))
                    continue;

                string id;
                if (cfMods.TryGetValue(dep.ModId, out var dm2) &&
                    cfSlugToMrId.TryGetValue(dm2.Slug, out var mrId))
                    id = mrId;
                else
                    id = $"cf:{dep.ModId}";
                // 过滤无意义依赖（Fabric API 等翻译后为 P7dR8mSH）
                if (IsExcludedDep(id)) continue;
                if (!existingIds.Contains(id))
                {
                    output.Dependencies.Add(new DependencyInfo { Id = id, Name = name });
                    existingIds.Add(id);
                }
            }
        }

        // gameVersions 并集
        if (cfFile.GameVersions != null)
        {
            var merged = new HashSet<string>(output.CompatibleMcVersions, StringComparer.OrdinalIgnoreCase);
            foreach (var v in cfFile.GameVersions) merged.Add(v);
            output.CompatibleMcVersions = merged.ToList();
        }

        // loaders 并集
        var cfLoaders = (cfFile.SortableGameVersions ?? [])
            .Where(s => s.GameVersionTypeId == 2)
            .Select(s => s.GameVersionName ?? "")
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(l => LoaderMap.TryGetValue(StripLoaderSuffix(l).ToLowerInvariant(), out var m) ? m : l);
        var mergedLoaders = new HashSet<string>(output.CompatibleLoaders, StringComparer.OrdinalIgnoreCase);
        foreach (var l in cfLoaders) mergedLoaders.Add(l);
        output.CompatibleLoaders = mergedLoaders.ToList();

        // 具体加载器版本（neoforge-21.1.214 → 21.1.214）
        var cfLoaderVer = ExtractCfLoaderVersions(cfFile);
        if (cfLoaderVer != null) output.CompatibleLoaderVersions = cfLoaderVer;

        // 图标兜底：Modrinth 没有时用 CF logo
        if (string.IsNullOrEmpty(output.ModIconUrl))
        {
            var cfMod = cfMods.TryGetValue(cfFile.ModId, out var m) ? m : null;
            output.ModIconUrl = cfMod?.Logo?.Url;
        }
    }

    /// <summary>modId → slug 候选（camelCase → kebab-case、下划线 → 连字符、小写）。</summary>
    private static string ToSlugCandidate(string modId)
        => System.Text.RegularExpressions.Regex.Replace(modId, "([a-z0-9])([A-Z])", "$1-$2").Replace('_', '-').ToLowerInvariant();

    /// <summary>归一化依赖名称：去括号内容（平台/版本后缀）、空格、标点，小写。用于同名合并判断。</summary>
    private static string NormalizeDepName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        // 去掉圆括号 / 方括号内容（如 "YUNG's API (NeoForge) [1.20.4-1.21.1 ONLY]" → "YUNG's API"）
        var s = System.Text.RegularExpressions.Regex.Replace(name, @"\([^)]*\)", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\[[^\]]*\]", "");
        // 只保留字母数字，小写
        return new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    private static string ComputeSha1(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>合并两个版本范围字符串：优先保留非空的；若两个都非空，保留较短的（更严格的约束）。</summary>
    private static string? MergeVersionRanges(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a)) return b;
        if (string.IsNullOrEmpty(b)) return a;
        // 简单启发：长度更短更可能是更严格的范围
        return a.Length <= b.Length ? a : b;
    }

    /// <summary>验证 slug 查到的项目是否与本地元数据匹配，防止同名不同物。</summary>
    private static bool VerifyProjectMatch(ModrinthProject project, JarMetadata meta)
    {
        // 1. 加载器必须兼容：本地已知 loader 必须在项目支持的 loader 列表中
        if (!string.IsNullOrEmpty(meta.LoaderType))
        {
            var projectLoaders = project.Loaders
                .Select(l => LoaderMap.TryGetValue(l, out var m) ? m : l)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!projectLoaders.Contains(meta.LoaderType))
                return false;
        }

        // 2. 名称至少有一个方向包含对方（宽松匹配）
        if (!string.IsNullOrEmpty(meta.ModName) && !string.IsNullOrEmpty(project.Title))
        {
            var local = meta.ModName.Replace(" ", "").Replace("-", "").Replace("_", "");
            var remote = project.Title.Replace(" ", "").Replace("-", "").Replace("_", "");
            if (!local.Contains(remote, StringComparison.OrdinalIgnoreCase) &&
                !remote.Contains(local, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }
}

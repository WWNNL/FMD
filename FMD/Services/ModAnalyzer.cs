using System.Security.Cryptography;
using FMD.Models;

namespace FMD.Services;

public class ModAnalyzer
{
    private readonly ModrinthClient _client;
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
        "P7dR8mSH", "qvIfYCYJ", "minecraft", "forge", "neoforge", "javafml",
        "fabricloader", "fabric-api-base", "java",
    };

    public ModAnalyzer(ModrinthClient client, WikiDatabase wiki)
    {
        _client = client;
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

        var jarPaths = Directory.GetFiles(folderPath, "*.jar", SearchOption.AllDirectories);
        var total = jarPaths.Length;
        Console.WriteLine($"[Info] Found {total} .jar files");
        Report(0, total, "计算 SHA1...");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // ═══ 第一遍：计算所有 SHA1 + 读取本地元数据 ═══
        var jarInfos = new List<(string Path, string FileName, string Sha1, JarMetadata? Meta)>();
        for (int i = 0; i < jarPaths.Length; i++)
        {
            var path = jarPaths[i];
            var sha1 = ComputeSha1(path);
            var meta = _jarReader.Read(path);
            jarInfos.Add((path, Path.GetFileName(path), sha1, meta));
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
            .Where(d => d.DependencyType == "required" && !string.IsNullOrEmpty(d.ProjectId) && !ExcludedDeps.Contains(d.ProjectId!))
            .Select(d => d.ProjectId!)
            .Distinct()
            .ToList();
        var allDepProjects = await _client.GetProjectsBatchAsync(allDepIds);
        Console.WriteLine($"[Info] Dependency projects resolved: {allDepProjects.Count}");

        // ═══ 组装结果 ═══
        var results = new List<ModOutputModel>();
        int index = 0;
        foreach (var info in jarInfos)
        {
            index++;
            Console.WriteLine($"[{index}/{jarInfos.Count}] {info.FileName}");

            var output = new ModOutputModel { FileName = info.FileName };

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
                        .Where(d => d.DependencyType == "required" && !string.IsNullOrEmpty(d.ProjectId) && !ExcludedDeps.Contains(d.ProjectId!))
                        .Select(d => d.ProjectId!).Distinct())
                    {
                        var depName = allDepProjects.TryGetValue(depId, out var dp) ? dp.Title : null;
                        output.Dependencies.Add(new DependencyInfo { Id = depId, Name = depName, VersionRange = null });
                    }
                }

                // 补齐本地 mods.toml 声明的 required 依赖（Modrinth 漏标的也补上）
                if (info.Meta != null)
                {
                    var existing = new HashSet<string>(
                        output.Dependencies.Select(d => d.Id),
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var dep in info.Meta.Dependencies)
                    {
                        if (!string.Equals(dep.DependencyType, "required", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (string.IsNullOrEmpty(dep.ModId)) continue;
                        if (ExcludedDeps.Contains(dep.ModId)) continue;
                        if (existing.Contains(dep.ModId)) continue;
                        output.Dependencies.Add(new DependencyInfo
                        {
                            Id = dep.ModId,
                            Name = dep.ModId,
                            VersionRange = dep.VersionRange
                        });
                    }
                }

                Console.WriteLine($"    ✓ [{(output.CompatibleLoaders.Count > 0 ? string.Join(", ", output.CompatibleLoaders) : "?")}] MC [{(output.CompatibleMcVersions.Count > 0 ? string.Join(", ", output.CompatibleMcVersions) : "?")}] {output.ModName} v{output.ModVersion}");
            }
            else
            {
                // Modrinth 未命中 → 本地元数据兜底
                if (info.Meta != null)
                {
                    if (info.Meta.ModVersion != null && !info.Meta.ModVersion.Contains("${"))
                        output.ModVersion = info.Meta.ModVersion;
                    output.ModName = info.Meta.ModName;
                    output.CompatibleMcVersions = info.Meta.McVersions;
                    output.CompatibleLoaderVersions = info.Meta.LoaderVersionRange;
                    if (info.Meta.LoaderType != null)
                        output.CompatibleLoaders = [info.Meta.LoaderType];
                    foreach (var dep in info.Meta.Dependencies)
                    {
                        // 只保留 required 依赖；optional/embedded 不强制连线
                        if (!string.Equals(dep.DependencyType, "required", StringComparison.OrdinalIgnoreCase))
                            continue;
                        output.Dependencies.Add(new DependencyInfo { Id = dep.ModId, Name = dep.ModId, VersionRange = dep.VersionRange });
                    }

                    Console.WriteLine($"    ⚠ Local [{output.CompatibleLoaders.FirstOrDefault() ?? "?"}] MC [{(output.CompatibleMcVersions.Count > 0 ? string.Join(", ", output.CompatibleMcVersions) : "?")}] {output.ModName ?? "?"}");
                }
                else
                {
                    Console.WriteLine("    ✗ Not found");
                }
            }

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

        // ═══ 依赖 ID 翻译：本地 modId → Modrinth 项目 ID ═══
        var modIdToProjectId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < results.Count; i++)
        {
            var meta = jarInfos[i].Meta;
            if (meta?.ModId == null) continue;
            var projectId = results[i].Id;
            if (string.IsNullOrEmpty(projectId)) continue;
            modIdToProjectId[meta.ModId] = projectId;
        }

        foreach (var result in results)
        {
            for (int j = 0; j < result.Dependencies.Count; j++)
            {
                var dep = result.Dependencies[j];
                if (modIdToProjectId.TryGetValue(dep.Id, out var translatedId))
                {
                    var targetName = results.FirstOrDefault(r => r.Id == translatedId)?.ModName;
                    result.Dependencies[j] = new DependencyInfo
                    {
                        Id = translatedId,
                        Name = targetName ?? dep.Name,
                        VersionRange = dep.VersionRange
                    };
                }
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
            // 对仍未在 allDepProjects 的 missingProjectId 尝试按 slug 查 Modrinth
            // 处理「本地 modId 形式」依赖（例如 Sable 在 Modrinth 上 ID 是 T9PomCSv，但
            // 本地 mods.toml 写的是 modId "sable"，否则会出现两个虚拟占位节点）
            var slugIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var slugQueries = new List<(string OriginalId, List<string> Candidates)>();
            foreach (var id in missingProjectIds)
            {
                if (allDepProjects.ContainsKey(id)) continue;
                // 跳过明显是 Modrinth hash 的 ID（长度 8、base62 等）
                if (id.Length > 32) continue;
                var candidates = new List<string> { id };
                var kebab = System.Text.RegularExpressions.Regex.Replace(id, "([a-z0-9])([A-Z])", "$1-$2").ToLowerInvariant();
                if (kebab != id) candidates.Add(kebab);
                slugQueries.Add((id, candidates));
            }
            // 并发查所有候选
            var allSlugLookups = new List<(string Orig, List<string> Cands, ModrinthProject? Result)>();
            foreach (var (orig, cands) in slugQueries)
            {
                var lookupResults = await _client.TryGetProjectsBySlugBatchAsync(cands);
                for (int k = 0; k < cands.Count; k++)
                    if (lookupResults[k] != null)
                    {
                        allSlugLookups.Add((orig, cands, lookupResults[k]));
                        break;
                    }
            }
            foreach (var (orig, _, proj) in allSlugLookups)
            {
                if (proj != null)
                {
                    slugIdMap[orig] = proj.Id;
                    allDepProjects[proj.Id] = proj;
                }
            }
            // 把依赖中 slug 形式的 dep.Id 替换成真实 Modrinth 项目 ID
            if (slugIdMap.Count > 0)
            {
                foreach (var r in results)
                    for (int i = 0; i < r.Dependencies.Count; i++)
                        if (slugIdMap.TryGetValue(r.Dependencies[i].Id, out var realId))
                            r.Dependencies[i] = new DependencyInfo
                            {
                                Id = realId,
                                Name = allDepProjects[realId].Title,
                                VersionRange = r.Dependencies[i].VersionRange
                            };
                // 重建 missingProjectIds：基于替换后的 Id
                missingProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in results)
                    foreach (var dep in r.Dependencies)
                        if (!string.IsNullOrEmpty(dep.Id) && !presentProjectIds.Contains(dep.Id))
                            missingProjectIds.Add(dep.Id);
            }
            // 构造虚拟 ModOutputModel（用 Modrinth 项目信息填充，标记 IsMissingDep）
            foreach (var missingId in missingProjectIds)
            {
                if (results.Any(r => string.Equals(r.Id, missingId, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var proj = allDepProjects.GetValueOrDefault(missingId);
                var missing = new ModOutputModel
                {
                    Id = missingId,
                    FileName = proj?.Slug != null ? $"<missing: {proj.Slug}>" : $"<missing: {missingId}>",
                    ModName = proj?.Title ?? missingId,
                    ModIconUrl = proj?.IconUrl,
                    ModChineseName = proj != null ? _wiki.Lookup(proj.Slug) : null,
                    IsMissingDep = true,
                };
                if (proj != null)
                {
                    missing.CompatibleLoaders = proj.Loaders
                        .Select(l => LoaderMap.TryGetValue(l, out var m) ? m : l).ToList();
                    missing.CompatibleMcVersions = proj.GameVersions;
                }
                results.Add(missing);
                presentProjectIds.Add(missingId);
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
            CacheHits = _client.CacheHits,
            NetworkQueries = _client.NetworkQueries,
        };
        sw.Stop();
        Console.WriteLine($"[Timing] AnalyzeAsync 总耗时: {sw.ElapsedMilliseconds} ms");

        return results;
    }

    private static string ComputeSha1(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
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

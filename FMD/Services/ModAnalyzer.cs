using System.Security.Cryptography;
using FMD.Models;

namespace FMD.Services;

public class ModAnalyzer
{
    private readonly ModrinthClient _client;
    private readonly WikiDatabase _wiki;
    private readonly JarMetadataReader _jarReader;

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

        if (!Directory.Exists(folderPath))
        {
            Console.Error.WriteLine($"[Error] Directory not found: {folderPath}");
            return [];
        }

        var jarPaths = Directory.GetFiles(folderPath, "*.jar", SearchOption.AllDirectories);
        var total = jarPaths.Length;
        Console.WriteLine($"[Info] Found {total} .jar files");
        Report(0, total, "计算 SHA1...");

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
                        output.Dependencies.Add(new DependencyInfo { Id = dep.ModId, Name = dep.ModId, VersionRange = dep.VersionRange });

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

        return results;
    }

    private static string ComputeSha1(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
    }
}

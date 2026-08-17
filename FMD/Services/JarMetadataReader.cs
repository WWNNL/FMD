using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FMD.Services;

public class JarMetadataReader
{
    public JarMetadata? Read(string jarPath)
    {
        var fileName = Path.GetFileName(jarPath);
        JarMetadata? meta = null;

        try
        {
            using var archive = ZipFile.OpenRead(jarPath);

            var fabricEntry = archive.GetEntry("fabric.mod.json");
            if (fabricEntry != null)
            {
                meta = ParseFabricModJson(fabricEntry);
            }
            else
            {
                var tomlEntry = archive.GetEntry("META-INF/mods.toml")
                    ?? archive.GetEntry("META-INF/neoforge.mods.toml");
                if (tomlEntry != null)
                {
                    meta = ParseModsToml(tomlEntry);
                }
                else
                {
                    var mcmodEntry = archive.GetEntry("mcmod.info");
                    if (mcmodEntry != null)
                    {
                        meta = ParseMcmodInfo(mcmodEntry);
                    }
                    else
                    {
                        var manifestEntry = archive.GetEntry("META-INF/MANIFEST.MF");
                        if (manifestEntry != null)
                            meta = ParseManifest(manifestEntry);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [Warn] Failed to read jar metadata: {ex.Message}");
        }

        // 如果本地元数据没有 loader 信息，从文件名推断
        if (meta != null && string.IsNullOrEmpty(meta.LoaderType))
            meta.LoaderType = InferLoaderFromFileName(fileName);

        // 如果完全没有元数据（如 kotlinforforge），也尝试从文件名推断
        if (meta == null)
        {
            var inferredLoader = InferLoaderFromFileName(fileName);
            if (inferredLoader != null)
                meta = new JarMetadata { LoaderType = inferredLoader };
        }

        return meta;
    }

    /// <summary>从文件名推断加载器类型。</summary>
    public static string? InferLoaderFromFileName(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("neoforge") || lower.Contains("neo-forge")) return "NeoForge";
        if (lower.Contains("forge") && !lower.Contains("neoforge") && !lower.Contains("neo-forge")) return "Forge";
        if (lower.Contains("fabric") && !lower.Contains("quilt")) return "Fabric";
        if (lower.Contains("quilt")) return "Quilt";
        if (lower.Contains("liteloader")) return "LiteLoader";
        return null;
    }

    private static JarMetadata? ParseFabricModJson(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        var meta = new JarMetadata { LoaderType = "Fabric" };

        if (root.TryGetProperty("id", out var idProp)) meta.ModId = idProp.GetString();
        if (root.TryGetProperty("name", out var nameProp)) meta.ModName = nameProp.GetString();
        if (root.TryGetProperty("version", out var verProp)) meta.ModVersion = verProp.GetString();
        if (root.TryGetProperty("icon", out var iconProp)) meta.IconPath = iconProp.GetString();

        // 依赖：平台 API 可能漏标（如 CF 只标了部分），jar 内声明一并收集，分析器侧仅保留可解析的
        if (root.TryGetProperty("depends", out var dependsProp) && dependsProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var dep in dependsProp.EnumerateObject())
            {
                if (dep.Name == "minecraft")
                {
                    meta.McVersionRange = dep.Value.GetString();
                    meta.McVersions = ExtractMcVersionsFromRange(meta.McVersionRange);
                    continue;
                }
                if (dep.Name is "fabricloader" or "java") continue;
                string? depVer = dep.Value.ValueKind switch
                {
                    JsonValueKind.String => dep.Value.GetString(),
                    JsonValueKind.Array => string.Join(" || ", dep.Value.EnumerateArray().Select(v => v.GetString())),
                    _ => null
                };
                meta.Dependencies.Add(new JarDependency { ModId = dep.Name, VersionRange = depVer, DependencyType = "required" });
            }
        }

        return meta;
    }

    private static JarMetadata? ParseModsToml(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        var content = new StreamReader(stream).ReadToEnd();
        var meta = new JarMetadata();

        // modLoader → loader type
        var modLoaderMatch = Regex.Match(content, @"^\s*modLoader\s*=\s*[""']([^""']+)[""']", RegexOptions.Multiline);
        if (modLoaderMatch.Success)
        {
            meta.LoaderType = modLoaderMatch.Groups[1].Value.ToLowerInvariant() switch
            {
                "javafml" => "NeoForge",
                "lowcodelanguage" => "NeoForge",
                var l => l
            };
        }

        // loaderVersion
        var lvMatch = Regex.Match(content, @"^\s*loaderVersion\s*=\s*[""']\[?([^,""']+)", RegexOptions.Multiline);
        if (lvMatch.Success) meta.LoaderVersionRange = lvMatch.Groups[1].Value;

        // [[mods]] block（块以下一个 [[ 结束；[^\n]* 允许 `]] #注释` 行尾）
        var modsMatch = Regex.Match(content, @"\[\[mods\]\][^\n]*\n(.*?)(?=\[\[|\z)", RegexOptions.Singleline);
        if (modsMatch.Success)
        {
            var block = modsMatch.Groups[1].Value;
            meta.ModId = ExtractTomlValue(block, "modId");
            meta.ModName = ExtractTomlValue(block, "displayName");
            var ver = ExtractTomlValue(block, "version");
            // 过滤掉 Gradle 占位符
            if (ver != null && !ver.Contains("${")) meta.ModVersion = ver;
            meta.IconPath = ExtractTomlValue(block, "logoFile");
        }

        // [[dependencies.xxx]] → 收集依赖声明 + Minecraft 版本要求
        // 块以下一个 [[ 或文件结尾结束（非贪婪）；[^\n]* 允许 `]] #注释` 行尾
        foreach (Match dm in Regex.Matches(content, @"\[\[dependencies\.([^\]]+)\]\][^\n]*\n(.*?)(?=\[\[|\z)", RegexOptions.Singleline))
        {
            var depName = dm.Groups[1].Value.Trim('"'); // 去掉引号：[[dependencies."modid"]] → modid
            var block = dm.Groups[2].Value;
            var depModId = ExtractTomlValue(block, "modId");
            var depType = ExtractTomlValue(block, "type") ?? "required";

            if (depName == meta.ModId && depModId == "minecraft")
            {
                meta.McVersionRange = ExtractTomlValue(block, "versionRange");
                meta.McVersions = ExtractMcVersionsFromTomlRange(meta.McVersionRange);
                continue;
            }
            if (depModId is null or "minecraft" or "forge" or "neoforge" or "javafml") continue;

            if (depName == meta.ModId)
                meta.Dependencies.Add(new JarDependency
                {
                    ModId = depModId,
                    VersionRange = ExtractTomlValue(block, "versionRange"),
                    DependencyType = depType
                });
        }

        return string.IsNullOrEmpty(meta.ModId) ? null : meta;
    }

    private static string? ExtractTomlValue(string block, string key)
    {
        // 兼容单引号与双引号（部分 mod 的 mods.toml 用单引号，如 modId = 'mmr'）
        var m = Regex.Match(block, $@"^\s*{Regex.Escape(key)}\s*=\s*[""']([^""']*)[""']", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static JarMetadata? ParseMcmodInfo(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        var meta = new JarMetadata { LoaderType = "Forge" };

        JsonElement obj = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 ? root[0] : root;
        if (obj.ValueKind != JsonValueKind.Object) return null;

        if (obj.TryGetProperty("modid", out var p)) meta.ModId = p.GetString();
        if (obj.TryGetProperty("name", out var n)) meta.ModName = n.GetString();
        if (obj.TryGetProperty("version", out var v)) meta.ModVersion = v.GetString();
        if (obj.TryGetProperty("logoFile", out var l)) meta.IconPath = l.GetString();
        if (obj.TryGetProperty("mcversion", out var mc)) meta.McVersions = [mc.GetString()!];

        return string.IsNullOrEmpty(meta.ModId) ? null : meta;
    }

    private static JarMetadata? ParseManifest(ZipArchiveEntry entry)
    {
        var content = new StreamReader(entry.Open()).ReadToEnd();
        var meta = new JarMetadata();
        foreach (var line in content.Split('\n'))
        {
            var t = line.Trim();
            var ci = t.IndexOf(':');
            if (ci < 0) continue;
            var k = t[..ci].Trim();
            var v = t[(ci + 1)..].Trim();
            switch (k)
            {
                case "Implementation-Title": meta.ModName = v; break;
                case "Implementation-Version": meta.ModVersion = v; break;
                case "Specification-Title": meta.ModName ??= v; break;
                case "Specification-Version": meta.ModVersion ??= v; break;
            }
        }
        return string.IsNullOrEmpty(meta.ModName) ? null : meta;
    }

    private static List<string> ExtractMcVersionsFromRange(string? range)
    {
        if (string.IsNullOrEmpty(range)) return [];
        return Regex.Matches(range, @"(\d+\.\d+(?:\.\d+)?)").Select(m => m.Value).Distinct().ToList();
    }

    private static List<string> ExtractMcVersionsFromTomlRange(string? range)
    {
        if (string.IsNullOrEmpty(range)) return [];
        return Regex.Matches(range, @"(\d+\.\d+(?:\.\d+)?)").Select(m => m.Value).Distinct().ToList();
    }
}

public class JarMetadata
{
    public string? ModId { get; set; }
    public string? ModName { get; set; }
    public string? ModVersion { get; set; }
    public string? IconPath { get; set; }
    public string? Website { get; set; }
    public string? ParentMod { get; set; }
    public string? LoaderType { get; set; }
    public string? LoaderVersionRange { get; set; }
    public string? McVersionRange { get; set; }
    public List<string> McVersions { get; set; } = [];
    /// <summary>jar 内声明的依赖（平台 API 可能漏标，分析器侧仅保留可解析的）。</summary>
    public List<JarDependency> Dependencies { get; set; } = [];
}

/// <summary>jar 内声明的一条依赖。</summary>
public class JarDependency
{
    public string ModId { get; set; } = "";
    public string? VersionRange { get; set; }
    /// <summary>"required" / "optional" / "incompatible" / "embedded"。缺省按 required 处理（容错旧版 jar）。</summary>
    public string DependencyType { get; set; } = "required";
}

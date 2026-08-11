using System.Text;

namespace FMD.Services;

/// <summary>
/// 加载 PCL 的 WikiEntries.txt 中文名数据库，通过 Slug 或 ModName 查找中文译名。
/// </summary>
public class WikiDatabase
{
    private readonly Dictionary<string, string> _slugToChineseName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _normalizedSlugToName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _englishNameToChinese = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _slugToChineseName.Count;

    public void Load(string filePath)
    {
        if (!File.Exists(filePath))
        {
            Console.Error.WriteLine($"[Warn] WikiEntries.txt not found at: {filePath}");
            return;
        }

        var lines = File.ReadAllLines(filePath, Encoding.UTF8);
        if (lines.Length < 2) return;

        var dataLines = lines.Take(lines.Length - 1).ToList();

        foreach (var line in dataLines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            foreach (var entryData in line.Split('¨'))
            {
                var parts = entryData.Split('|');
                if (parts.Length < 2) continue;

                var slugPart = parts[0];
                var rawChineseName = parts[^1];
                string? modrinthSlug = null;

                // 解析 Slug
                if (slugPart.StartsWith('@'))
                    modrinthSlug = slugPart[1..];
                else if (slugPart.EndsWith('@'))
                    modrinthSlug = slugPart.TrimEnd('@');
                else if (slugPart.Contains('@'))
                    modrinthSlug = slugPart.Split('@')[1];
                else
                    continue; // 仅 CurseForge，跳过

                if (string.IsNullOrEmpty(modrinthSlug)) continue;

                // 处理 * 占位符
                var chineseName = rawChineseName;
                string? englishName = null;
                if (chineseName.Contains('*'))
                {
                    englishName = modrinthSlug.Replace("-", " ").Capitalize();
                    chineseName = chineseName.Replace("*", $" ({englishName})");
                }
                else
                {
                    // 从中文名中提取英文名，格式如 "JEI物品管理器 (Just Enough Items)"
                    var bracketStart = chineseName.LastIndexOf(" (");
                    if (bracketStart > 0 && chineseName.EndsWith(')'))
                    {
                        englishName = chineseName[(bracketStart + 2)..^1];
                    }
                }

                _slugToChineseName[modrinthSlug] = chineseName;
                // 归一化 slug：去掉 - 和 _
                _normalizedSlugToName[modrinthSlug.Replace("-", "").Replace("_", "")] = chineseName;
                // 英文名索引
                if (englishName != null)
                    _englishNameToChinese[englishName] = chineseName;
            }
        }

        Console.WriteLine($"[Info] Loaded {_slugToChineseName.Count} Chinese names from WikiEntries");
    }

    /// <summary>根据 Modrinth Slug 查找。</summary>
    public string? Lookup(string slug)
        => !string.IsNullOrEmpty(slug) && _slugToChineseName.TryGetValue(slug, out var n) ? n : null;

    /// <summary>
    /// 根据 modId 或 modName 模糊查找中文名。
    /// 适用于本地元数据降级场景。
    /// </summary>
    public string? LookupByName(string? modName)
    {
        if (string.IsNullOrEmpty(modName)) return null;

        // 1. 直接用英文名精确匹配（如 "Just Enough Items"）
        if (_englishNameToChinese.TryGetValue(modName, out var result))
            return result;

        // 2. 归一化后匹配 slug（去掉 -_ 空格后对比）
        var normalized = modName.Replace("-", "").Replace("_", "").Replace(" ", "").Replace("'", "");
        if (_normalizedSlugToName.TryGetValue(normalized, out result))
            return result;

        return null;
    }
}

internal static class StringExtensions
{
    public static string Capitalize(this string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var words = input.Split(' ');
        for (int i = 0; i < words.Length; i++)
            if (words[i].Length > 0)
                words[i] = char.ToUpperInvariant(words[i][0]) + words[i][1..];
        return string.Join(" ", words);
    }
}

using System.Text.Json;
using FMD.Models;
using FMD.Services;

namespace FMD;

class Program
{
    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("=== FMD — Fuck Mod Dependency ===");
        Console.WriteLine();

        if (args.Length < 1)
        {
            Console.WriteLine("Usage: FMD <mods-folder-path> [output-json-path]");
            Console.WriteLine("  <mods-folder-path>  : folder containing .jar mod files");
            Console.WriteLine("  [output-json-path]  : output JSON file path (default: ./mods.json)");
            return 1;
        }

        var folderPath = args[0];
        var outputPath = args.Length >= 2 ? args[1] : "mods.json";

        if (!Path.IsPathRooted(outputPath))
            outputPath = Path.Combine(Directory.GetCurrentDirectory(), outputPath);

        if (!Directory.Exists(folderPath))
        {
            Console.Error.WriteLine($"[Error] Folder not found: {folderPath}");
            return 1;
        }

        // 加载中文名数据库
        var wikiDb = new WikiDatabase();
        var wikiPath = FindWikiEntries();
        if (wikiPath != null)
            wikiDb.Load(wikiPath);
        else
            Console.WriteLine("[Info] WikiEntries.txt not found — Chinese names will be unavailable");

        Console.WriteLine();

// 创建客户端和分析器
        var cache = new CacheStore();
        cache.Load();
        var client = new ModrinthClient(verbose: true, cache: cache);

        // 读取设置：CF KEY（可选）
        var settings = new SettingsStore();
        settings.Load();
        CurseForgeClient? cfClient = null;
        if (!string.IsNullOrWhiteSpace(settings.CurseForgeApiKey))
        {
            cfClient = new CurseForgeClient();
            cfClient.SetApiKey(settings.CurseForgeApiKey);
            Console.WriteLine("[Info] CurseForge enabled");
        }
        else
        {
            Console.WriteLine("[Info] CurseForge disabled (no API key in settings)");
        }

        var analyzer = new ModAnalyzer(client, wikiDb, cfClient, cache);

        // 执行分析
        Console.WriteLine($"[Info] Analyzing mods in: {folderPath}");
        Console.WriteLine();

        var results = await analyzer.AnalyzeAsync(folderPath);

        // 保存缓存
        cache.Save();
        Console.WriteLine($"[Info] Cache saved: {cache.FilePath}");

        // 输出结果
        var output = new ModOutputRoot { Mods = results };
        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var jsonString = JsonSerializer.Serialize(output, jsonOptions);

        File.WriteAllText(outputPath, jsonString, System.Text.Encoding.UTF8);
        Console.WriteLine();
        Console.WriteLine($"[Done] Output written to: {outputPath}");
        Console.WriteLine($"[Done] Total mods analyzed: {results.Count}");
        Console.WriteLine($"[Done] Modrinth hits: {results.Count(m => !string.IsNullOrEmpty(m.ModName))}");
        Console.WriteLine($"[Done] Chinese names resolved: {results.Count(m => m.ModChineseName != null)}");

        return 0;
    }

    private static string? FindWikiEntries()
    {
        var exeDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(exeDir, "Data", "WikiEntries.txt"),
            Path.Combine(exeDir, "WikiEntries.txt"),
            Path.Combine(Directory.GetCurrentDirectory(), "Data", "WikiEntries.txt"),
            Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "Data", "WikiEntries.txt"),
            "/tmp/PCL/PCLCS/Resource/WikiEntries.txt",
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                Console.WriteLine($"[Info] Found WikiEntries at: {path}");
                return path;
            }
        }

        return null;
    }
}

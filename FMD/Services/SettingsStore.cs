using System.Text.Json;
using System.Text.Json.Serialization;

namespace FMD.Services;

/// <summary>
/// 用户配置存储：CF API KEY、刷新间隔等。
/// 写入 %APPDATA%/FMD/settings.json（Windows 用户级配置）。
/// </summary>
public class SettingsStore
{
    private readonly string _path;
    private SettingsData _data = new();
    private static readonly object _lock = new();

    public SettingsStore()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dir = Path.Combine(appData, "FMD");
        _path = Path.Combine(dir, "settings.json");
    }

    public SettingsStore(string path)
    {
        _path = path;
    }

    public string FilePath => _path;

    public string? CurseForgeApiKey
    {
        get { lock (_lock) return _data.CurseForgeApiKey; }
        set { lock (_lock) _data.CurseForgeApiKey = value; }
    }

    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_path)) return;
                var json = File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize<SettingsData>(json);
                if (loaded != null) _data = loaded;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Settings] Load failed: {ex.Message}");
                _data = new SettingsData();
            }
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                };
                File.WriteAllText(_path, JsonSerializer.Serialize(_data, options), System.Text.Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Settings] Save failed: {ex.Message}");
            }
        }
    }
}

public class SettingsData
{
    [JsonPropertyName("curseForgeApiKey")]
    public string? CurseForgeApiKey { get; set; }
}
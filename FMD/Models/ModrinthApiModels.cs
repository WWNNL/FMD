using System.Text.Json.Serialization;

namespace FMD.Models;

// ——— Request ———

public class VersionFilesRequest
{
    [JsonPropertyName("hashes")]
    public List<string> Hashes { get; set; } = [];
    [JsonPropertyName("algorithm")]
    public string? Algorithm { get; set; }
}

// ——— Response: POST /v2/version_files ———
// 返回的对象包含项目信息 + 版本信息（version_id 在 v2 中通常为 null）

public class ModrinthVersionFile
{
    [JsonPropertyName("project_id")]
    public string ProjectId { get; set; } = "";

    [JsonPropertyName("version_number")]
    public string? VersionNumber { get; set; }

    [JsonPropertyName("game_versions")]
    public List<string>? GameVersions { get; set; }

    [JsonPropertyName("loaders")]
    public List<string>? Loaders { get; set; }

    [JsonPropertyName("dependencies")]
    public List<ModrinthDependency>? Dependencies { get; set; }

    [JsonPropertyName("filename")]
    public string? Filename { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

// ——— GET /v2/project/{id} ———

public class ModrinthProject
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("slug")]
    public string Slug { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("icon_url")]
    public string? IconUrl { get; set; }

    [JsonPropertyName("loaders")]
    public List<string> Loaders { get; set; } = [];

    [JsonPropertyName("game_versions")]
    public List<string> GameVersions { get; set; } = [];
}

// ——— GET /v2/version/{id} ———

public class ModrinthVersion
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("project_id")]
    public string ProjectId { get; set; } = "";

    [JsonPropertyName("version_number")]
    public string VersionNumber { get; set; } = "";

    [JsonPropertyName("game_versions")]
    public List<string> GameVersions { get; set; } = [];

    [JsonPropertyName("loaders")]
    public List<string> Loaders { get; set; } = [];

    [JsonPropertyName("dependencies")]
    public List<ModrinthDependency> Dependencies { get; set; } = [];

    [JsonPropertyName("date_published")]
    public DateTime DatePublished { get; set; }
}

public class ModrinthDependency
{
    [JsonPropertyName("project_id")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("version_id")]
    public string? VersionId { get; set; }

    [JsonPropertyName("dependency_type")]
    public string DependencyType { get; set; } = "";
}

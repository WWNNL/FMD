using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FMD.UI.ViewModels;

/// <summary>
/// 主编辑器视图模型。
/// </summary>
public partial class EditorViewModel : ObservableObject
{
    [ObservableProperty] private string _zoomLabel = "100%";
    [ObservableProperty] private string _statusText = "选择文件夹以加载 Mod";
    [ObservableProperty] private bool _isLoading;

    /// <summary>统计信息：用于左下角面板</summary>
    [ObservableProperty] private int _totalMods;
    [ObservableProperty] private int _localMods;
    [ObservableProperty] private int _identifiedMods;
    [ObservableProperty] private int _unidentifiedMods;
    [ObservableProperty] private int _missingDeps;
    [ObservableProperty] private int _duplicateCount;
    [ObservableProperty] private int _modrinthHits;
    [ObservableProperty] private int _cfHits;
    [ObservableProperty] private int _cacheHits;
    [ObservableProperty] private int _networkQueries;

    /// <summary>右上角选项框：MC 版本 / 加载器 / 加载器版本（仅记录选择，暂不联动依赖图）</summary>
    public ObservableCollection<string> McVersionOptions { get; } = [];
    public ObservableCollection<string> LoaderOptions { get; } = [];
    public ObservableCollection<string> LoaderVersionOptions { get; } = [];
    [ObservableProperty] private string? _selectedMcVersion;
    [ObservableProperty] private string? _selectedLoader;
    [ObservableProperty] private string? _selectedLoaderVersion;
    /// <summary>第三框是否可用（需要已选中具体的 MC 版本与加载器）。</summary>
    [ObservableProperty] private bool _isLoaderVersionEnabled;

    /// <summary>右上角信息面板：选中 mod 的详情</summary>
    [ObservableProperty] private string _infoFileName = "未选中任何 mod";
    [ObservableProperty] private string _infoVersion = "-";
    [ObservableProperty] private string _infoMcVersions = "-";
    [ObservableProperty] private string _infoLoaders = "-";
    [ObservableProperty] private string _infoLoaderVersion = "-";

    /// <summary>所有 Mod 方块</summary>
    public ObservableCollection<ModBoxViewModel> ModBoxes { get; } = [];

    /// <summary>依赖连线</summary>
    public ObservableCollection<ConnectionViewModel> Connections { get; } = [];
}

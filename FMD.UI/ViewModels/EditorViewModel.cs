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
    [ObservableProperty] private int _modrinthHits;
    [ObservableProperty] private int _cfHits;
    [ObservableProperty] private int _cacheHits;
    [ObservableProperty] private int _networkQueries;

    /// <summary>所有 Mod 方块</summary>
    public ObservableCollection<ModBoxViewModel> ModBoxes { get; } = [];

    /// <summary>依赖连线</summary>
    public ObservableCollection<ConnectionViewModel> Connections { get; } = [];
}

using CommunityToolkit.Mvvm.ComponentModel;

namespace FMD.UI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    /// <summary>蓝图网格大小（像素）</summary>
    [ObservableProperty] private double _gridSize = 40;
    /// <summary>当前缩放比例（用于显示）</summary>
    [ObservableProperty] private string _zoomLabel = "100%";
}

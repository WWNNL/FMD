using CommunityToolkit.Mvvm.ComponentModel;

namespace FMD.UI.ViewModels;

/// <summary>
/// 一条依赖连线。
/// </summary>
public partial class ConnectionViewModel : ObservableObject
{
    public ModBoxViewModel Source { get; }
    public ModBoxViewModel Target { get; }

    /// <summary>源方块中心 X</summary>
    [ObservableProperty] private double _x1;
    /// <summary>源方块中心 Y</summary>
    [ObservableProperty] private double _y1;
    /// <summary>目标方块中心 X</summary>
    [ObservableProperty] private double _x2;
    /// <summary>目标方块中心 Y</summary>
    [ObservableProperty] private double _y2;

    private const double Half = ModBoxViewModel.BoxSize / 2;

    public ConnectionViewModel(ModBoxViewModel source, ModBoxViewModel target)
    {
        Source = source;
        Target = target;
        UpdatePositions();
    }

    public void UpdatePositions()
    {
        X1 = Source.X + Half;
        Y1 = Source.Y + Half;
        X2 = Target.X + Half;
        Y2 = Target.Y + Half;
    }
}

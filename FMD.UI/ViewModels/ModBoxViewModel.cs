using CommunityToolkit.Mvvm.ComponentModel;
using FMD.Models;

namespace FMD.UI.ViewModels;

/// <summary>
/// 画布上的一个 Mod 方块。
/// </summary>
public partial class ModBoxViewModel : ObservableObject
{
    public ModOutputModel Data { get; }

    [ObservableProperty] private double _x;
    [ObservableProperty] private double _y;
    [ObservableProperty] private bool _isSelected;

    public const double BoxSize = 80;

    /// <summary>显示名称：中文优先</summary>
    public string DisplayName => Data.ModChineseName ?? Data.ModName ?? Data.FileName;

    public ModBoxViewModel(ModOutputModel data, double x, double y)
    {
        Data = data;
        X = x;
        Y = y;
    }
}

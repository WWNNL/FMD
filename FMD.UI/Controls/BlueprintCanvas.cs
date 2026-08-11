using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FMD.UI.Controls;

/// <summary>
/// 蓝图网格背景。使用自定义 Render 绘制，无限延伸，无抖动。
/// </summary>
public class BlueprintGrid : Control
{
    public static readonly StyledProperty<double> GridSizeProperty =
        AvaloniaProperty.Register<BlueprintGrid, double>(nameof(GridSize), 40);
    public static readonly StyledProperty<double> BigGridFactorProperty =
        AvaloniaProperty.Register<BlueprintGrid, double>(nameof(BigGridFactor), 5);
    public static readonly StyledProperty<Color> BgColorProperty =
        AvaloniaProperty.Register<BlueprintGrid, Color>(nameof(BgColor), Color.FromRgb(26, 58, 92));
    public static readonly StyledProperty<Color> SmallLineColorProperty =
        AvaloniaProperty.Register<BlueprintGrid, Color>(nameof(SmallLineColor), Color.FromRgb(42, 90, 140));
    public static readonly StyledProperty<Color> BigLineColorProperty =
        AvaloniaProperty.Register<BlueprintGrid, Color>(nameof(BigLineColor), Color.FromRgb(58, 106, 156));

    public double GridSize { get => GetValue(GridSizeProperty); set => SetValue(GridSizeProperty, value); }
    public double BigGridFactor { get => GetValue(BigGridFactorProperty); set => SetValue(BigGridFactorProperty, value); }
    public Color BgColor { get => GetValue(BgColorProperty); set => SetValue(BgColorProperty, value); }
    public Color SmallLineColor { get => GetValue(SmallLineColorProperty); set => SetValue(SmallLineColorProperty, value); }
    public Color BigLineColor { get => GetValue(BigLineColorProperty); set => SetValue(BigLineColorProperty, value); }

    private readonly SolidColorBrush _bgBrush;
    private readonly Pen _smallPen;
    private readonly Pen _bigPen;

    public BlueprintGrid()
    {
        _bgBrush = new SolidColorBrush(BgColor);
        _smallPen = new Pen(new SolidColorBrush(SmallLineColor), 0.5);
        _bigPen = new Pen(new SolidColorBrush(BigLineColor), 1);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        var gridSize = GridSize;
        var bigGrid = gridSize * BigGridFactor;

        _bgBrush.Color = BgColor;
        (_smallPen.Brush as SolidColorBrush)!.Color = SmallLineColor;
        (_bigPen.Brush as SolidColorBrush)!.Color = BigLineColor;

        // 背景
        context.FillRectangle(_bgBrush, bounds);

        // 小网格线
        double sx = Math.Floor(bounds.X / gridSize) * gridSize;
        double sy = Math.Floor(bounds.Y / gridSize) * gridSize;
        for (double x = sx; x <= bounds.Right; x += gridSize)
            context.DrawLine(_smallPen, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
        for (double y = sy; y <= bounds.Bottom; y += gridSize)
            context.DrawLine(_smallPen, new Point(bounds.Left, y), new Point(bounds.Right, y));

        // 大网格线
        sx = Math.Floor(bounds.X / bigGrid) * bigGrid;
        sy = Math.Floor(bounds.Y / bigGrid) * bigGrid;
        for (double x = sx; x <= bounds.Right; x += bigGrid)
            context.DrawLine(_bigPen, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
        for (double y = sy; y <= bounds.Bottom; y += bigGrid)
            context.DrawLine(_bigPen, new Point(bounds.Left, y), new Point(bounds.Right, y));
    }
}

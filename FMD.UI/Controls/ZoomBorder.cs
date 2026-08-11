using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace FMD.UI.Controls;

/// <summary>
/// 可缩放/平移的内容容器。
/// 鼠标滚轮缩放，中键按住拖拽平移。
/// 网格背景通过 DrawingBrush Transform 与视口同步，无抖动。
/// </summary>
public class ZoomBorder : Border
{
    private readonly ScaleTransform _scale;
    private readonly TranslateTransform _translate;
    private readonly TransformGroup _viewportTransform;

    private readonly DrawingBrush _smallGridBrush;
    private readonly DrawingBrush _bigGridBrush;

    private Point _lastMouse;
    private bool _isPanning;

    public static readonly StyledProperty<double> GridSizeProperty =
        AvaloniaProperty.Register<ZoomBorder, double>(nameof(GridSize), 40);
    public static readonly StyledProperty<double> BigGridFactorProperty =
        AvaloniaProperty.Register<ZoomBorder, double>(nameof(BigGridFactor), 5);
    public static readonly StyledProperty<double> MinScaleProperty =
        AvaloniaProperty.Register<ZoomBorder, double>(nameof(MinScale), 0.1);
    public static readonly StyledProperty<double> MaxScaleProperty =
        AvaloniaProperty.Register<ZoomBorder, double>(nameof(MaxScale), 5.0);

    public double GridSize { get => GetValue(GridSizeProperty); set => SetValue(GridSizeProperty, value); }
    public double BigGridFactor { get => GetValue(BigGridFactorProperty); set => SetValue(BigGridFactorProperty, value); }
    public double MinScale { get => GetValue(MinScaleProperty); set => SetValue(MinScaleProperty, value); }
    public double MaxScale { get => GetValue(MaxScaleProperty); set => SetValue(MaxScaleProperty, value); }
    public double CurrentScale => _scale.ScaleX;

    public ZoomBorder()
    {
        _scale = new ScaleTransform(1, 1);
        _translate = new TranslateTransform(0, 0);
        _viewportTransform = new TransformGroup { Children = { _scale, _translate } };

        // 内容变换（Canvas 上的 mod）
        RenderTransform = _viewportTransform;
        RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);
        ClipToBounds = true;
        Focusable = true;

        // 小网格画刷 —— 在 Background 上平铺，Transform 同步视口
        _smallGridBrush = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            DestinationRect = new RelativeRect(0, 0, 40, 40, RelativeUnit.Absolute),
            Transform = _viewportTransform,
            Drawing = new GeometryDrawing
            {
                Brush = Brushes.Transparent,
                Pen = new Pen(new SolidColorBrush(Color.FromRgb(42, 90, 140)), 0.5),
                Geometry = new RectangleGeometry(new Rect(0, 0, 40, 40))
            }
        };

        // 大网格画刷（叠加，每 5 格一条粗线）
        _bigGridBrush = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            DestinationRect = new RelativeRect(0, 0, 200, 200, RelativeUnit.Absolute),
            Transform = _viewportTransform,
            Drawing = new GeometryDrawing
            {
                Brush = Brushes.Transparent,
                Pen = new Pen(new SolidColorBrush(Color.FromRgb(58, 106, 156)), 1),
                Geometry = new RectangleGeometry(new Rect(0, 0, 200, 200))
            }
        };

        // 背景：纯色底 + 两层网格叠加
        Background = new VisualBrush
        {
            Visual = new Grid
            {
                Background = new SolidColorBrush(Color.FromRgb(26, 58, 92)),
                Children =
                {
                    new Border { Background = _smallGridBrush },
                    new Border { Background = _bigGridBrush }
                }
            }
        };
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var mousePos = e.GetPosition(this);
        var factor = e.Delta.Y > 0 ? 1.1 : 1.0 / 1.1;
        ApplyZoom(factor, mousePos.X, mousePos.Y);
        e.Handled = true;
    }

    public void UpdateScale(double factor)
    {
        ApplyZoom(factor, Bounds.Width / 2, Bounds.Height / 2);
    }

    private void ApplyZoom(double factor, double cx, double cy)
    {
        var newScale = _scale.ScaleX * factor;
        if (newScale < MinScale || newScale > MaxScale) return;

        _scale.ScaleX = newScale;
        _scale.ScaleY = newScale;
        _translate.X = cx - factor * (cx - _translate.X);
        _translate.Y = cy - factor * (cy - _translate.Y);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsMiddleButtonPressed)
        {
            _isPanning = true;
            _lastMouse = e.GetPosition(this);
            Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isPanning)
        {
            _isPanning = false;
            Cursor = Cursor.Default;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_isPanning)
        {
            var pos = e.GetPosition(this);
            _translate.X += pos.X - _lastMouse.X;
            _translate.Y += pos.Y - _lastMouse.Y;
            _lastMouse = pos;
        }
    }

    public void Reset()
    {
        _scale.ScaleX = _scale.ScaleY = 1.0;
        _translate.X = _translate.Y = 0;
    }
}

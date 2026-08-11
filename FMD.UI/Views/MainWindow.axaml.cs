using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using FMD.UI.ViewModels;

namespace FMD.UI.Views;

public partial class MainWindow : Window
{
    private readonly ScaleTransform _scale;
    private readonly TranslateTransform _translate;
    private readonly TransformGroup _transform;

    private Point _lastMouse;
    private bool _isPanning;
    private const double MinScale = 0.1;
    private const double MaxScale = 5.0;

    public MainWindow()
    {
        InitializeComponent();

        _scale = new ScaleTransform(1, 1);
        _translate = new TranslateTransform(0, 0);
        _transform = new TransformGroup { Children = { _scale, _translate } };

        // 三层共享同一个 TransformGroup
        SmallGridLayer.RenderTransform = _transform;
        BigGridLayer.RenderTransform = _transform;
        ContentLayer.RenderTransform = _transform;

        // 网格层足够大，缩小后也不露边
        const double huge = 50000;
        SmallGridLayer.Width = SmallGridLayer.Height = huge;
        BigGridLayer.Width = BigGridLayer.Height = huge;
        ContentLayer.Width = ContentLayer.Height = huge;

        // 输入
        RootGrid.PointerWheelChanged += OnPointerWheel;
        RootGrid.PointerPressed += OnPointerPressed;
        RootGrid.PointerReleased += OnPointerReleased;
        RootGrid.PointerMoved += OnPointerMoved;
    }

    private void OnPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        var p = e.GetPosition(RootGrid);
        ZoomAt(e.Delta.Y > 0 ? 1.1 : 1.0 / 1.1, p.X, p.Y);
        e.Handled = true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(RootGrid).Properties.IsMiddleButtonPressed)
        {
            _isPanning = true;
            _lastMouse = e.GetPosition(RootGrid);
            Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _isPanning = false;
        Cursor = Cursor.Default;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning) return;
        var p = e.GetPosition(RootGrid);
        _translate.X += p.X - _lastMouse.X;
        _translate.Y += p.Y - _lastMouse.Y;
        _lastMouse = p;
    }

    private void ZoomAt(double factor, double cx, double cy)
    {
        var ns = _scale.ScaleX * factor;
        if (ns < MinScale || ns > MaxScale) return;
        _scale.ScaleX = _scale.ScaleY = ns;
        _translate.X = cx - factor * (cx - _translate.X);
        _translate.Y = cy - factor * (cy - _translate.Y);
        if (DataContext is MainWindowViewModel vm) vm.ZoomLabel = $"{ns * 100:F0}%";
    }

    private void ZoomIn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => ZoomAt(1.1, Bounds.Width / 2, Bounds.Height / 2);
    private void ZoomOut_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => ZoomAt(1.0 / 1.1, Bounds.Width / 2, Bounds.Height / 2);
    private void Reset_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _scale.ScaleX = _scale.ScaleY = 1;
        _translate.X = _translate.Y = 0;
        if (DataContext is MainWindowViewModel vm) vm.ZoomLabel = "100%";
    }
}

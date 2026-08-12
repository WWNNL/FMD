using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FMD.Models;
using FMD.Services;
using FMD.UI.ViewModels;

namespace FMD.UI.Views;

public partial class MainWindow : Window
{
    private Point _lastMouse;
    private Point _lastScreenPos; // 光标在 RootGrid 坐标系中的位置（屏幕坐标）
    private Point _lastWorldPos;  // 光标在 ModCanvas 坐标系中的位置（世界坐标）
    private bool _isPanning;
    private const double MinScale = 0.1;
    private const double MaxScale = 5.0;

    // 独立缩放/平移状态
    private double _scale = 1;
    private double _tx, _ty;
    private readonly ScaleTransform _scaleXform = new(1, 1);
    private readonly TranslateTransform _translateXform = new(0, 0);

    private readonly EditorViewModel _vm;
    private readonly WikiDatabase _wiki = new();
    private ModBoxViewModel? _dragging;
    private Point _dragStartPos;
    private double _dragStartX, _dragStartY;
    private readonly List<Avalonia.Controls.Shapes.Path> _lines = [];
    private int _zCounter;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new EditorViewModel();
        DataContext = _vm;

        RootGrid.PointerPressed += OnPointerPressed;
        RootGrid.PointerReleased += OnPointerReleased;
        RootGrid.PointerMoved += OnPointerMoved;
        // 在 Window 层监听滚轮事件，确保以光标为中心缩放
        this.AddHandler(PointerWheelChangedEvent, OnPointerWheel,
            Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        var wikiPath = FindWikiEntries();
        if (wikiPath != null) _wiki.Load(wikiPath);

        // 网格层设为超大尺寸
        SmallGridLayer.Width = SmallGridLayer.Height = 100000;
        BigGridLayer.Width = BigGridLayer.Height = 100000;

        // 初始化变换
        // Mod/箭头层：缩放 + 平移
        var tg = new TransformGroup { Children = { _scaleXform, _translateXform } };
        // 网格层：额外偏移 -50000，使网格向四个方向延伸（而非仅右下）
        var gridOffset = new TranslateTransform(-50000, -50000);
        var gridTg = new TransformGroup { Children = { gridOffset, _scaleXform, _translateXform } };

        SmallGridLayer.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        SmallGridLayer.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        BigGridLayer.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        BigGridLayer.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;

        foreach (var layer in new Visual[] { ModCanvas, ArrowCanvas })
        {
            layer.RenderTransformOrigin = RelativePoint.TopLeft;
            layer.RenderTransform = tg;
        }
        foreach (var layer in new Visual[] { SmallGridLayer, BigGridLayer })
        {
            layer.RenderTransformOrigin = RelativePoint.TopLeft;
            layer.RenderTransform = gridTg;
        }

        // ═══ 网格背景 ═══
        // 小网格：40px 间距，细线
        SmallGridLayer.Background = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            DestinationRect = new RelativeRect(0, 0, 40, 40, RelativeUnit.Absolute),
            Drawing = new GeometryDrawing
            {
                Brush = Brushes.Transparent,
                Pen = new Pen(new SolidColorBrush(Color.FromRgb(42, 90, 140)), 0.5),
                Geometry = new RectangleGeometry(new Rect(0, 0, 40, 40))
            }
        };

        // 大网格：200px 间距，粗线
        BigGridLayer.Background = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            DestinationRect = new RelativeRect(0, 0, 200, 200, RelativeUnit.Absolute),
            Drawing = new GeometryDrawing
            {
                Brush = Brushes.Transparent,
                Pen = new Pen(new SolidColorBrush(Color.FromRgb(58, 106, 156)), 1),
                Geometry = new RectangleGeometry(new Rect(0, 0, 200, 200))
            }
        };

        _lastScreenPos = new Point(RootGrid.Bounds.Width / 2, RootGrid.Bounds.Height / 2);
        _lastWorldPos = ScreenToWorld(_lastScreenPos);
    }

    private Point ScreenToWorld(Point screenPoint)
        => new((screenPoint.X - _tx) / _scale, (screenPoint.Y - _ty) / _scale);

    private void ApplyTransform()
    {
        _scaleXform.ScaleX = _scaleXform.ScaleY = _scale;
        _translateXform.X = _tx;
        _translateXform.Y = _ty;
    }

    // ═══ 输入 ═══

    private void OnPointerWheel(object? s, PointerWheelEventArgs e)
    {
        // 使用 OnPointerMoved 追踪的屏幕坐标和世界坐标，避免滚轮事件 GetPosition 不可靠
        var screenP = _lastScreenPos;
        var worldP = _lastWorldPos;
        var factor = e.Delta.Y > 0 ? 1.1 : 1.0 / 1.1;
        var ns = _scale * factor;
        if (ns < MinScale || ns > MaxScale) return;

        // 以光标为中心缩放：
        // worldP 已经是光标下的世界坐标（ModCanvas 本地坐标，含逆变换）
        // 新变换后，同一世界点应落在同一屏幕位置 screenP
        _scale = ns;
        _tx = screenP.X - worldP.X * _scale;
        _ty = screenP.Y - worldP.Y * _scale;

        ApplyTransform();
        _vm.ZoomLabel = $"{_scale * 100:F0}%";
        e.Handled = true;
    }

    private void OnPointerPressed(object? s, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(RootGrid).Properties.IsMiddleButtonPressed)
        {
            _isPanning = true;
            _lastMouse = e.GetPosition(RootGrid);
            Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object? s, PointerReleasedEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        Cursor = Cursor.Default;
    }

    private void OnPointerMoved(object? s, PointerEventArgs e)
    {
        // 同时追踪屏幕坐标和世界坐标，供滚轮缩放使用
        var p = e.GetPosition(RootGrid);
        _lastScreenPos = p;
        _lastWorldPos = ScreenToWorld(p);
        if (_isPanning)
        {
            _tx += p.X - _lastMouse.X;
            _ty += p.Y - _lastMouse.Y;
            _lastMouse = p;
            ApplyTransform();
            return;
        }
        if (_dragging != null)
        {
            var mp = e.GetPosition(ModCanvas);
            _dragging.X = _dragStartX + (mp.X - _dragStartPos.X);
            _dragging.Y = _dragStartY + (mp.Y - _dragStartPos.Y);
            UpdateConnections();
        }
    }

    private void ZoomAt(double factor, double cx, double cy)
    {
        var ns = _scale * factor;
        if (ns < MinScale || ns > MaxScale) return;
        _tx = cx - factor * (cx - _tx);
        _ty = cy - factor * (cy - _ty);
        _scale = ns;
        ApplyTransform();
        _vm.ZoomLabel = $"{_scale * 100:F0}%";
    }

    private void ZoomIn_Click(object? s, Avalonia.Interactivity.RoutedEventArgs e)
        => ZoomAt(1.1, RootGrid.Bounds.Width / 2, RootGrid.Bounds.Height / 2);
    private void ZoomOut_Click(object? s, Avalonia.Interactivity.RoutedEventArgs e)
        => ZoomAt(1.0 / 1.1, RootGrid.Bounds.Width / 2, RootGrid.Bounds.Height / 2);
    private void Reset_Click(object? s, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _scale = 1; _tx = _ty = 0;
        ApplyTransform();
        _vm.ZoomLabel = "100%";
        _lastWorldPos = ScreenToWorld(_lastScreenPos);
    }

    // ═══ 加载 ═══

    private async void SelectFolder_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择 Mods 文件夹" });
        if (folders.Count == 0) return;
        await LoadModsAsync(folders[0].Path.LocalPath);
    }

    private async Task LoadModsAsync(string folderPath)
    {
        _vm.StatusText = "正在分析 Mod...";
        ModCanvas.Children.Clear();
        ArrowCanvas.Children.Clear();
        _vm.ModBoxes.Clear();
        _vm.Connections.Clear();
        _lines.Clear();

        try
        {
            var results = await Task.Run(async () =>
            {
                var client = new ModrinthClient(verbose: false);
                var analyzer = new ModAnalyzer(client, _wiki);
                return await analyzer.AnalyzeAsync(folderPath, (done, total, msg) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        _vm.StatusText = $"[{done}/{total}] {msg}");
                });
            });

            RenderMods(results);
            _vm.StatusText = $"已加载 {results.Count} 个 Mod";

            // 写入 last.log
            WriteLastLog(folderPath, results);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"分析失败: {ex.Message}";
        }
    }

    private static void WriteLastLog(string folderPath, List<ModOutputModel> results)
    {
        try
        {
            var logPath = Path.Combine(AppContext.BaseDirectory, "last.log");
            using var w = new StreamWriter(logPath, false, System.Text.Encoding.UTF8);
            w.WriteLine($"=== FMD Analysis Log ===");
            w.WriteLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            w.WriteLine($"Folder: {folderPath}");
            w.WriteLine($"Total mods: {results.Count}");
            w.WriteLine();

            var hit = results.Where(m => !string.IsNullOrEmpty(m.Id)).ToList();
            var miss = results.Where(m => string.IsNullOrEmpty(m.Id)).ToList();
            w.WriteLine($"[Modrinth Hits] {hit.Count}");
            foreach (var m in hit)
            {
                var icon = string.IsNullOrEmpty(m.ModIconUrl) ? "✗" : "✓";
                var cn = m.ModChineseName ?? "-";
                var deps = m.Dependencies.Count > 0
                    ? string.Join(", ", m.Dependencies.Select(d => d.Name ?? d.Id))
                    : "-";
                w.WriteLine($"  {icon}icon [{m.CompatibleLoaders.FirstOrDefault() ?? "?"}] {m.ModName} v{m.ModVersion} | CN: {cn}");
                w.WriteLine($"    file: {m.FileName}");
                w.WriteLine($"    id: {m.Id} | deps: {deps}");
            }

            w.WriteLine();
            w.WriteLine($"[Modrinth Misses] {miss.Count}");
            foreach (var m in miss)
            {
                var loader = m.CompatibleLoaders.FirstOrDefault() ?? "?";
                w.WriteLine($"  [{loader}] {m.ModName ?? m.FileName}");
            }

            w.WriteLine();
            w.WriteLine("=== End ===");
        }
        catch { /* 日志写入失败不影响主流程 */ }
    }

    // ═══ 渲染 ═══

    private void RenderMods(List<ModOutputModel> mods)
    {
        var cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(mods.Count)));
        var spacing = 120;
        var idToBox = new Dictionary<string, ModBoxViewModel>();

        for (int i = 0; i < mods.Count; i++)
        {
            var mod = mods[i];
            var x = (i % cols) * spacing + 40;
            var y = (i / cols) * spacing + 40;
            var box = new ModBoxViewModel(mod, x, y);
            _vm.ModBoxes.Add(box);
            if (mod.Id != null) idToBox[mod.Id] = box;
            ModCanvas.Children.Add(CreateModBox(box));
        }

        // 依赖连线（贝塞尔曲线 + 箭头）：用 Source 方块同色
        foreach (var box in _vm.ModBoxes)
        {
            var srcColor = HashColor(box.Data.ModName ?? box.Data.FileName);
            foreach (var dep in box.Data.Dependencies)
            {
                if (!idToBox.TryGetValue(dep.Id, out var target)) continue;
                var conn = new ConnectionViewModel(box, target);
                _vm.Connections.Add(conn);
                var strokeBrush = new SolidColorBrush(srcColor);

                var curve = new Avalonia.Controls.Shapes.Path
                {
                    Stroke = strokeBrush,
                    StrokeThickness = 1.5,
                    StrokeLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                var arrow = new Avalonia.Controls.Shapes.Polygon
                {
                    Fill = strokeBrush,
                    IsHitTestVisible = false
                };
                // 箭头后加 → 显示在曲线上方
                ArrowCanvas.Children.Add(curve);
                ArrowCanvas.Children.Add(arrow);
                conn.PropertyChanged += (_, _) =>
                {
                    UpdateBezierCurve(curve, conn);
                    UpdateArrowHead(arrow, conn);
                };
                UpdateBezierCurve(curve, conn);
                UpdateArrowHead(arrow, conn);
            }
        }
    }

    /// <summary>根据两端坐标重建三次贝塞尔曲线的 Path 数据。</summary>
    private static void UpdateBezierCurve(Avalonia.Controls.Shapes.Path path, ConnectionViewModel conn)
    {
        var p0 = new Point(conn.X1, conn.Y1);
        var p3 = new Point(conn.X2, conn.Y2);
        // 控制点沿「两端连线方向」偏移：曲线从中心向目标方向平滑出/入
        // 距离 = 两中心距离的一半（最少 40，避免短连线变成直线）
        var dist = Math.Sqrt((p3.X - p0.X) * (p3.X - p0.X) + (p3.Y - p0.Y) * (p3.Y - p0.Y));
        var handle = Math.Max(40, dist / 2);
        var dirX = dist > 1e-6 ? (p3.X - p0.X) / dist : 1.0;
        var dirY = dist > 1e-6 ? (p3.Y - p0.Y) / dist : 0.0;
        var p1 = new Point(p0.X + dirX * handle, p0.Y + dirY * handle);
        var p2 = new Point(p3.X - dirX * handle, p3.Y - dirY * handle);

        var figure = new PathFigure { StartPoint = p0, IsClosed = false };
        figure.Segments!.Add(new BezierSegment { Point1 = p1, Point2 = p2, Point3 = p3 });
        var geometry = new PathGeometry();
        geometry.Figures!.Add(figure);
        path.Data = geometry;
    }

    /// <summary>
    /// 在贝塞尔曲线上放置一个三角形箭头，箭头尖端贴住目标方块边框。
    /// 曲线两端仍是方块中心，箭头独立渲染，沿末端切线方向停在 Target 边缘。
    /// </summary>
    private static void UpdateArrowHead(Avalonia.Controls.Shapes.Polygon polygon, ConnectionViewModel conn)
    {
        var p0 = new Point(conn.X1, conn.Y1);
        var p3 = new Point(conn.X2, conn.Y2);
        var dist = Math.Sqrt((p3.X - p0.X) * (p3.X - p0.X) + (p3.Y - p0.Y) * (p3.Y - p0.Y));
        var handle = Math.Max(40, dist / 2);
        var dirX = dist > 1e-6 ? (p3.X - p0.X) / dist : 1.0;
        var dirY = dist > 1e-6 ? (p3.Y - p0.Y) / dist : 0.0;

        // 末端切线方向 = Source→Target 方向（与曲线控制点方向一致）
        var tangent = new Point(dirX, dirY);
        var normal = new Point(-tangent.Y, tangent.X);

        // 箭头尖端：沿「远离 Source」方向的射线与正方形边框的交点
        const double arrowLen = 10;
        const double arrowHalfWidth = 5;
        const double half = ModBoxViewModel.BoxSize / 2.0;
        // 沿 tangent 反方向（远离 Source）的最大允许距离 = half / max(|dx|, |dy|)
        var absX = Math.Abs(tangent.X);
        var absY = Math.Abs(tangent.Y);
        var denom = Math.Max(absX, absY);
        var edgeOffset = denom > 1e-6 ? half / denom : half;
        var tip = new Point(p3.X - tangent.X * edgeOffset, p3.Y - tangent.Y * edgeOffset);
        var baseMid = new Point(tip.X - tangent.X * arrowLen, tip.Y - tangent.Y * arrowLen);
        var aLeft = new Point(baseMid.X + normal.X * arrowHalfWidth, baseMid.Y + normal.Y * arrowHalfWidth);
        var aRight = new Point(baseMid.X - normal.X * arrowHalfWidth, baseMid.Y - normal.Y * arrowHalfWidth);

        polygon.Points = [tip, aLeft, aRight];
    }

    private Canvas CreateModBox(ModBoxViewModel box)
    {
        const double s = ModBoxViewModel.BoxSize;
        var color = HashColor(box.Data.ModName ?? box.Data.FileName);

        // 方块（先加，在下层）
        var bg = new Border
        {
            Background = new SolidColorBrush(color),
            CornerRadius = new CornerRadius(4),
            Width = s, Height = s
        };

        // 方块内容：首字母（底层）+ 图标（上层，加载失败则透明露出首字母）
        var initials = GetInitials(box.Data);
        var contentGrid = new Grid { Width = s, Height = s };
        contentGrid.Children.Add(new TextBlock
        {
            Text = initials, FontSize = 20, FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Colors.White),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        });
        if (!string.IsNullOrEmpty(box.Data.ModIconUrl))
        {
            var img = new Image { Stretch = Stretch.UniformToFill, Width = s, Height = s };
            _ = LoadImageAsync(img, box.Data.ModIconUrl);
            contentGrid.Children.Add(img);
        }
        bg.Child = contentGrid;

        Canvas.SetLeft(bg, box.X);
        Canvas.SetTop(bg, box.Y);

        // 名称标签（始终在方块下方）
        var lbl = new TextBlock
        {
            Text = box.DisplayName,
            FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(192, 208, 224)),
            TextAlignment = TextAlignment.Center, Width = s,
            TextWrapping = TextWrapping.Wrap,
            Background = new SolidColorBrush(Color.FromArgb(200, 13, 29, 46))
        };
        var labelY = box.Y + s + 2;
        Canvas.SetLeft(lbl, box.X);
        Canvas.SetTop(lbl, labelY);

        var c = new Canvas();

        // 拖拽
        bg.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(bg).Properties.IsLeftButtonPressed)
            {
                _dragging = box;
                _dragStartPos = e.GetPosition(ModCanvas);
                _dragStartX = box.X;
                _dragStartY = box.Y;
                BringToFront(c);
                // 捕获指针，确保快速移出方块后仍能收到 Move / Release
                e.Pointer.Capture(bg);
                e.Handled = true;
            }
        };
        bg.PointerReleased += (_, e) =>
        {
            if (_dragging == box) _dragging = null;
            if (e.Pointer.Captured == bg) e.Pointer.Capture(null);
        };

        // label 也允许拖拽（点在名称文字上时）
        lbl.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(lbl).Properties.IsLeftButtonPressed)
            {
                _dragging = box;
                _dragStartPos = e.GetPosition(ModCanvas);
                _dragStartX = box.X;
                _dragStartY = box.Y;
                BringToFront(c);
                e.Pointer.Capture(lbl);
                e.Handled = true;
            }
        };
        lbl.PointerReleased += (_, e) =>
        {
            if (_dragging == box) _dragging = null;
            if (e.Pointer.Captured == lbl) e.Pointer.Capture(null);
        };

        // 位置绑定
        box.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModBoxViewModel.X) ||
                e.PropertyName == nameof(ModBoxViewModel.Y))
            {
                Canvas.SetLeft(bg, box.X);
                Canvas.SetTop(bg, box.Y);
                Canvas.SetLeft(lbl, box.X);
                Canvas.SetTop(lbl, box.Y + s + 2);
            }
        };

        c.Children.Add(bg);
        c.Children.Add(lbl);
        return c;
    }

    private void BringToFront(Control c)
    {
        c.ZIndex = ++_zCounter;
    }

    private void UpdateConnections() { foreach (var c in _vm.Connections) c.UpdatePositions(); }

    private static async Task LoadImageAsync(Image img, string url)
    {
        try
        {
            using var h = new System.Net.Http.HttpClient();
            var b = await h.GetByteArrayAsync(url);
            using var m = new System.IO.MemoryStream(b);
            img.Source = new Avalonia.Media.Imaging.Bitmap(m);
        }
        catch { }
    }

    /// <summary>取方块内显示的文字：中文名前两字 → 英文名前两字母</summary>
    private static string GetInitials(ModOutputModel data)
    {
        // 第一源：中文名
        if (!string.IsNullOrEmpty(data.ModChineseName))
            return data.ModChineseName[..Math.Min(2, data.ModChineseName.Length)];

        // 第二源：英文名
        if (!string.IsNullOrEmpty(data.ModName))
            return data.ModName[..Math.Min(2, data.ModName.Length)];

        return "??";
    }

    private static Color HashColor(string input)
    {
        int h = 0;
        foreach (var c in input) h = (h * 31 + c) & 0xFFFFFF;
        return Color.FromRgb(
            (byte)Math.Max(40, (h >> 16) & 0xFF),
            (byte)Math.Max(40, (h >> 8) & 0xFF),
            (byte)Math.Max(40, h & 0xFF));
    }

    private static string? FindWikiEntries()
    {
        foreach (var p in new[] {
            System.IO.Path.Combine(AppContext.BaseDirectory, "Data", "WikiEntries.txt"),
            "/tmp/PCL/PCLCS/Resource/WikiEntries.txt"
        }) if (System.IO.File.Exists(p)) return p;
        return null;
    }
}

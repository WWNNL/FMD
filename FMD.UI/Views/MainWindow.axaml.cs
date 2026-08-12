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
    private readonly List<Avalonia.Controls.Shapes.Line> _lines = [];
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

        // 依赖连线
        foreach (var box in _vm.ModBoxes)
        {
            foreach (var dep in box.Data.Dependencies)
            {
                if (!idToBox.TryGetValue(dep.Id, out var target)) continue;
                var conn = new ConnectionViewModel(box, target);
                _vm.Connections.Add(conn);
                var line = new Avalonia.Controls.Shapes.Line
                {
                    Stroke = new SolidColorBrush(Color.FromRgb(90, 130, 180)),
                    StrokeThickness = 1.5,
                    StartPoint = new Point(conn.X1, conn.Y1),
                    EndPoint = new Point(conn.X2, conn.Y2),
                    IsHitTestVisible = false
                };
                ArrowCanvas.Children.Add(line);
                _lines.Add(line);
                conn.PropertyChanged += (_, _) =>
                {
                    line.StartPoint = new Point(conn.X1, conn.Y1);
                    line.EndPoint = new Point(conn.X2, conn.Y2);
                };
            }
        }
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
                e.Handled = true;
            }
        };
        bg.PointerReleased += (_, _) => { if (_dragging == box) _dragging = null; };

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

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
    private readonly LoaderVersionClient _loaderVersionClient = new();
    /// <summary>加载器版本拉取请求序号：用于丢弃过期的异步结果。</summary>
    private int _loaderVersionFetchId;
    /// <summary>推测出的加载器版本需求：待第三框列表拉取后匹配消费。</summary>
    private string? _pendingLoaderVersion;
    private ModBoxViewModel? _dragging;
    private Point _dragStartPos;
    /// <summary>组拖动时各方块在拖动开始时的位置（用于整体平移，保持相对位置）。</summary>
    private readonly Dictionary<ModBoxViewModel, (double X, double Y)> _dragStartPositions = [];
    private readonly List<Avalonia.Controls.Shapes.Path> _lines = [];
    /// <summary>连接 → 其线条与箭头视觉（右键删除节点时移除）。</summary>
    private readonly Dictionary<ConnectionViewModel, (Avalonia.Controls.Shapes.Path Curve, Avalonia.Controls.Shapes.Polygon Arrow)> _connVisuals = [];
    /// <summary>最近一次加载的 mods 文件夹与结果（右键删除本地文件用）。</summary>
    private string? _modsFolder;
    private List<ModOutputModel>? _lastResults;
    private int _zCounter;
    /// <summary>所有 Mod 的名称标签引用，缩放变化时批量更新可见性以减少渲染开销。</summary>
    private readonly Dictionary<ModBoxViewModel, TextBlock> _labels = [];
    /// <summary>低于此缩放比例隐藏标签。</summary>
    private const double LabelMinScale = 0.5;
    /// <summary>当前选中的方块集合（白色描边渲染在顶层 SelectionLayer）。</summary>
    private readonly HashSet<ModBoxViewModel> _selectedBoxes = [];
    /// <summary>每个选中方块的描边（渲染在顶层 SelectionLayer，不被其他方块/图标遮挡）。</summary>
    private readonly Dictionary<ModBoxViewModel, Border> _selectionOutlines = [];
    /// <summary>重复 mod 的黄色高亮框（套在方块外一圈，常驻显示）。</summary>
    private readonly Dictionary<ModBoxViewModel, Border> _dupOutlines = [];
    /// <summary>框选：按下位置（ModCanvas 世界坐标）。</summary>
    private Point? _marqueeStart;
    /// <summary>框选：是否已进入框选模式（位移超过阈值）。</summary>
    private bool _isMarquee;
    /// <summary>框选按下时是否按住 Ctrl（Ctrl 框选为累加选中）。</summary>
    private bool _marqueeCtrl;
    /// <summary>空白处右键菜单（手动打开）。</summary>
    private ContextMenu? _canvasMenu;
    /// <summary>当前已打开的右键菜单（打开新菜单前先关闭，保证同一时刻只有一个）。</summary>
    private ContextMenu? _openMenu;
    /// <summary>框选矩形（渲染在 SelectionLayer；用 Border 保证渲染可靠）。</summary>
    private readonly Border _marqueeRect = new()
    {
        BorderBrush = Brushes.White,
        BorderThickness = new Thickness(1.5),
        Background = new SolidColorBrush(Color.FromArgb(0x33, 0x8A, 0xB4, 0xF8)),
        CornerRadius = new CornerRadius(2),
        IsHitTestVisible = false,
        IsVisible = false,
    };

    public MainWindow()
    {
        InitializeComponent();
        _vm = new EditorViewModel();
        DataContext = _vm;

        RootGrid.PointerPressed += OnPointerPressed;
        RootGrid.PointerReleased += OnPointerReleased;
        RootGrid.PointerMoved += OnPointerMoved;
        // 空白处右键菜单：有选中 → 批量删除；无选中 → 提示
        _canvasMenu = CreateStyledMenu();
        // 注意：不再挂 ModCanvas.ContextMenu——Avalonia 的 ContextMenu 命中测试不认
        // RenderTransform（平移/缩放后只有初始区域能弹出），改为在 OnPointerPressed 手动打开；
        // 内容也在打开前同步填充（手动 Open 不触发 Opening 事件）
        // 在 Window 层监听滚轮事件，确保以光标为中心缩放
        this.AddHandler(PointerWheelChangedEvent, OnPointerWheel,
            Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        var wikiPath = FindWikiEntries();
        if (wikiPath != null) _wiki.Load(wikiPath);

        // 启动即填充版本选择框（PCL 式：MC 版本清单联网获取，加载器用固定列表）
        _ = InitializeVersionSelectorsAsync();

        // 网格层设为超大尺寸
        SmallGridLayer.Width = SmallGridLayer.Height = 100000;
        BigGridLayer.Width = BigGridLayer.Height = 100000;
        SelectionLayer.Children.Add(_marqueeRect);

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

        foreach (var layer in new Visual[] { ModCanvas, ArrowCanvas, SelectionLayer })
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

    /// <summary>滚轮事件来源是否在版本选择面板或下拉弹出层内。</summary>
    private bool IsPointerOverVersionSelectors(object? source)
    {
        for (var visual = source as Visual; visual != null; visual = visual.Parent as Visual)
        {
            if (ReferenceEquals(visual, VersionSelectorPanel)) return true;
            if (visual is Avalonia.Controls.Primitives.Popup or Avalonia.Controls.Primitives.PopupRoot) return true;
        }
        return false;
    }

    private void ApplyTransform()
    {
        _scaleXform.ScaleX = _scaleXform.ScaleY = _scale;
        _translateXform.X = _tx;
        _translateXform.Y = _ty;

        // 缩放较小时隐藏标签：减少 TextBlock 渲染开销
        var showLabels = _scale >= LabelMinScale;
        foreach (var lbl in _labels.Values)
            lbl.IsVisible = showLabels;
    }

    // ═══ 输入 ═══

    private void OnPointerWheel(object? s, PointerWheelEventArgs e)
    {
        // 版本选择面板内滚动、或任一下拉框展开时：滚轮用于下拉列表，不缩放画布
        if (IsPointerOverVersionSelectors(e.Source) ||
            McVersionCombo.IsDropDownOpen || LoaderCombo.IsDropDownOpen || LoaderVersionCombo.IsDropDownOpen)
            return;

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
        if (e.GetCurrentPoint(RootGrid).Properties.IsRightButtonPressed)
        {
            // 空白处右键：手动打开画布菜单（内容在打开前同步填充）
            RefreshCanvasMenu();
            if (_canvasMenu != null) OpenContextMenu(_canvasMenu, RootGrid);
            return;
        }
        if (e.GetCurrentPoint(RootGrid).Properties.IsMiddleButtonPressed)
        {
            _isPanning = true;
            _lastMouse = e.GetPosition(RootGrid);
            Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Handled = true;
            return;
        }
        if (e.GetCurrentPoint(RootGrid).Properties.IsLeftButtonPressed)
        {
            // 空白画布左键：开始框选（方块内的按下会先被处理并标记 Handled，不会到这里）
            // 用 ScreenToWorld 显式换算世界坐标，避免依赖变换画布上 GetPosition 的行为
            _marqueeStart = ScreenToWorld(e.GetPosition(RootGrid));
            _isMarquee = false;
            _marqueeCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            // 捕获指针：框选拖出画布/窗口也能持续收到移动与释放事件
            e.Pointer.Capture(RootGrid);
        }
    }

    private void OnPointerReleased(object? s, PointerReleasedEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            Cursor = Cursor.Default;
        }
        if (_marqueeStart != null)
        {
            if (_isMarquee)
            {
                // 框选结束：保持矩形扫过的选中集
                _marqueeRect.IsVisible = false;
            }
            else
            {
                // 空白处短按：清除选中（按住 Ctrl 时保留当前选中）
                if (!_marqueeCtrl) SelectBoxes([]);
            }
            _marqueeStart = null;
            _isMarquee = false;
        }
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
            // 组拖动：整个选中集合整体平移，保持相对位置（世界坐标用 ScreenToWorld 显式换算）
            var mp = ScreenToWorld(e.GetPosition(RootGrid));
            foreach (var (box, (sx, sy)) in _dragStartPositions)
            {
                box.X = sx + (mp.X - _dragStartPos.X);
                box.Y = sy + (mp.Y - _dragStartPos.Y);
            }
            UpdateConnections();
            return;
        }
        if (_marqueeStart is { } start &&
            e.GetCurrentPoint(RootGrid).Properties.IsLeftButtonPressed)
        {
            var mp = ScreenToWorld(e.GetPosition(RootGrid));
            if (!_isMarquee && (Math.Abs(mp.X - start.X) > 3 || Math.Abs(mp.Y - start.Y) > 3))
            {
                _isMarquee = true;
                // 激活时置顶框选矩形，避免被后加入的选中描边盖住
                SelectionLayer.Children.Remove(_marqueeRect);
                SelectionLayer.Children.Add(_marqueeRect);
            }
            if (_isMarquee) UpdateMarquee(mp);
        }
    }

    /// <summary>更新框选矩形并实时选中与之相交的方块。</summary>
    private void UpdateMarquee(Point current)
    {
        var start = _marqueeStart!.Value;
        var left = Math.Min(start.X, current.X);
        var top = Math.Min(start.Y, current.Y);
        var width = Math.Abs(current.X - start.X);
        var height = Math.Abs(current.Y - start.Y);
        Canvas.SetLeft(_marqueeRect, left);
        Canvas.SetTop(_marqueeRect, top);
        _marqueeRect.Width = width;
        _marqueeRect.Height = height;
        _marqueeRect.IsVisible = true;

        var rect = new Rect(left, top, width, height);
        var hits = _vm.ModBoxes.Where(b =>
            rect.Intersects(new Rect(b.X, b.Y, ModBoxViewModel.BoxSize, ModBoxViewModel.BoxSize))).ToList();
        // Ctrl 框选：在现有选中基础上累加
        SelectBoxes(_marqueeCtrl ? _selectedBoxes.Union(hits).ToList() : hits);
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

    private async void LoadMock_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await LoadMockAsync();
    }

    private void Clear_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ClearCanvas();
        ResetStats();
        ResetVersionSelectors();
        _vm.StatusText = "已清空";
    }

    private async void Settings_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var win = new SettingsWindow();
        await win.ShowDialog(this);
    }

    private void ClearCanvas()
    {
        SelectBoxes([]); // 先取消选中（解绑拖动跟随），避免引用已移除的方块
        foreach (var box in _dupOutlines.Keys.ToList())
            RemoveDupOutline(box);
        ModCanvas.Children.Clear();
        ArrowCanvas.Children.Clear();
        _vm.ModBoxes.Clear();
        _vm.Connections.Clear();
        _lines.Clear();
        _labels.Clear();
        _connVisuals.Clear();
    }

    private void ResetStats()
    {
        _vm.TotalMods = 0;
        _vm.LocalMods = 0;
        _vm.IdentifiedMods = 0;
        _vm.UnidentifiedMods = 0;
        _vm.MissingDeps = 0;
        _vm.ModrinthHits = 0;
        _vm.CfHits = 0;
        _vm.CacheHits = 0;
        _vm.NetworkQueries = 0;
    }

    // ═══ 右上角版本选择（仅记录，暂不联动依赖图） ═══

    /// <summary>PCL 加载器固定选项（启动即有数据）。</summary>
    private static readonly string[] DefaultLoaders = ["Forge", "NeoForge", "Fabric", "Quilt", "LiteLoader", "Rift"];

    /// <summary>启动时填充：加载器用固定列表，MC 版本联网拉 PCL 同款清单，默认选最新正式版 + Forge。</summary>
    private async Task InitializeVersionSelectorsAsync()
    {
        foreach (var l in DefaultLoaders)
            if (!_vm.LoaderOptions.Contains(l)) _vm.LoaderOptions.Add(l);
        try
        {
            var versions = await _loaderVersionClient.GetMcVersionsAsync();
            foreach (var v in versions)
                if (!_vm.McVersionOptions.Contains(v)) _vm.McVersionOptions.Add(v);
            if (_vm.SelectedMcVersion == null && versions.Count > 0)
                _vm.SelectedMcVersion = versions[0];
            if (_vm.SelectedLoader == null)
                _vm.SelectedLoader = "Forge";
        }
        catch
        {
            // 启动拉取失败：等待分析结果填充（PopulateVersionOptions 兜底）
        }
    }

    /// <summary>分析完成后并入结果中的 MC 版本 / 加载器（与启动数据合并去重，不覆盖已有选择）。</summary>
    private void PopulateVersionOptions(List<ModOutputModel> results)
    {
        // MC 版本：去重，过滤掉 Client / Server 等非版本字符串，降序
        var mcVersions = results.SelectMany(m => m.CompatibleMcVersions)
            .Where(IsMcVersionString)
            .Distinct()
            .OrderByDescending(VersionKey)
            .ToList();
        foreach (var v in mcVersions)
            if (!_vm.McVersionOptions.Contains(v)) _vm.McVersionOptions.Add(v);

        // 加载器：并入分析结果中出现过的加载器
        foreach (var l in results.SelectMany(m => m.CompatibleLoaders).Distinct())
            if (!_vm.LoaderOptions.Contains(l)) _vm.LoaderOptions.Add(l);

        // 推测：统计已加载 mod 的兼容信息，自动选中出现次数最多的 MC 版本 / 加载器 / 加载器版本
        var (inferredMc, inferredLoader, inferredLoaderVersion) = InferFromMods(results);
        if (inferredMc != null)
            _vm.SelectedMcVersion = inferredMc;
        else if (_vm.SelectedMcVersion == null)
            _vm.SelectedMcVersion = mcVersions.FirstOrDefault();
        if (inferredLoader != null)
            _vm.SelectedLoader = inferredLoader;
        else if (_vm.SelectedLoader == null)
            _vm.SelectedLoader = "Forge";
        // 加载器版本需求先记下，等第三框列表拉取完成后按前缀匹配（RefreshLoaderVersionsAsync 消费）
        _pendingLoaderVersion = inferredLoaderVersion;
    }

    /// <summary>
    /// 从已加载的 mod 推测版本组合：多数投票，MC 版本平局取更新者，加载器平局按固定顺序（Forge 优先）。
    /// 加载器版本为多数 mod 声明的加载器版本需求（如 [21.1,)），可能为 null。
    /// </summary>
    private static (string? Mc, string? Loader, string? LoaderVersion) InferFromMods(List<ModOutputModel> results)
    {
        var localMods = results.Where(m => !m.IsMissingDep).ToList();

        var mc = localMods.SelectMany(m => m.CompatibleMcVersions)
            .Where(IsMcVersionString)
            .GroupBy(v => v)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => VersionKey(g.Key))
            .Select(g => g.Key)
            .FirstOrDefault();

        var loader = localMods.SelectMany(m => m.CompatibleLoaders)
            .Where(DefaultLoaders.Contains)
            .GroupBy(l => l)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => Array.IndexOf(DefaultLoaders, g.Key))
            .Select(g => g.Key)
            .FirstOrDefault();

        var loaderVersion = localMods.Select(m => m.CompatibleLoaderVersions)
            .Where(v => !string.IsNullOrEmpty(v))
            .GroupBy(v => v!)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

        return (mc, loader, loaderVersion);
    }

    /// <summary>从加载器版本需求（如 [21.1,)）提取可匹配的前缀（至少一段点号，如 21.1）。太短无区分度则返回 null。</summary>
    private static string? ExtractLoaderVersionPrefix(string? requirement)
    {
        if (string.IsNullOrEmpty(requirement)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(requirement, @"(\d+(?:\.\d+){0,3})");
        if (!m.Success) return null;
        var prefix = m.Groups[1].Value;
        return prefix.Contains('.') ? prefix : null;
    }

    /// <summary>在已拉取的版本列表（降序）中取满足需求前缀的最新版本；无匹配返回 null。</summary>
    private static string? PickInferredVersion(List<string> versions, string? requirement)
    {
        var prefix = ExtractLoaderVersionPrefix(requirement);
        if (prefix == null) return null;
        return versions.FirstOrDefault(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 压缩显示 MC 版本集合：单个原样；两个为区间（如 1.20.1 - 1.21.1）；
    /// 多个按 major.minor 分组，组内 ≥3 个压缩为区间（1.21.1 - 1.21.11），稀疏的照列。
    /// </summary>
    private static string SummarizeMcVersions(List<string> versions)
    {
        if (versions.Count == 0) return "-";
        if (versions.Count == 1) return versions[0];
        if (versions.Count == 2)
        {
            var pair = versions.OrderBy(VersionKey).ToList();
            return $"{pair[0]} - {pair[1]}";
        }
        var parts = new List<string>();
        foreach (var g in versions.OrderBy(VersionKey).GroupBy(v => string.Join('.', v.Split('.').Take(2))))
        {
            var items = g.ToList();
            parts.Add(items.Count >= 3 ? $"{items[0]} - {items[^1]}" : string.Join("、", items));
        }
        return string.Join("、", parts);
    }

    /// <summary>是否为合法 MC 版本字符串（1.21.1 / 1.20.1-pre1 / 21w15a）。</summary>
    private static bool IsMcVersionString(string s)
        => System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d+\.\d+(\.\d+)*([-+].*)?$") ||
           System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{2}w\d{2}[a-z]$");

    /// <summary>提取版本号前三个数字段作为排序键。</summary>
    private static long VersionKey(string v)
    {
        var m = System.Text.RegularExpressions.Regex.Match(v, @"^(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return 0;
        return long.Parse(m.Groups[1].Value) * 1000000 +
               (m.Groups[2].Success ? long.Parse(m.Groups[2].Value) * 1000 : 0) +
               (m.Groups[3].Success ? long.Parse(m.Groups[3].Value) : 0);
    }

    private void McVersion_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        => _ = RefreshLoaderVersionsAsync();

    private void Loader_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        => _ = RefreshLoaderVersionsAsync();

    /// <summary>按所选 MC 版本 + 加载器拉取加载器版本列表（PCL 数据源），仅填充第三框。</summary>
    private async Task RefreshLoaderVersionsAsync()
    {
        var mc = _vm.SelectedMcVersion;
        var loader = _vm.SelectedLoader;
        if (string.IsNullOrEmpty(mc) || string.IsNullOrEmpty(loader))
        {
            _loaderVersionFetchId++;
            _vm.LoaderVersionOptions.Clear();
            _vm.SelectedLoaderVersion = null;
            _vm.IsLoaderVersionEnabled = false;
            return;
        }
        _vm.IsLoaderVersionEnabled = false;
        var id = ++_loaderVersionFetchId;
        try
        {
            var versions = await _loaderVersionClient.GetVersionsAsync(loader, mc);
            if (id != _loaderVersionFetchId) return; // 已有更新的请求，丢弃旧结果
            _vm.LoaderVersionOptions.Clear();
            foreach (var v in versions) _vm.LoaderVersionOptions.Add(v);
            // 优先选中推测版本（按需求前缀匹配），否则选最新
            var pending = _pendingLoaderVersion;
            _pendingLoaderVersion = null;
            _vm.SelectedLoaderVersion = PickInferredVersion(versions, pending) ?? versions.FirstOrDefault();
            _vm.IsLoaderVersionEnabled = versions.Count > 0;
        }
        catch (Exception ex)
        {
            if (id != _loaderVersionFetchId) return;
            _vm.LoaderVersionOptions.Clear();
            _vm.SelectedLoaderVersion = null;
            _vm.IsLoaderVersionEnabled = false;
            _vm.StatusText = $"加载器版本获取失败: {ex.Message}";
        }
    }

    private void ResetVersionSelectors()
    {
        _loaderVersionFetchId++;
        _vm.McVersionOptions.Clear();
        _vm.LoaderOptions.Clear();
        _vm.LoaderVersionOptions.Clear();
        _vm.SelectedMcVersion = null;
        _vm.SelectedLoader = null;
        _vm.SelectedLoaderVersion = null;
        _vm.IsLoaderVersionEnabled = false;
    }

    private async Task LoadMockAsync()
    {
        _vm.StatusText = "加载测试数据...";
        ClearCanvas();

        try
        {
            // 异步一下，避免阻塞 UI 线程
            var results = await Task.Run(() => BuildMockData());
            _lastResults = results;
            _modsFolder = null;
            RenderMods(results);
            UpdateDuplicateHighlights();
            PopulateVersionOptions(results);
            _vm.StatusText = $"测试数据：{results.Count} 个 Mod";

            // 统计（mock 无网络和缓存）
            _vm.TotalMods = results.Count;
            _vm.LocalMods = results.Count(m => !m.IsMissingDep);
            _vm.IdentifiedMods = results.Count(m => !string.IsNullOrEmpty(m.Id) && !m.IsMissingDep);
            _vm.UnidentifiedMods = results.Count(m => string.IsNullOrEmpty(m.Id) && !m.IsMissingDep);
            _vm.MissingDeps = results.Count(m => m.IsMissingDep);
            _vm.ModrinthHits = 0;
            _vm.CfHits = 0;
            _vm.CacheHits = 0;
            _vm.NetworkQueries = 0;
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"测试数据加载失败: {ex.Message}";
        }
    }

    /// <summary>构造一组用于 UI 调试的 mock Mod + 依赖关系。</summary>
    private static List<ModOutputModel> BuildMockData()
    {
        var mods = new List<ModOutputModel>
        {
            // ── 命中的 mod（Modrinth 识别成功）──
            new() { Id = "AAA001", FileName = "jei-1.20.1.jar",           ModName = "Just Enough Items", ModVersion = "15.2.0.27", CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            // 重复安装的 mod（与 JEI 同一项目 ID，演示黄色高亮框）
            new() { Id = "AAA001", FileName = "jei-1.20.1-old.jar",       ModName = "Just Enough Items", ModVersion = "15.2.0.25", CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "AAA002", FileName = "jade-1.20.1.jar",           ModName = "Jade",              ModVersion = "11.6.0",     CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "AAA003", FileName = "wthit-1.20.1.jar",          ModName = "WTHIT",             ModVersion = "8.4.0",      CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "AAA004", FileName = "create-1.20.1.jar",         ModName = "Create",            ModVersion = "6.0.0",      CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "AAA005", FileName = "flywheel-1.20.1.jar",       ModName = "Flywheel",          ModVersion = "0.6.10",     CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "AAA006", FileName = "createaddition-1.20.1.jar", ModName = "Create Crafts & Additions", ModVersion = "1.2.1", CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "AAA007", FileName = "sodium-1.20.1.jar",         ModName = "Sodium",            ModVersion = "0.5.8",      CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Fabric"] },
            new() { Id = "AAA008", FileName = "lithium-1.20.1.jar",        ModName = "Lithium",           ModVersion = "0.11.2",     CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Fabric"] },
            new() { Id = "AAA009", FileName = "fabric-api-1.20.1.jar",     ModName = "Fabric API",        ModVersion = "0.92.0",     CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Fabric"] },
            new() { Id = "AAA010", FileName = "architectury-1.20.1.jar",   ModName = "Architectury",      ModVersion = "8.0.0",      CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Fabric"] },

            // ── 缺失前置（被依赖但本地无 jar）：正常 Modrinth 项目 ID + IsMissingDep=true，UI 半透明 ──
            new() { Id = "MISSING1", FileName = "<missing: cloth-config>",          ModName = "Cloth Config",       IsMissingDep = true, CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "MISSING2", FileName = "<missing: kubejs>",                ModName = "KubeJS",             IsMissingDep = true, CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Forge"] },
            new() { Id = "MISSING3", FileName = "<missing: roughly-enough-items>",   ModName = "Roughly Enough Items", IsMissingDep = true, CompatibleMcVersions = ["1.20.1"], CompatibleLoaders = ["Fabric"] },
        };

        // 依赖关系：key 是依赖方 Id，value 是被依赖方 Id 列表
        var depMap = new Dictionary<string, string[]>
        {
            ["AAA002"] = ["AAA001"],   // Jade → JEI
            ["AAA003"] = ["AAA001"],   // WTHIT → JEI
            ["AAA005"] = ["AAA004"],   // Flywheel → Create
            ["AAA006"] = ["AAA004"],   // Create Crafts & Additions → Create
            ["AAA006"] = ["MISSING1"], // Create Crafts & Additions → Cloth Config（缺失前置）
            ["AAA006"] = ["MISSING2"], // Create Crafts & Additions → KubeJS（缺失前置）
            ["AAA008"] = ["AAA007"],   // Lithium → Sodium
            ["AAA008"] = ["AAA009"],   // Lithium → Fabric API
            ["AAA008"] = ["MISSING3"], // Lithium → Roughly Enough Items（缺失前置）
            ["AAA007"] = ["AAA009"],   // Sodium → Fabric API
            ["AAA010"] = ["AAA009"],   // Architectury → Fabric API
        };

        foreach (var kv in depMap)
        {
            var key = kv.Key;
            string ownerId = key;
            foreach (var depId in kv.Value)
            {
                var owner = mods.First(x => x.Id == ownerId);
                var target = mods.First(x => x.Id == depId);
                owner.Dependencies.Add(new DependencyInfo { Id = depId, Name = target.ModName });
            }
        }

        return mods;
    }

    private async Task LoadModsAsync(string folderPath)
    {
        _vm.StatusText = "正在分析 Mod...";
        ClearCanvas();

        try
        {
            // 构建分析器（CF 可选支持：读 settings 决定是否启用）
            var cache = new CacheStore();
            cache.Load();
            var client = new ModrinthClient(verbose: false, cache: cache);
            var settings = new SettingsStore();
            settings.Load();
            CurseForgeClient? cfClient = null;
            if (!string.IsNullOrWhiteSpace(settings.CurseForgeApiKey))
            {
                cfClient = new CurseForgeClient();
                cfClient.SetApiKey(settings.CurseForgeApiKey);
            }
            var analyzer = new ModAnalyzer(client, _wiki, cfClient, cache);

            var results = await Task.Run(() => analyzer.AnalyzeAsync(folderPath, (done, total, msg) =>
            {
                Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.StatusText = $"[{done}/{total}] {msg}");
            }));
            cache.Save();
            _lastResults = results;
            _modsFolder = folderPath;

            // 先推测版本组合（选中下拉框），再按推测值展开「依赖的依赖」
            PopulateVersionOptions(results);
            var mc = _vm.SelectedMcVersion;
            var loader = _vm.SelectedLoader;
            if (!string.IsNullOrEmpty(mc) && !string.IsNullOrEmpty(loader))
            {
                _vm.StatusText = "正在展开依赖的依赖...";
                await Task.Run(() => analyzer.ExpandMissingDependenciesAsync(results, mc, loader, (done, total, msg) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        _vm.StatusText = $"[{done}/{total}] 依赖的依赖: {msg}");
                }));
                // 展开产生的新节点可能带出新版本/加载器，再次并入选项
                PopulateVersionOptions(results);
            }

            RenderMods(results);
            UpdateDuplicateHighlights();
            _vm.StatusText = $"已加载 {results.Count} 个 Mod · 推测: MC {_vm.SelectedMcVersion ?? "?"} / {_vm.SelectedLoader ?? "?"}";

            // 更新统计面板（展开后 LastStats 已刷新）
            var stats = analyzer.LastStats;
            _vm.TotalMods = stats.TotalMods;
            _vm.LocalMods = stats.LocalMods;
            _vm.IdentifiedMods = stats.IdentifiedMods;
            _vm.UnidentifiedMods = stats.UnidentifiedMods;
            _vm.MissingDeps = stats.MissingDependencies;
            _vm.ModrinthHits = stats.ModrinthHits;
            _vm.CfHits = stats.CfHits;
            _vm.CacheHits = stats.CacheHits;
            _vm.NetworkQueries = stats.NetworkQueries;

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

        // 依赖连线（直线 + 箭头）：用 Source 方块同色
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
                    StrokeThickness = 2,
                    StrokeLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                var arrow = new Avalonia.Controls.Shapes.Polygon
                {
                    Fill = strokeBrush,
                    IsHitTestVisible = false
                };
                // 箭头后加 → 显示在直线上方
                ArrowCanvas.Children.Add(curve);
                ArrowCanvas.Children.Add(arrow);
                _connVisuals[conn] = (curve, arrow);
                conn.PropertyChanged += (_, _) =>
                {
                    UpdateLine(curve, conn);
                    UpdateArrowHead(arrow, conn);
                };
                UpdateLine(curve, conn);
                UpdateArrowHead(arrow, conn);
            }
        }

        // 新加载完后同步一次 label 可见性
        ApplyTransform();
    }

    /// <summary>根据两端坐标重建直线的 Path 数据（两端止于方块边框，避免穿透半透明方块）。</summary>
    private static void UpdateLine(Avalonia.Controls.Shapes.Path path, ConnectionViewModel conn)
    {
        var fromCenter = new Point(conn.X1, conn.Y1);
        var toCenter = new Point(conn.X2, conn.Y2);
        var p0 = EdgePoint(fromCenter, toCenter);
        var p3 = EdgePoint(toCenter, fromCenter);

        var figure = new PathFigure { StartPoint = p0, IsClosed = false };
        figure.Segments!.Add(new LineSegment { Point = p3 });
        var geometry = new PathGeometry();
        geometry.Figures!.Add(figure);
        path.Data = geometry;
    }

    /// <summary>
    /// 从中心向某方向出发的射线与边长 80 的正方形边框的交点。
    /// 用于把连线端点限制在方块边框上，避免穿透半透明方块。
    /// </summary>
    private static Point EdgePoint(Point center, Point outward)
    {
        var half = ModBoxViewModel.BoxSize / 2.0;
        var dx = outward.X - center.X;
        var dy = outward.Y - center.Y;
        var absX = Math.Abs(dx);
        var absY = Math.Abs(dy);
        var denom = Math.Max(absX, absY);
        if (denom < 1e-6) return new Point(center.X + half, center.Y);
        var t = half / denom;
        return new Point(center.X + dx * t, center.Y + dy * t);
    }

    /// <summary>
    /// 在连线上放置一个三角形箭头，箭头尖端贴住目标方块边框。
    /// 箭头方向沿 Source→Target 连线。
    /// </summary>
    private static void UpdateArrowHead(Avalonia.Controls.Shapes.Polygon polygon, ConnectionViewModel conn)
    {
        var p0 = new Point(conn.X1, conn.Y1);
        var p3 = new Point(conn.X2, conn.Y2);

        // 方向 = Source→Target 单位向量
        var dist = Math.Sqrt((p3.X - p0.X) * (p3.X - p0.X) + (p3.Y - p0.Y) * (p3.Y - p0.Y));
        var tangent = dist > 1e-6
            ? new Point((p3.X - p0.X) / dist, (p3.Y - p0.Y) / dist)
            : new Point(1, 0);
        var normal = new Point(-tangent.Y, tangent.X);

        // 箭头尖端 = Target 边框上的交点（与曲线终点一致）
        const double arrowLen = 10;
        const double arrowHalfWidth = 5;
        var tip = EdgePoint(p3, p0);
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

        // 方块内容：中间文字（缺失节点与无图标的本地 mod 显示；有图标的本地 mod 只显示纯哈希色底 + 图标）
        var contentGrid = new Grid { Width = s, Height = s };
        if (box.Data.IsMissingDep || string.IsNullOrEmpty(box.Data.ModIconUrl))
        {
            contentGrid.Children.Add(new TextBlock
            {
                Text = GetInitials(box.Data), FontSize = 20, FontWeight = FontWeight.Bold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
        }
        if (!string.IsNullOrEmpty(box.Data.ModIconUrl))
        {
            var img = new Image { Stretch = Stretch.UniformToFill, Width = s, Height = s };
            _ = LoadImageAsync(img, box.Data.ModIconUrl, box.Data.Id);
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
        // 缺失前置（被本地图中的 mod 依赖、但本地 jar 缺失）：半透明显示
        if (box.Data.IsMissingDep)
            c.Opacity = 0.5;

        // 本方块的右键菜单（在下方按节点类型构建；右键按下时手动打开）
        ContextMenu? boxMenu = null;

        // 拖拽：按下已选中的方块 → 整组拖动；未选中的 → 先单选再拖动；Ctrl+点击 → 加选/减选不拖动
        // 右键：手动打开菜单（Avalonia 的 ContextMenu 命中测试不认画布变换）
        bg.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(bg).Properties.IsRightButtonPressed)
            {
                if (boxMenu != null) OpenContextMenu(boxMenu, c);
                e.Handled = true;
                return;
            }
            if (e.GetCurrentPoint(bg).Properties.IsLeftButtonPressed)
            {
                if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    ToggleBoxSelection(box);
                    e.Handled = true;
                    return;
                }
                BeginBoxDrag(box, ScreenToWorld(e.GetPosition(RootGrid)));
                BringToFront(c);
                // 捕获指针，确保快速移出方块后仍能收到 Move / Release
                e.Pointer.Capture(bg);
                e.Handled = true;
            }
        };
        bg.PointerReleased += (_, e) =>
        {
            OnBoxReleased(e);
            if (e.Pointer.Captured == bg) e.Pointer.Capture(null);
        };

        // label 也允许拖拽（点在名称文字上时）
        lbl.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(lbl).Properties.IsRightButtonPressed)
            {
                if (boxMenu != null) OpenContextMenu(boxMenu, c);
                e.Handled = true;
                return;
            }
            if (e.GetCurrentPoint(lbl).Properties.IsLeftButtonPressed)
            {
                if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    ToggleBoxSelection(box);
                    e.Handled = true;
                    return;
                }
                BeginBoxDrag(box, ScreenToWorld(e.GetPosition(RootGrid)));
                BringToFront(c);
                e.Pointer.Capture(lbl);
                e.Handled = true;
            }
        };
        lbl.PointerReleased += (_, e) =>
        {
            OnBoxReleased(e);
            if (e.Pointer.Captured == lbl) e.Pointer.Capture(null);
        };

        void OnBoxReleased(PointerReleasedEventArgs e)
        {
            if (_dragging != box) return;
            _dragging = null;
            _dragStartPositions.Clear();
        }

        // 位置绑定（选中描边在顶层 SelectionLayer，由 SelectBox 驱动）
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
        _labels[box] = lbl;

        // 右键菜单：复制文件名（置顶）+ 关联选中 + 删除这个 Mod（仅本地节点；缺失前置无本地文件，不提供删除）
        // 选中依赖树仅在有连线时提供
        var hasConnections = box.Data.Dependencies.Count > 0 || GetDependentBoxes(box).Count > 0;
        if (!box.Data.IsMissingDep)
        {
            boxMenu = CreateStyledMenu();
            boxMenu.Items.Add(CreateMenuItem("复制 mod 文件名", true, (_, _) => CopyModFileName(box)));
            boxMenu.Items.Add(CreateMenuItem("选中连线的 mod", true, (_, _) => SelectConnectedMods(box)));
            boxMenu.Items.Add(CreateMenuItem("选中依赖的 mod", true, (_, _) => SelectDependencies(box)));
            if (hasConnections)
                boxMenu.Items.Add(CreateMenuItem("选中依赖树", true, (_, _) => SelectDependencyTree(box)));
            boxMenu.Items.Add(CreateMenuItem("选中被依赖的 mod", true, (_, _) => SelectDependents(box)));
            boxMenu.Items.Add(CreateMenuItem("删除这个 Mod", true, async (_, _) => await DeleteModAsync(box)));
            boxMenu.Opening += (_, _) =>
            {
                // 右键同时选中该方块
                if (!_selectedBoxes.Contains(box)) SelectBoxes([box]);
            };
        }
        else
        {
            // 缺失前置：仅提供复制 mod 名与关联选中（无出边，不提供「选中依赖的 mod」）
            boxMenu = CreateStyledMenu();
            boxMenu.Items.Add(CreateMenuItem("复制 mod 名", true, (_, _) => CopyModName(box)));
            boxMenu.Items.Add(CreateMenuItem("选中连线的 mod", true, (_, _) => SelectConnectedMods(box)));
            if (hasConnections)
                boxMenu.Items.Add(CreateMenuItem("选中依赖树", true, (_, _) => SelectDependencyTree(box)));
            boxMenu.Items.Add(CreateMenuItem("选中被依赖的 mod", true, (_, _) => SelectDependents(box)));
            boxMenu.Opening += (_, _) =>
            {
                if (!_selectedBoxes.Contains(box)) SelectBoxes([box]);
            };
        }

        return c;
    }

    private void BringToFront(Control c)
    {
        c.ZIndex = ++_zCounter;
    }

    /// <summary>
    /// 开始方块拖动：按下已选中的方块 → 整组拖动；未选中的 → 先单选再拖动。
    /// 记录组内每个方块的起始位置，移动时整体平移保持相对位置。
    /// </summary>
    private void BeginBoxDrag(ModBoxViewModel box, Point startPos)
    {
        _dragging = box;
        _dragStartPos = startPos;
        if (!_selectedBoxes.Contains(box))
            SelectBoxes([box]);
        _dragStartPositions.Clear();
        foreach (var b in _selectedBoxes)
            _dragStartPositions[b] = (b.X, b.Y);
    }

    /// <summary>Ctrl+点击：已选中则移除，未选中则加入（不影响其他已选方块），不触发拖动。</summary>
    private void ToggleBoxSelection(ModBoxViewModel box)
    {
        if (_selectedBoxes.Contains(box))
            SelectBoxes(_selectedBoxes.Where(b => !ReferenceEquals(b, box)).ToList());
        else
            SelectBoxes([.. _selectedBoxes, box]);
    }

    // ═══ 左下统计面板：点击选中对应分组 + 悬停文字描边散光 ═══

    /// <summary>悬停时按 Tag 生成完整文字（描边副本与原文一致）。</summary>
    private string StatText(string tag) => tag switch
    {
        "All" => $"总 Mod: {_vm.TotalMods}",
        "Local" => $"本地加载: {_vm.LocalMods}",
        "Missing" => $"缺失依赖: {_vm.MissingDeps}",
        "Dup" => $"重复 mod: {_vm.DuplicateCount}",
        _ => "",
    };

    private void StatLabel_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Grid grid || grid.Tag is not string tag) return;
        grid.Cursor = new Cursor(StandardCursorType.Hand);
        if (grid.Children.OfType<Border>().Any(b => b.Tag as string == "hover")) return;

        // 描边层：8 方向偏移 1px 的白色文字副本（插在最底层，原文保持彩色显示在上方）
        var canvas = new Canvas { IsHitTestVisible = false };
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                var copy = new TextBlock
                {
                    Text = StatText(tag),
                    Foreground = Brushes.White,
                    FontSize = 12,
                    FontWeight = FontWeight.Bold,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(copy, dx);
                Canvas.SetTop(copy, dy);
                canvas.Children.Add(copy);
            }

        // 散光：整层加白色大模糊光晕
        var overlay = new Border
        {
            Tag = "hover",
            IsHitTestVisible = false,
            Child = canvas,
            Effect = new DropShadowEffect
            {
                Color = Colors.White,
                BlurRadius = 12,
                Opacity = 0.3,
            },
        };
        grid.Children.Insert(0, overlay);
    }

    private void StatLabel_PointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is not Grid grid) return;
        grid.Cursor = Cursor.Default;
        var overlay = grid.Children.OfType<Border>().FirstOrDefault(b => b.Tag as string == "hover");
        if (overlay != null) grid.Children.Remove(overlay);
    }

    private void StatAll_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint((Visual)sender!).Properties.IsLeftButtonPressed) return;
        SelectBoxes(_vm.ModBoxes.ToList()); // 总 Mod：全选
        e.Handled = true;
    }

    private void StatLocal_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint((Visual)sender!).Properties.IsLeftButtonPressed) return;
        SelectBoxes(_vm.ModBoxes.Where(b => !b.Data.IsMissingDep).ToList()); // 本地加载
        e.Handled = true;
    }

    private void StatMissing_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint((Visual)sender!).Properties.IsLeftButtonPressed) return;
        SelectBoxes(_vm.ModBoxes.Where(b => b.Data.IsMissingDep).ToList()); // 缺失依赖
        e.Handled = true;
    }

    private void StatDup_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint((Visual)sender!).Properties.IsLeftButtonPressed) return;
        SelectBoxes(_vm.ModBoxes.Where(b => b.Data.IsDuplicate).ToList()); // 重复 mod
        e.Handled = true;
    }

    /// <summary>设置选中集合（空集合表示取消全部）。描边渲染在顶层 SelectionLayer，拖动时实时跟随。</summary>
    private void SelectBoxes(List<ModBoxViewModel> boxes)
    {
        // 增量更新：先移除不再选中的
        var removed = _selectedBoxes.Where(b => !boxes.Contains(b)).ToList();
        foreach (var b in removed)
        {
            b.IsSelected = false;
            b.PropertyChanged -= OnSelectedBoxMoved;
            if (_selectionOutlines.Remove(b, out var outline))
            {
                SelectionLayer.Children.Remove(outline);
            }
            _selectedBoxes.Remove(b);
        }
        // 再添加新选中的
        foreach (var b in boxes)
        {
            if (!_selectedBoxes.Add(b)) continue;
            b.IsSelected = true;
            b.PropertyChanged += OnSelectedBoxMoved;
            var outline = new Border
            {
                Width = ModBoxViewModel.BoxSize,
                Height = ModBoxViewModel.BoxSize,
                CornerRadius = new CornerRadius(4),
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(2),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(outline, b.X);
            Canvas.SetTop(outline, b.Y);
            SelectionLayer.Children.Add(outline);
            _selectionOutlines[b] = outline;
        }
        UpdateInfoPanel();
    }

    /// <summary>更新右上角信息面板：单选显示详情，多选显示数量，未选中显示提示。</summary>
    private void UpdateInfoPanel()
    {
        if (_selectedBoxes.Count == 0)
        {
            _vm.InfoFileName = "未选中任何 mod";
            _vm.InfoVersion = _vm.InfoMcVersions = _vm.InfoLoaders = _vm.InfoLoaderVersion = "-";
            return;
        }
        if (_selectedBoxes.Count > 1)
        {
            _vm.InfoFileName = $"已选中 {_selectedBoxes.Count} 个 mod";
            _vm.InfoVersion = _vm.InfoMcVersions = _vm.InfoLoaders = _vm.InfoLoaderVersion = "-";
            return;
        }
        var data = _selectedBoxes.First().Data;
        _vm.InfoFileName = data.FileName;
        _vm.InfoVersion = string.IsNullOrEmpty(data.ModVersion) ? "-" : data.ModVersion;
        // MC 版本：本地 jar → 优先显示 jar 内声明的区间原文（如 [1.21,1.22)）；
        // 否则用平台数据并压缩显示（单个原样、两个为区间、多个按 major.minor 分组压缩）
        if (!string.IsNullOrEmpty(data.JarMcVersionRange))
        {
            _vm.InfoMcVersions = data.JarMcVersionRange.Replace(" ", "");
        }
        else
        {
            var mcSource = data.JarMcVersions is { Count: > 0 } ? data.JarMcVersions : data.CompatibleMcVersions;
            var mcVersions = mcSource.Where(IsMcVersionString).ToList();
            // 去掉冗余的小版本：已列出 1.21.1 时不再显示 1.21
            mcVersions = mcVersions
                .Where(v => v.Count(c => c == '.') != 1 || !mcVersions.Any(o => o.StartsWith(v + ".", StringComparison.Ordinal)))
                .ToList();
            _vm.InfoMcVersions = SummarizeMcVersions(mcVersions);
        }
        _vm.InfoLoaders = data.CompatibleLoaders.Count > 0 ? string.Join("、", data.CompatibleLoaders) : "-";
        // 加载器版本：单个纯数字（FML loaderVersion 如 [4,) 解析结果）无意义，显示 -
        var loaderVer = data.CompatibleLoaderVersions;
        _vm.InfoLoaderVersion = string.IsNullOrEmpty(loaderVer) || loaderVer.All(char.IsDigit) ? "-" : loaderVer;
    }

    /// <summary>选中的方块被拖动时，其描边跟随移动。</summary>
    private void OnSelectedBoxMoved(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not ModBoxViewModel box) return;
        if (e.PropertyName != nameof(ModBoxViewModel.X) && e.PropertyName != nameof(ModBoxViewModel.Y)) return;
        if (_selectionOutlines.TryGetValue(box, out var outline))
        {
            Canvas.SetLeft(outline, box.X);
            Canvas.SetTop(outline, box.Y);
        }
    }

    // ═══ 重复 mod 黄色高亮框 ═══

    /// <summary>
    /// 重新计算重复标记（同一项目 ID 出现多个本地 jar）并同步黄色高亮框。
    /// 加载完成后与删除后调用。
    /// </summary>
    private void UpdateDuplicateHighlights()
    {
        if (_lastResults == null) return;
        var dupIds = _lastResults
            .Where(r => !r.IsMissingDep && !string.IsNullOrEmpty(r.Id))
            .GroupBy(r => r.Id!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _lastResults)
            r.IsDuplicate = dupIds.Contains(r.Id ?? "");

        foreach (var box in _vm.ModBoxes.ToList())
        {
            if (box.Data.IsDuplicate && !_dupOutlines.ContainsKey(box))
                AddDupOutline(box);
            else if (!box.Data.IsDuplicate && _dupOutlines.ContainsKey(box))
                RemoveDupOutline(box);
        }
        _vm.DuplicateCount = _vm.ModBoxes.Count(b => b.Data.IsDuplicate);
    }

    /// <summary>给重复 mod 加黄色高亮框（比方块稍大一圈，套在外侧）。</summary>
    private void AddDupOutline(ModBoxViewModel box)
    {
        var outline = new Border
        {
            Width = ModBoxViewModel.BoxSize + 4,
            Height = ModBoxViewModel.BoxSize + 4,
            CornerRadius = new CornerRadius(6),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE7, 0xC4, 0x6E)),
            BorderThickness = new Thickness(2),
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(outline, box.X - 2);
        Canvas.SetTop(outline, box.Y - 2);
        SelectionLayer.Children.Add(outline);
        _dupOutlines[box] = outline;
        box.PropertyChanged += OnDupBoxMoved;
    }

    private void RemoveDupOutline(ModBoxViewModel box)
    {
        if (!_dupOutlines.Remove(box, out var outline)) return;
        SelectionLayer.Children.Remove(outline);
        box.PropertyChanged -= OnDupBoxMoved;
    }

    /// <summary>重复 mod 的方块被拖动时，黄色高亮框跟随移动。</summary>
    private void OnDupBoxMoved(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not ModBoxViewModel box) return;
        if (e.PropertyName != nameof(ModBoxViewModel.X) && e.PropertyName != nameof(ModBoxViewModel.Y)) return;
        if (_dupOutlines.TryGetValue(box, out var outline))
        {
            Canvas.SetLeft(outline, box.X - 2);
            Canvas.SetTop(outline, box.Y - 2);
        }
    }

    // ═══ 右键删除 Mod ═══

    /// <summary>创建与左下角面板同风格的右键菜单（深色半透明底、圆角、蓝字）。</summary>
    private static ContextMenu CreateStyledMenu()
    {
        return new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0D, 0x1B, 0x2A)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            FontSize = 12,
        };
    }

    /// <summary>创建同风格的菜单项（禁用态用淡化的蓝色）。</summary>
    private static MenuItem CreateMenuItem(string header, bool enabled, EventHandler<Avalonia.Interactivity.RoutedEventArgs>? click)
    {
        var item = new MenuItem
        {
            Header = header,
            IsEnabled = enabled,
            FontSize = 12,
            Foreground = new SolidColorBrush(enabled
                ? Color.FromRgb(0x8A, 0xB4, 0xF8)
                : Color.FromArgb(0x99, 0x8A, 0xB4, 0xF8)),
        };
        if (click != null) item.Click += click;
        return item;
    }

    /// <summary>打开右键菜单前先关闭已打开的，保证同一时刻只有一个菜单。</summary>
    private void OpenContextMenu(ContextMenu menu, Control placementTarget)
    {
        _openMenu?.Close();
        _openMenu = menu;
        menu.Open(placementTarget);
    }

    /// <summary>该方块依赖的 mod（出边指向的目标方块）。</summary>
    private List<ModBoxViewModel> GetDependencyBoxes(ModBoxViewModel box)
    {
        var ids = new HashSet<string>(box.Data.Dependencies.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
        return _vm.ModBoxes.Where(b => b.Data.Id != null && ids.Contains(b.Data.Id)).ToList();
    }

    /// <summary>依赖该方块的 mod（入边来源方块）。</summary>
    private List<ModBoxViewModel> GetDependentBoxes(ModBoxViewModel box)
    {
        if (string.IsNullOrEmpty(box.Data.Id)) return [];
        return _vm.ModBoxes.Where(b =>
            !ReferenceEquals(b, box) &&
            b.Data.Dependencies.Any(d => string.Equals(d.Id, box.Data.Id, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>选中与该 mod 相连的所有 mod（依赖 + 被依赖 + 它自己的并集）。</summary>
    private void SelectConnectedMods(ModBoxViewModel box)
    {
        var set = new HashSet<ModBoxViewModel>(GetDependencyBoxes(box)) { box };
        foreach (var b in GetDependentBoxes(box)) set.Add(b);
        SelectBoxes(set.ToList());
    }

    /// <summary>选中依赖树：沿连线双向传递（依赖 + 被依赖）遍历整个连通分量，选中所有相连的 mod。</summary>
    private void SelectDependencyTree(ModBoxViewModel box)
    {
        var visited = new HashSet<ModBoxViewModel> { box };
        var queue = new Queue<ModBoxViewModel>();
        queue.Enqueue(box);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var neighbors = GetDependencyBoxes(current);
            neighbors.AddRange(GetDependentBoxes(current));
            foreach (var nb in neighbors)
                if (visited.Add(nb))
                    queue.Enqueue(nb);
        }
        SelectBoxes(visited.ToList());
    }

    /// <summary>选中该 mod 依赖的 mod（含它自己）。</summary>
    private void SelectDependencies(ModBoxViewModel box)
    {
        SelectBoxes([box, .. GetDependencyBoxes(box)]);
    }

    /// <summary>选中依赖该 mod 的 mod（含它自己）。</summary>
    private void SelectDependents(ModBoxViewModel box)
    {
        SelectBoxes([box, .. GetDependentBoxes(box)]);
    }

    /// <summary>同步填充画布右键菜单内容（有选中 → 批量删除；无选中 → 提示）。</summary>
    private void RefreshCanvasMenu()
    {
        if (_canvasMenu == null) return;
        _canvasMenu.Items.Clear();
        var deletable = _selectedBoxes.Count(b => !b.Data.IsMissingDep);
        if (deletable == 0)
            _canvasMenu.Items.Add(CreateMenuItem("请选择至少一个 mod", false, null));
        else
            _canvasMenu.Items.Add(CreateMenuItem($"删除选中的 Mod ({deletable})", true,
                async (_, _) => await DeleteSelectedModsAsync()));
    }

    /// <summary>批量删除当前选中的本地 mod（逐个确认文件删除，被依赖的自动转为缺失节点）。</summary>
    private async Task DeleteSelectedModsAsync()
    {
        var boxes = _selectedBoxes.Where(b => !b.Data.IsMissingDep).ToList();
        if (boxes.Count == 0) return;

        if (!await ConfirmDeleteManyAsync(boxes)) return;

        try
        {
            foreach (var box in boxes)
            {
                var data = box.Data;
                var path = data.FilePath ?? (_modsFolder != null ? Path.Combine(_modsFolder, data.FileName) : null);
                if (path != null && File.Exists(path))
                    File.Delete(path);
                RemoveModFromGraph(box);
            }
            UpdateDuplicateHighlights(); // 批量删除后重算重复标记
            _vm.StatusText = $"已删除 {boxes.Count} 个 Mod";
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"删除失败: {ex.Message}";
        }
    }

    /// <summary>状态栏文案超长截断（保留前 max 个字符 + ...）。</summary>
    private static string TruncateForStatus(string text, int max = 40)
        => text.Length > max ? text[..max] + "..." : text;

    /// <summary>复制 mod 文件名到剪贴板。</summary>
    private async void CopyModFileName(ModBoxViewModel box)
    {
        var name = box.Data.FileName;
        if (Clipboard != null)
        {
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateText(name));
            await Clipboard.SetDataAsync(transfer);
            _vm.StatusText = $"已复制: {TruncateForStatus(name)}";
        }
    }

    /// <summary>复制 mod 名（中文名优先）到剪贴板。</summary>
    private async void CopyModName(ModBoxViewModel box)
    {
        var name = box.DisplayName;
        if (Clipboard != null)
        {
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateText(name));
            await Clipboard.SetDataAsync(transfer);
            _vm.StatusText = $"已复制: {TruncateForStatus(name)}";
        }
    }

    /// <summary>确认后删除本地 jar 文件，并从图中移除节点与连线。</summary>
    private async Task DeleteModAsync(ModBoxViewModel box)
    {
        var data = box.Data;
        var fileName = data.FileName; // 先记住原名：转为缺失节点后 FileName 会变成 <missing: ID>
        var path = data.FilePath ?? (_modsFolder != null ? Path.Combine(_modsFolder, data.FileName) : null);

        if (!await ConfirmDeleteAsync(fileName)) return;

        try
        {
            if (path != null && File.Exists(path))
                File.Delete(path);
            var keptAsMissing = RemoveModFromGraph(box);
            UpdateDuplicateHighlights(); // 删掉一个副本后，剩余副本可能不再是重复
            _vm.StatusText = keptAsMissing
                ? $"已删除: {fileName}（仍被其他 mod 依赖，已转为缺失节点）"
                : $"已删除: {fileName}";
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"删除失败: {ex.Message}";
        }
    }

    /// <summary>删除确认对话框（单个 mod）。</summary>
    private Task<bool> ConfirmDeleteAsync(string fileName)
        => ShowConfirmDialog($"确定要删除这个 Mod 吗？\n\n{fileName}\n\n该操作会永久删除本地文件，不可恢复。");

    /// <summary>删除确认对话框（批量）。</summary>
    private Task<bool> ConfirmDeleteManyAsync(List<ModBoxViewModel> boxes)
        => ShowConfirmDialog($"确定要删除这 {boxes.Count} 个 Mod 吗？\n\n{string.Join("\n", boxes.Select(b => b.Data.FileName))}\n\n该操作会永久删除本地文件，不可恢复。");

    /// <summary>删除确认对话框（返回是否确认删除）。</summary>
    private async Task<bool> ShowConfirmDialog(string text)
    {
        var message = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
        };
        // 列表过长时滚动显示，避免对话框超出屏幕
        var scroll = new ScrollViewer
        {
            Content = message,
            MaxHeight = 300,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 12),
        };
        var btnCancel = new Button { Content = "取消", MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var btnOk = new Button
        {
            Content = "删除",
            MinWidth = 80,
            Background = new SolidColorBrush(Color.FromRgb(0x8C, 0x2A, 0x2A)),
            Foreground = Brushes.White,
        };
        var panel = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                scroll,
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { btnCancel, btnOk },
                },
            },
        };
        var win = new Window
        {
            Title = "确认删除",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = panel,
        };
        btnCancel.Click += (_, _) => win.Close(false);
        btnOk.Click += (_, _) => win.Close(true);
        return await win.ShowDialog<bool>(this);
    }

    /// <summary>
    /// 从图中移除节点：连线与箭头、方块视觉、选中状态与统计。
    /// 若该 mod 仍被其他 mod 依赖，则转为半透明缺失节点保留（返回 true），否则完全移除（返回 false）。
    /// </summary>
    private bool RemoveModFromGraph(ModBoxViewModel box)
    {
        var data = box.Data;
        // 是否仍有其他 mod 依赖它
        var isDependedOn = _lastResults?.Any(r =>
            !ReferenceEquals(r, data) &&
            !string.IsNullOrEmpty(data.Id) &&
            r.Dependencies.Any(d => string.Equals(d.Id, data.Id, StringComparison.OrdinalIgnoreCase))) == true;

        if (isDependedOn)
        {
            ConvertToMissingNode(box);
            return true;
        }

        // 选中集（描边清理）
        if (_selectedBoxes.Remove(box))
        {
            box.PropertyChanged -= OnSelectedBoxMoved;
            if (_selectionOutlines.Remove(box, out var outline))
                SelectionLayer.Children.Remove(outline);
        }
        // 相关连线与视觉
        var affected = _vm.Connections
            .Where(c => ReferenceEquals(c.Source, box) || ReferenceEquals(c.Target, box)).ToList();
        foreach (var conn in affected)
        {
            if (_connVisuals.Remove(conn, out var visuals))
            {
                ArrowCanvas.Children.Remove(visuals.Curve);
                ArrowCanvas.Children.Remove(visuals.Arrow);
            }
            _vm.Connections.Remove(conn);
        }
        // 方块视觉（画布容器 + 名称标签）
        if (_labels.Remove(box, out var lbl) && lbl.Parent is Control boxCanvas)
            ModCanvas.Children.Remove(boxCanvas);
        RemoveDupOutline(box);
        _vm.ModBoxes.Remove(box);
        // 结果集与统计
        if (_lastResults?.Remove(box.Data) == true)
            RefreshGraphStats();
        return false;
    }

    /// <summary>把被依赖的已删除 mod 转为半透明缺失节点保留：清空出边（缺失节点为叶子），保留入边与选中状态。</summary>
    private void ConvertToMissingNode(ModBoxViewModel box)
    {
        var data = box.Data;
        data.IsMissingDep = true;
        data.FilePath = null;
        data.FileName = $"<missing: {data.Id}>";
        data.Dependencies.Clear();

        // 视觉：半透明 + 移除右键删除菜单（缺失节点不提供删除）
        if (_labels.TryGetValue(box, out var lbl) && lbl.Parent is Control boxCanvas)
        {
            boxCanvas.Opacity = 0.5;
            boxCanvas.ContextMenu = null;
        }
        // 移除出边连线与视觉（入边保留）
        var outgoing = _vm.Connections.Where(c => ReferenceEquals(c.Source, box)).ToList();
        foreach (var conn in outgoing)
        {
            if (_connVisuals.Remove(conn, out var visuals))
            {
                ArrowCanvas.Children.Remove(visuals.Curve);
                ArrowCanvas.Children.Remove(visuals.Arrow);
            }
            _vm.Connections.Remove(conn);
        }
        RefreshGraphStats();
    }

    /// <summary>按当前结果集重算左下角统计。</summary>
    private void RefreshGraphStats()
    {
        if (_lastResults == null) return;
        _vm.TotalMods = _lastResults.Count;
        _vm.LocalMods = _lastResults.Count(m => !m.IsMissingDep);
        _vm.IdentifiedMods = _lastResults.Count(m => !string.IsNullOrEmpty(m.Id) && !m.IsMissingDep);
        _vm.UnidentifiedMods = _lastResults.Count(m => string.IsNullOrEmpty(m.Id) && !m.IsMissingDep);
        _vm.MissingDeps = _lastResults.Count(m => m.IsMissingDep);
    }

    private void UpdateConnections() { foreach (var c in _vm.Connections) c.UpdatePositions(); }

    private static async Task LoadImageAsync(Image img, string url, string? projectId)
    {
        try
        {
            var localPath = projectId != null
                ? Path.Combine(AppContext.BaseDirectory, "Data", "icons", $"{SanitizeFileName(projectId)}.webp")
                : null;

            // 命中本地缓存
            if (localPath != null && File.Exists(localPath))
            {
                await using var cached = File.OpenRead(localPath);
                img.Source = new Avalonia.Media.Imaging.Bitmap(cached);
                return;
            }

            // 下载并写入缓存
            using var h = new System.Net.Http.HttpClient();
            var bytes = await h.GetByteArrayAsync(url);

            if (localPath != null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                    await File.WriteAllBytesAsync(localPath, bytes);
                }
                catch { /* 缓存写入失败不影响主流程 */ }
            }

            using var m = new System.IO.MemoryStream(bytes);
            img.Source = new Avalonia.Media.Imaging.Bitmap(m);
        }
        catch { }
    }

    /// <summary>去除文件名中非法字符。</summary>
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var arr = name.ToCharArray();
        for (int i = 0; i < arr.Length; i++)
            if (Array.IndexOf(invalid, arr[i]) >= 0) arr[i] = '_';
        return new string(arr);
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

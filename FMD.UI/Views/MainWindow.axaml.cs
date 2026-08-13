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
    private double _dragStartX, _dragStartY;
    private readonly List<Avalonia.Controls.Shapes.Path> _lines = [];
    private int _zCounter;
    /// <summary>所有 Mod 的名称标签引用，缩放变化时批量更新可见性以减少渲染开销。</summary>
    private readonly Dictionary<ModBoxViewModel, TextBlock> _labels = [];
    /// <summary>低于此缩放比例隐藏标签。</summary>
    private const double LabelMinScale = 0.5;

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

        // 启动即填充版本选择框（PCL 式：MC 版本清单联网获取，加载器用固定列表）
        _ = InitializeVersionSelectorsAsync();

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
        ModCanvas.Children.Clear();
        ArrowCanvas.Children.Clear();
        _vm.ModBoxes.Clear();
        _vm.Connections.Clear();
        _lines.Clear();
        _labels.Clear();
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
            RenderMods(results);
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
        _labels[box] = lbl;
        return c;
    }

    private void BringToFront(Control c)
    {
        c.ZIndex = ++_zCounter;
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

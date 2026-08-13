using Avalonia.Controls;
using Avalonia.Interactivity;
using FMD.Services;

namespace FMD.UI.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsStore _settings;

    public SettingsWindow()
    {
        InitializeComponent();
        _settings = new SettingsStore();
        _settings.Load();

        // 回显当前 KEY
        ApiKeyBox.Text = _settings.CurseForgeApiKey ?? "";
    }

    private async void Test_Click(object? sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Text?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            StatusText.Text = "KEY 为空";
            return;
        }

        StatusText.Text = "测试中...";
        TestButton.IsEnabled = false;

        try
        {
            var cf = new CurseForgeClient();
            cf.SetApiKey(key);
            var ok = await cf.TestConnectionAsync();
            StatusText.Text = ok ? "✓ 连接成功" : "✗ 连接失败（KEY 无效？）";
            StatusText.Foreground = ok ? Avalonia.Media.Brush.Parse("#6EE7A0") : Avalonia.Media.Brush.Parse("#E78A6E");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"✗ {ex.Message}";
            StatusText.Foreground = Avalonia.Media.Brush.Parse("#E78A6E");
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Text?.Trim();
        _settings.CurseForgeApiKey = string.IsNullOrEmpty(key) ? null : key;
        _settings.Save();
        Close(true);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
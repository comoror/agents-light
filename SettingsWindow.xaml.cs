using System.Windows;
using System.Windows.Media;

namespace AgentsLight;

/// <summary>
/// The one place the optional Claude Code hook is turned on or off. Shown once on a
/// first run that finds it missing, and afterwards from the strip's context menu.
///
/// It is a settings window rather than a prompt because the edit is the point: the
/// human can see what will be written and where, and can take it back without
/// hunting through a JSON file.
/// </summary>
public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        Refresh();
    }

    private void Refresh()
    {
        var installed = ClaudeHook.IsInstalled();

        ClaudeState.Text = installed ? "已接入" : "未接入";
        ClaudeState.Foreground = new SolidColorBrush(installed
            ? Color.FromRgb(0x32, 0xD7, 0x4B)
            : Color.FromRgb(0xFF, 0xB0, 0x20));

        ClaudeDetail.Text = installed
            ? $"钩子已写入 {ClaudeHook.SettingsPath}，Claude Code 弹出权限确认框时这盏灯会变黄。"
            : $"未接入时，Claude Code 弹出“是否允许执行”的确认框，灯不会变黄——因为这个事件不写进会话记录。\n配置会修改 {ClaudeHook.SettingsPath}，原文件先备份为 settings.json.bak。";

        ConfigureButton.IsEnabled = !installed;
        RemoveButton.IsEnabled = installed;
    }

    private void OnConfigure(object sender, RoutedEventArgs e)
    {
        Report(ClaudeHook.Install());
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        Report(ClaudeHook.Uninstall());
    }

    private void Report(string message)
    {
        Result.Text = message;
        Refresh();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

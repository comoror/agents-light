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
        // A config someone broke by hand reads as "not installed" from here, which
        // would quietly offer to install into a file that cannot be parsed at all.
        if (ClaudeHook.SettingsFileIsBroken())
        {
            ClaudeState.Text = "配置有误";
            ClaudeState.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            ClaudeDetail.Text = $"{ClaudeHook.SettingsPath} 无法解析。先修好这个文件，否则 Claude Code 也起不来。";
            ConfigureButton.IsEnabled = false;
            RemoveButton.IsEnabled = false;
            return;
        }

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

        // A refused write is the one case where the human is better off doing it by
        // hand: show the exact fragment and where it goes.
        var refused = message.Contains("失败", StringComparison.Ordinal)
                      || message.Contains("denied", StringComparison.OrdinalIgnoreCase);
        if (refused)
        {
            SnippetBox.Text = ClaudeHook.Snippet;
            ManualBox.Visibility = Visibility.Visible;
        }
        else
        {
            ManualBox.Visibility = Visibility.Collapsed;
        }

        Refresh();
    }

    private void OnCopySnippet(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ClaudeHook.Snippet);
            Result.Text = "片段已复制，粘贴到 settings.json 的 hooks 里即可。";
        }
        catch
        {
            Result.Text = "复制失败，请手动选中文本框内容复制。";
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var folder = System.IO.Path.GetDirectoryName(ClaudeHook.SettingsPath)!;
        try
        {
            System.IO.Directory.CreateDirectory(folder);
        }
        catch
        {
            // Opening a folder that does not exist yet still helps: Explorer will
            // show its parent, and the path is on the clipboard either way.
        }

        // Explorer is the reliable opener, but this process may be refused the right
        // to start one. Whatever happens, the path ends up on the clipboard: that is
        // the part the human actually needs.
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{folder}\"",
                UseShellExecute = true,
            });
            CopyPath(folder);
            Result.Text = $"已打开 {folder}\n路径也复制到了剪贴板。";
        }
        catch
        {
            CopyPath(ClaudeHook.SettingsPath);
            Result.Text = $"打不开资源管理器。配置文件的完整路径已复制到剪贴板：\n{ClaudeHook.SettingsPath}";
        }
    }

    private void CopyPath(string text)
    {
        try { Clipboard.SetText(text); } catch { /* clipboard can be busy */ }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

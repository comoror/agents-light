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
        if (AgentHooks.Claude.SettingsFileIsBroken())
        {
            ClaudeState.Text = "配置有误";
            ClaudeState.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            ClaudeDetail.Text = $"{AgentHooks.Claude.SettingsPath} 无法解析。先修好这个文件，否则 Claude Code 也起不来。";
            ConfigureButton.IsEnabled = false;
            RemoveButton.IsEnabled = false;
            return;
        }

        // A low-integrity process cannot write the user profile whatever the file
        // says, and offering admin rights for that is the wrong advice.
        if (Log.RunsAtLowIntegrity() && !AgentHooks.Claude.IsInstalled())
        {
            ClaudeState.Text = "无法写入";
            ClaudeState.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20));
            ClaudeDetail.Text =
                "本程序运行在低完整性目录中（例如被安全软件或沙箱标记过的文件夹），" +
                "这种进程写不了用户目录，与管理员权限无关。\n" +
                $"把程序放到普通目录（如 {System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")}）即可。";
            ConfigureButton.IsEnabled = false;
            RemoveButton.IsEnabled = false;
            ElevateButton.Content = "复制到正常目录并重启";
            ElevateButton.IsEnabled = true;
            ManualBox.Visibility = Visibility.Visible;
            return;
        }

        var installed = AgentHooks.Claude.IsInstalled();

        ClaudeState.Text = installed ? "已接入" : "未接入";
        ClaudeState.Foreground = new SolidColorBrush(installed
            ? Color.FromRgb(0x32, 0xD7, 0x4B)
            : Color.FromRgb(0xFF, 0xB0, 0x20));

        ClaudeDetail.Text = installed
            ? $"钩子已写入 {AgentHooks.Claude.SettingsPath}，Claude Code 弹出权限确认框时这盏灯会变黄。"
            : $"未接入时，Claude Code 弹出“是否允许执行”的确认框，灯不会变黄——因为这个事件不写进会话记录。\n配置会修改 {AgentHooks.Claude.SettingsPath}，原文件先备份为 settings.json.bak。";

        ConfigureButton.IsEnabled = !installed;
        RemoveButton.IsEnabled = installed;
    }

    private void OnConfigure(object sender, RoutedEventArgs e)
    {
        Report(AgentHooks.Claude.Install());
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        Report(AgentHooks.Claude.Uninstall());
    }

    private void Report(string message)
    {
        Result.Text = message;

        // A refused write is the one case where the human is better off doing it by
        // hand: show the exact fragment and where it goes.
        // A refusal here is usually about rights, and rights are fixable by running
        // the same install elevated; anything else is worth a log to read.
        var needsRights = message.Contains("管理员", StringComparison.Ordinal)
                          || message.Contains("denied", StringComparison.OrdinalIgnoreCase)
                          || message.Contains("拒绝", StringComparison.Ordinal);
        ManualBox.Visibility = needsRights ? Visibility.Visible : Visibility.Collapsed;
        if (!message.Contains("日志", StringComparison.Ordinal))
        {
            Result.Text = message + "\n日志：" + Log.Path;
        }

        Refresh();
    }

    /// <summary>
    /// Copies this executable out of the low-integrity folder it was started from and
    /// runs the copy. The copy runs at normal integrity, so the write it performs is
    /// plain file writing rather than an appeal for admin rights.
    /// </summary>
    private void MoveToProgramFiles()
    {
        try
        {
            var target = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "agents-light");
            System.IO.Directory.CreateDirectory(target);

            var source = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "agents-light.exe");
            var destination = System.IO.Path.Combine(target, "agents-light.exe");
            System.IO.File.Copy(source, destination, overwrite: true);
            Log.Write($"moved: {source} -> {destination}");

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = destination,
                Arguments = "--settings",
                UseShellExecute = true,
            });

            Result.Text = $"已复制到 {destination} 并启动。请在新窗口里点「配置」。";
        }
        catch (Exception error)
        {
            Log.Write($"move failed: {error.Message}");
            Result.Text = "复制失败：" + error.Message + "\n日志：" + Log.Path;
        }
    }
    /// <summary>
    /// The same install, run by an elevated copy of this executable. Windows shows
    /// one consent prompt; the elevated process writes the file and logs what it did.
    /// </summary>
    private void OnElevate(object sender, RoutedEventArgs e)
    {
        if (Log.RunsAtLowIntegrity() && !AgentHooks.Claude.IsInstalled())
        {
            MoveToProgramFiles();
            return;
        }

        Result.Text = "正在请求管理员权限…";
        var (started, message) = Log.RunElevated("--install-hook");
        if (!started)
        {
            Result.Text = message + "\n日志：" + Log.Path;
            return;
        }

        Refresh();
        Result.Text = AgentHooks.Claude.IsInstalled()
            ? "配置完成。日志：" + Log.Path
            : "提权进程已结束，但仍然没有配置成功。日志：\n" + Log.Path + "\n\n" + Log.Tail(6);
    }


    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

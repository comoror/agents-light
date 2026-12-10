using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentsLight;

/// <summary>
/// The one place the optional hooks are turned on or off, one block per agent.
///
/// It is a settings window rather than a prompt because the edit is the point: the
/// human can see what will be written, where the backup goes, and can take it back
/// without hunting through a configuration file.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly List<Block> _blocks = [];

    public SettingsWindow()
    {
        InitializeComponent();

        foreach (var hooks in AgentHooks.All) _blocks.Add(Build(hooks));
        LogHint.Text = "日志：" + Log.Path;
        StartWithWindows.IsChecked = Autostart.IsEnabled;
        DarkTitleBar.Apply(this);

        Refresh();
    }

    /// <summary>One agent's row: what it is, whether it is on, and the buttons for it.</summary>
    private sealed class Block
    {
        public required AgentHooks Hooks { get; init; }
        public required TextBlock State { get; init; }
        public required TextBlock Detail { get; init; }
        public required Button Configure { get; init; }
        public required Button Remove { get; init; }
        public required Button Elevate { get; init; }
    }

    private Block Build(AgentHooks hooks)
    {
        var state = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var detail = new TextBlock
        {
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA4, 0xB2)),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            Margin = new Thickness(0, 7, 0, 0),
        };

        var configure = new Button
        {
            Content = "配置",
            Style = (Style)FindResource("PrimaryButton"),
        };
        configure.Click += (_, _) => Install(hooks);

        var remove = new Button
        {
            Content = "移除",
            Style = (Style)FindResource("DarkButton"),
            Margin = new Thickness(8, 0, 0, 0),
        };
        remove.Click += (_, _) => Remove_(hooks);

        var elevate = new Button
        {
            Content = "以管理员身份配置",
            Style = (Style)FindResource("PrimaryButton"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        elevate.Click += (_, _) => Elevate(hooks);

        var title = new TextBlock
        {
            Text = hooks.Name,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var header = new DockPanel();
        DockPanel.SetDock(title, Dock.Left);
        header.Children.Add(title);
        header.Children.Add(state);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 12, 0, 0),
        };
        buttons.Children.Add(configure);
        buttons.Children.Add(remove);

        var content = new StackPanel();
        content.Children.Add(header);
        content.Children.Add(detail);
        content.Children.Add(buttons);
        content.Children.Add(elevate);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x21, 0x27)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = content,
        };
        Blocks.Children.Add(card);

        return new Block
        {
            Hooks = hooks,
            State = state,
            Detail = detail,
            Configure = configure,
            Remove = remove,
            Elevate = elevate,
        };
    }

    /// <summary>
    /// Turning the checkbox on is what writes the entry; turning it off removes it. The
    /// box is set from the registry when the window opens, so a change made in Task
    /// Manager is reflected here rather than silently overwritten.
    /// </summary>
    private void OnAutostartChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        var wanted = StartWithWindows.IsChecked == true;
        if (wanted == Autostart.IsEnabled) return;

        var (ok, message) = wanted ? Autostart.Enable() : Autostart.Disable();
        Result.Text = message;
        if (!ok) StartWithWindows.IsChecked = Autostart.IsEnabled;
    }
    private void Refresh()
    {
        foreach (var block in _blocks) Refresh(block);
    }

    private void Refresh(Block block)
    {
        block.Elevate.Visibility = Visibility.Collapsed;

        // A config someone broke by hand reads as "not installed" from here, which
        // would quietly offer to install into a file that cannot be parsed at all.
        if (block.Hooks.SettingsFileIsBroken())
        {
            block.State.Text = "配置有误";
            block.State.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            block.Detail.Text = $"{block.Hooks.SettingsPath} 无法解析。先修好这个文件，否则 {block.Hooks.Name} 也起不来。";
            block.Configure.IsEnabled = false;
            block.Remove.IsEnabled = false;
            return;
        }

        // A low-integrity process cannot write the user profile whatever the file says,
        // and offering admin rights for that is the wrong advice.
        if (Log.RunsAtLowIntegrity() && !block.Hooks.IsInstalled())
        {
            block.State.Text = "无法写入";
            block.State.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20));
            block.Detail.Text =
                "本程序运行在低完整性目录中（例如被安全软件或沙箱标记过的文件夹），这种进程写不了用户目录，与管理员权限无关。";
            block.Configure.IsEnabled = false;
            block.Remove.IsEnabled = false;
            block.Elevate.Content = "复制到正常目录并重启";
            block.Elevate.Visibility = Visibility.Visible;
            return;
        }

        var installed = block.Hooks.IsInstalled();
        var present = AgentIcon.Installed(block.Hooks.AgentKey);

        // Configured is not connected: uninstalling the agent leaves its settings file,
        // and the entry in it, behind. Claiming "已接入" then would promise a light that
        // nothing is left to trigger.
        if (installed && !present)
        {
            block.State.Text = "已配置（程序未安装）";
            block.State.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20));
            block.Detail.Text =
                $"钩子仍写在 {block.Hooks.SettingsPath} 里，但这台机器上找不到 {block.Hooks.Name} 的程序。"
                + "没有它，这条钩子不会被任何东西触发；想把配置清干净可以点「移除」。";
            block.Configure.IsEnabled = false;
            block.Remove.IsEnabled = true;
            return;
        }

        block.State.Text = installed ? "已接入" : "未接入";
        block.State.Foreground = new SolidColorBrush(installed
            ? Color.FromRgb(0x32, 0xD7, 0x4B)
            : Color.FromRgb(0xFF, 0xB0, 0x20));

        block.Detail.Text = block.Hooks.Name switch
        {
            "Claude Code" => installed
                ? $"钩子已写入 {block.Hooks.SettingsPath}，弹出权限确认框时这盏灯会变黄。"
                : "未接入时，Claude Code 弹出“是否允许执行”的确认框，灯不会变黄——因为这个事件不写进会话记录。\n配置会修改 "
                  + $"{block.Hooks.SettingsPath}，原文件先备份为 .bak。",
            _ => installed
                ? $"钩子已写入 {block.Hooks.SettingsPath}。注意：Codex 需要你信任一次钩子才会执行（在 Codex 里运行 /hooks）。"
                : "未接入时，Codex 停在授权框上，灯只能靠窗口标题判断；接入钩子后可以更早、更准确。\n配置会修改 "
                  + $"{block.Hooks.SettingsPath}，原文件先备份为 .bak。",
        };

        block.Configure.IsEnabled = !installed;
        block.Remove.IsEnabled = installed;
    }

    private void Install(AgentHooks hooks)
    {
        var message = hooks.Install();
        Result.Text = message + "\n日志：" + Log.Path;

        var refused = message.Contains("失败", StringComparison.Ordinal)
                      || message.Contains("权限", StringComparison.Ordinal)
                      || message.Contains("denied", StringComparison.OrdinalIgnoreCase);

        Refresh();

        // A refusal here is usually about rights, and rights are fixable by running the
        // same install elevated.
        if (refused && !hooks.IsInstalled())
        {
            var block = _blocks.First(item => item.Hooks == hooks);
            block.Elevate.Visibility = Visibility.Visible;
        }
    }

    private void Remove_(AgentHooks hooks)
    {
        Result.Text = hooks.Uninstall() + "\n日志：" + Log.Path;
        Refresh();
    }

    private void Elevate(AgentHooks hooks)
    {
        if (Log.RunsAtLowIntegrity() && !hooks.IsInstalled())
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
        Result.Text = hooks.IsInstalled()
            ? "配置完成。日志：" + Log.Path
            : "提权进程已结束，但仍然没有配置成功。日志：\n" + Log.Path + "\n\n" + Log.Tail(6);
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

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

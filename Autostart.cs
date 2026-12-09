using System.IO;
using Microsoft.Win32;

namespace AgentsLight;

/// <summary>
/// Starts the strip when the human logs in.
///
/// The strip lives in the tray and is meant to be always there, but nothing else would
/// start it again after a reboot: it was simply gone one morning, and the only clue was
/// a Windows update event from the night before.
///
/// The entry goes in the per-user Run key rather than a scheduled task or the startup
/// folder: it needs no elevation, it is visible in Task Manager's startup list, and the
/// human can turn it off there without the app's help.
/// </summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "agents-light";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                if (key?.GetValue(ValueName) is not string command) return false;

                // Installed elsewhere, or the file was moved: the entry would fail
                // silently at every login, so it does not count as set up.
                var path = Environment.ProcessPath ?? "";
                return path.Length > 0 && command.Contains(path, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    public static (bool Ok, string Message) Enable()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return (false, "找不到程序自身的路径。");

            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null) return (false, "无法打开注册表启动项。");

            key.SetValue(ValueName, $"\"{path}\"", RegistryValueKind.String);
            Log.Write($"autostart enabled: {path}");
            return (true, "已设置开机自动启动。");
        }
        catch (Exception error)
        {
            Log.Write($"autostart enable failed: {error.Message}");
            return (false, $"设置失败：{error.Message}");
        }
    }

    public static (bool Ok, string Message) Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(ValueName) is null) return (true, "本来就没有设置开机启动。");

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            Log.Write("autostart disabled");
            return (true, "已取消开机自动启动。");
        }
        catch (Exception error)
        {
            Log.Write($"autostart disable failed: {error.Message}");
            return (false, $"取消失败：{error.Message}");
        }
    }
}

using System.IO;
using System.Text;

namespace AgentsLight;

/// <summary>
/// A plain text log next to the executable, because the failures worth diagnosing
/// here happen in places a user cannot see: a write refused for reasons the file's
/// own ACL says should be allowed, an elevated helper that never returned, a hook
/// that posted and got no answer.
///
/// It is small, append-only, and truncated when it grows past a megabyte.
/// </summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static string Path { get; } = ChoosePath();

    private static string ChoosePath()
    {
        var beside = System.IO.Path.Combine(AppContext.BaseDirectory, "agents-light.log");
        try
        {
            File.AppendAllText(beside, "");
            return beside;
        }
        catch
        {
            return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "agents-light.log");
        }
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var info = new FileInfo(Path);
                if (info.Exists && info.Length > 1024 * 1024) info.Delete();

                var who = $"{Environment.UserName}{(IsElevated() ? " (elevated)" : "")}";
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{who}] {message}{Environment.NewLine}";
                File.AppendAllText(Path, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // A log that throws is worse than no log.
        }
    }

    /// <summary>
    /// True when Windows runs this process at low integrity, which is what happens to
    /// an executable that lives in a folder carrying a low mandatory label. Such a
    /// process cannot write to normal-integrity locations - the user profile included -
    /// no matter what the file's permissions say.
    /// </summary>
    public static bool RunsAtLowIntegrity()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            // The integrity label is a group SID of the form S-1-16-<level>.
            foreach (var group in identity.Groups)
            {
                var sid = group.Value;
                if (sid.StartsWith("S-1-16-", StringComparison.Ordinal))
                {
                    return sid is "S-1-16-0" or "S-1-16-4096";
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
    public static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Runs an elevated copy of this executable and waits for it.</summary>
    public static (bool started, string message) RunElevated(string arguments)
    {
        var exe = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "agents-light.exe");
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                Verb = "runas",
                UseShellExecute = true,
            };
            Write($"elevation: starting {exe} {arguments}");
            using var process = System.Diagnostics.Process.Start(info);
            if (process is null) return (false, "无法启动提权进程。");

            if (!process.WaitForExit(60_000))
            {
                Write("elevation: timed out");
                return (false, "提权进程没有在 60 秒内结束。");
            }

            Write($"elevation: exited {process.ExitCode}");
            return (true, "");
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            Write("elevation: cancelled by the user");
            return (false, "已取消管理员授权。");
        }
        catch (Exception error)
        {
            Write($"elevation failed: {error.GetType().Name} {error.Message}");
            return (false, "提权失败：" + error.Message);
        }
    }

    public static string Tail(int lines = 12)
    {
        try
        {
            var all = File.ReadAllLines(Path);
            var start = Math.Max(0, all.Length - lines);
            return string.Join(Environment.NewLine, all[start..]);
        }
        catch
        {
            return "";
        }
    }
}

using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentsLight;

/// <summary>
/// Each agent's own icon, read from the copy installed on this machine. Drawing
/// our own mark per agent would be both harder to recognise and a trademark
/// question; this only reads what Windows already shows in the taskbar.
///
/// MSIX installs carry the version in the folder name and keep old versions
/// around, so the newest one is picked and nothing is hard-coded to a version.
/// </summary>
internal static class AgentIcon
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    private const string WindowsApps = @"C:\Program Files\WindowsApps";

    public static ImageSource? For(string agent)
    {
        if (Cache.TryGetValue(agent, out var cached)) return cached;
        var image = Load(agent);
        Cache[agent] = image;
        return image;
    }

    private static ImageSource? Load(string agent)
    {
        foreach (var path in Candidates(agent))
        {
            if (!File.Exists(path)) continue;
            var icon = Extract(path);
            if (icon is not null) return icon;
        }
        return null;
    }

    private static IEnumerable<string> Candidates(string agent)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        switch (agent)
        {
            case "dsh":
                yield return Path.Combine(local, "Programs", "DeepSeek Harness", "DeepSeek Harness.exe");
                break;

            case "claude":
                // Claude Code arrives through winget; the desktop app carries the mark.
                foreach (var path in Newest(Path.Combine(local, "Microsoft", "WinGet", "Packages"), "Anthropic.ClaudeCode_*", "claude.exe"))
                    yield return path;
                foreach (var path in Newest(WindowsApps, "Claude_*", @"app\claude.exe"))
                    yield return path;
                break;

            case "codex":
                foreach (var path in Newest(WindowsApps, "OpenAI.Codex_*", @"app\ChatGPT.exe"))
                    yield return path;
                break;

            case "mimo":
                yield return Path.Combine(local, "Programs", "Xiaomi MiMo", "Xiaomi MiMo.exe");
                break;

            default:
                // A source with no known layout still gets a chance: agents that
                // install into their own per-user folder follow this shape.
                yield return Path.Combine(roaming, agent, agent + ".exe");
                yield return Path.Combine(local, "Programs", agent, agent + ".exe");
                break;
        }
    }

    /// <summary>Files under the highest-versioned directory matching the pattern.</summary>
    private static IEnumerable<string> Newest(string root, string pattern, string relative)
    {
        string[] directories;
        try
        {
            directories = Directory.Exists(root) ? Directory.GetDirectories(root, pattern) : [];
        }
        catch
        {
            yield break;
        }

        foreach (var directory in directories.OrderByDescending(VersionOf))
        {
            var file = Path.Combine(directory, relative);
            if (File.Exists(file)) yield return file;
        }
    }

    private static Version VersionOf(string directory)
    {
        var match = Regex.Match(Path.GetFileName(directory), @"\d+(\.\d+){1,3}");
        return match.Success && Version.TryParse(match.Value, out var version)
            ? version
            : new Version(0, 0);
    }

    private static ImageSource? Extract(string path)
    {
        IntPtr small = IntPtr.Zero;
        IntPtr large = IntPtr.Zero;
        try
        {
            var extracted = ExtractIconEx(path, 0, out large, out small, 1);
            if (extracted == 0) return null;

            var handle = large != IntPtr.Zero ? large : small;
            if (handle == IntPtr.Zero) return null;

            var source = Imaging.CreateBitmapSourceFromHIcon(
                handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (small != IntPtr.Zero) DestroyIcon(small);
            if (large != IntPtr.Zero) DestroyIcon(large);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}

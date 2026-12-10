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

    /// <summary>
    /// Whether the agent itself is on this machine, as opposed to whether its hook is
    /// configured. Uninstalling Claude Code leaves the settings file - and our entry in
    /// it - behind, so "hooked" alone would keep claiming a connection that can no
    /// longer fire.
    /// </summary>
    public static bool Installed(string agent)
    {
        try
        {
            // The desktop package first, then the command line. A CLI installed through
            // npm or winget puts a shim on PATH and may have no desktop package at all;
            // judging only by the desktop path would report an installed agent as missing.
            var command = agent switch
            {
                "claude" => "claude",
                "codex" => "codex",
                _ => "",
            };

            return Candidates(agent).Any(File.Exists) || (command.Length > 0 && OnPath(command));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when an executable of this name is reachable through PATH.</summary>
    private static bool OnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                foreach (var extension in new[] { ".exe", ".cmd", ".bat", "" })
                {
                    if (File.Exists(Path.Combine(directory.Trim('"'), name + extension))) return true;
                }
            }
            catch
            {
                // A malformed PATH entry is not a reason to claim the agent is absent.
            }
        }
        return false;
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
                // WindowsApps cannot be enumerated without elevation, so the install
                // root is read from the package registry, which a normal user can open.
                //
                // The tray icon comes first on purpose: it is drawn by hand for sixteen
                // to forty-eight pixels, so its strokes are the right weight at the size
                // this strip draws. The application icon is a detailed mark that only
                // reads well at folder-icon sizes.
                foreach (var root in Packages("OpenAI.Codex_"))
                {
                    yield return Path.Combine(root, @"app\resources\chatgpt-tray-light.ico");
                    yield return Path.Combine(root, @"app\ChatGPT.exe");
                }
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

    /// <summary>
    /// Install roots of packaged apps whose package name starts with the prefix.
    /// C:\Program Files\WindowsApps refuses directory listings to a normal user, but
    /// the package repository in the registry carries the same path and is readable.
    /// </summary>
    private static IEnumerable<string> Packages(string prefix)
    {
        const string repository =
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

        string[] names;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(repository);
            names = key?.GetSubKeyNames() ?? [];
        }
        catch
        {
            yield break;
        }

        foreach (var name in names.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                                  .OrderByDescending(VersionOf))
        {
            string? root;
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($"{repository}\\{name}");
                root = key?.GetValue("PackageRootFolder") as string;
            }
            catch
            {
                continue;
            }

            if (!string.IsNullOrEmpty(root)) yield return root;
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

    /// <summary>What the icon lookup found, for diagnosing a missing mark.</summary>
    public static string Describe(string agent)
    {
        var report = new System.Text.StringBuilder();
        foreach (var path in Candidates(agent))
        {
            var exists = File.Exists(path);
            report.AppendLine($"  candidate: {path} exists={exists}");
            if (!exists) continue;
            var shell = FromShell(path) is not null;
            var native = ExtractNative(path) is not null;
            report.AppendLine($"    shell={shell} extract={native}");
        }
        report.AppendLine($"  resolved: {(For(agent) is not null ? "yes" : "no")}");
        report.AppendLine($"  kind: {For(agent)?.GetType().Name ?? "null"}");
        return report.ToString();
    }

    private static ImageSource? ExtractNative(string path)
    {
        IntPtr small = IntPtr.Zero;
        IntPtr large = IntPtr.Zero;
        try
        {
            var extracted = ExtractIconEx(path, 0, out large, out small, 1);
            if (extracted == 0) return null;
            var handle = large != IntPtr.Zero ? large : small;
            if (handle == IntPtr.Zero) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch { return null; }
        finally
        {
            if (small != IntPtr.Zero) DestroyIcon(small);
            if (large != IntPtr.Zero) DestroyIcon(large);
        }
    }
    private static ImageSource? Extract(string path)
    {
        if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
        {
            var fromFile = FromIconFile(path, 48);
            if (fromFile is not null) return fromFile;
        }

        // The shell first: applications packaged as MSIX (the Codex and Claude desktop
        // builds) often carry no icon resource at all, and their icon lives in the
        // package manifest where only the shell knows how to find it.
        var shellIcon = FromShell(path);
        if (shellIcon is not null) return shellIcon;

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

    /// <summary>The same icon from the shell's 256 pixel image list, when it exists.</summary>
    private static ImageSource? FromImageList(string path)
    {
        try
        {
            var info = new ShellFileInfo();
            var result = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(),
                ShellIcon | ShellSysIconIndex);
            if (result == IntPtr.Zero) return null;

            var iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"); // IImageList
            if (SHGetImageList(ShellImageListJumbo, ref iid, out var list) != 0 || list == IntPtr.Zero) return null;

            var handle = ImageList_GetIcon(list, info.Index, ImageListNormal);
            if (handle == IntPtr.Zero) return null;

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                DestroyIcon(handle);
            }
        }
        catch
        {
            return null;
        }
    }
    /// <summary>
    /// One frame of an .ico, asked for at a specific size. Windows picks the frame the
    /// file was drawn for rather than scaling a large one down, which is the whole
    /// reason a hand-drawn small icon stays legible.
    /// </summary>
    private static ImageSource? FromIconFile(string path, int size)
    {
        try
        {
            var handles = new IntPtr[1];
            var ids = new uint[1];
            var count = PrivateExtractIcons(path, 0, size, size, handles, ids, 1, 0);
            if (count == 0 || handles[0] == IntPtr.Zero) return null;

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    handles[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                DestroyIcon(handles[0]);
            }
        }
        catch
        {
            return null;
        }
    }
    /// <summary>
    /// The same icon with its colours inverted and its transparency kept.
    ///
    /// MiMo ships a black tile with pale marks, which on a dark capsule reads as one
    /// dark blob. Inverting turns it into a pale tile with dark marks while keeping the
    /// rounded shape the icon was drawn with, so it needs no separate backing plate.
    /// </summary>
    /// </summary>
    /// <summary>
    /// The icon with its colours inverted, keeping its own shape.
    ///
    /// MiMo's mark is a black tile with pale symbols, which on a dark capsule reads as
    /// one dark blob. Inverting makes it a pale tile with dark symbols and keeps the
    /// rounded corners and spacing the icon was drawn with.
    ///
    /// A plain inversion is not enough: the original tile is not quite black, so it
    /// comes back as grey. The result is stretched to the full range instead, which is
    /// what makes the tile white and the symbols black rather than two shades of grey.
    /// </summary>
    public static ImageSource? Inverted(string agent)
    {
        if (For(agent) is not BitmapSource source) return null;

        try
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var stride = converted.PixelWidth * 4;
            var pixels = new byte[stride * converted.PixelHeight];
            converted.CopyPixels(pixels, stride, 0);

            // Hardy little histogram over the bright pixels only: the transparent margin
            // around the tile would otherwise drag both ends towards zero.
            var histogram = new int[256];
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 8) continue;
                var luma = (int)(0.114 * pixels[i] + 0.587 * pixels[i + 1] + 0.299 * pixels[i + 2]);
                histogram[luma]++;
            }

            var total = histogram.Sum();
            if (total == 0) return null;

            var low = Percentile(histogram, total, 0.02);
            var high = Percentile(histogram, total, 0.98);
            if (high - low < 24) high = Math.Min(255, low + 24); // flat icon: leave it alone

            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = Stretch(pixels[i], low, high);
                pixels[i + 1] = Stretch(pixels[i + 1], low, high);
                pixels[i + 2] = Stretch(pixels[i + 2], low, high);
            }

            var inverted = BitmapSource.Create(
                converted.PixelWidth, converted.PixelHeight, converted.DpiX, converted.DpiY,
                PixelFormats.Bgra32, null, pixels, stride);
            inverted.Freeze();
            return inverted;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Invert one channel, stretch it, then flatten the ends.
    ///
    /// The stretch alone leaves the tile varying between about 215 and 245, because the
    /// original is a dark gradient rather than one colour. At seventeen pixels that
    /// variation reads as brushed metal, so everything past the knee is made white and
    /// everything below the other knee black; the slope between them keeps the rounded
    /// edge anti-aliased instead of jagged.
    /// </summary>
    private static byte Stretch(byte value, int low, int high)
    {
        var level = Math.Clamp((255 - value - low) * 255.0 / Math.Max(1, high - low), 0, 255);

        const double white = 200;
        const double black = 55;
        if (level >= white) return 255;
        if (level <= black) return 0;
        return (byte)((level - black) * 255.0 / (white - black));
    }

    /// <summary>The luminance at which the given share of the pixels is below it.</summary>
    private static int Percentile(int[] histogram, int total, double share)
    {
        var target = total * share;
        var seen = 0;
        for (var i = 0; i < histogram.Length; i++)
        {
            seen += histogram[i];
            if (seen >= target) return i;
        }
        return histogram.Length - 1;
    }
    public static ImageSource? Glyph(string agent)
    {
        if (For(agent) is not BitmapSource source) return null;

        try
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var stride = converted.PixelWidth * 4;
            var pixels = new byte[stride * converted.PixelHeight];
            converted.CopyPixels(pixels, stride, 0);

            for (var i = 0; i < pixels.Length; i += 4)
            {
                var alpha = pixels[i + 3] / 255.0;
                var brightness = (0.114 * pixels[i] + 0.587 * pixels[i + 1] + 0.299 * pixels[i + 2]) / 255.0;
                pixels[i] = 0;
                pixels[i + 1] = 0;
                pixels[i + 2] = 0;
                pixels[i + 3] = (byte)Math.Clamp(brightness * alpha * 255.0, 0, 255);
            }

            var glyph = BitmapSource.Create(
                converted.PixelWidth, converted.PixelHeight, converted.DpiX, converted.DpiY,
                PixelFormats.Bgra32, null, pixels, stride);
            glyph.Freeze();
            return glyph;
        }
        catch
        {
            return null;
        }
    }
    /// <summary>The smallest rectangle that still contains a visible pixel.</summary>
    private static System.Windows.Int32Rect? Visible(byte[] pixels, int stride, int width, int height)
    {
        var left = width;
        var top = height;
        var right = -1;
        var bottom = -1;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (pixels[y * stride + x * 4 + 3] < 8) continue;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                if (y > bottom) bottom = y;
            }
        }

        if (right < 0) return null;
        return new System.Windows.Int32Rect(left, top, right - left + 1, bottom - top + 1);
    }
    /// <summary>The icon Windows shows for this file, whatever kind of app it is.</summary>
    private static ImageSource? FromShell(string path)
    {
        var info = new ShellFileInfo();
        var result = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(),
            ShellIcon | ShellLargeIcon);
        if (result == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            DestroyIcon(info.Icon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    private const uint ShellIcon = 0x00000100;
    private const uint ShellSysIconIndex = 0x000004000;
    private const int ShellImageListJumbo = 0x4;
    private const uint ImageListNormal = 0x0;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[] ids, uint count, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int list, ref Guid iid, out IntPtr images);

    [DllImport("comctl32.dll", EntryPoint = "ImageList_GetIcon")]
    private static extern IntPtr ImageList_GetIcon(IntPtr list, int index, uint flags);
    private const uint ShellLargeIcon = 0x00000000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}

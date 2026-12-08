using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AgentsLight.Sources;

namespace AgentsLight;

/// <summary>
/// Takes a click on a Session to the conversation it describes.
///
/// Each agent names its windows differently and offers a different way back, so the
/// agent is chosen first and the behaviour follows from it.
///
/// The rule that holds for all three: raise a window that is already showing the thing
/// rather than starting a second one. Only when nothing is open is something started,
/// because a click that quietly begins a new process in the background is worse than a
/// click that does nothing.
/// </summary>
internal static class SessionOpener
{
    /// <summary>Returns a short description of what happened, for the log.</summary>
    public static string Open(string id, string windowName, string title, string cwd)
    {
        if (id.StartsWith("mimo:", StringComparison.Ordinal)) return OpenMiMo();
        if (id.StartsWith("codex:", StringComparison.Ordinal)) return OpenCodex(id["codex:".Length..], title, cwd);
        return OpenClaude(id, windowName, title, cwd);
    }

    private static string OpenClaude(string id, string windowName, string title, string cwd)
    {
        // The terminal title is the generated name, not the prompt, so it is tried
        // first; the prompt is the fallback for a session whose name is not written.
        if (windowName.Length > 0 && TryFocus(windowName, 3, out var byName))
        {
            return $"focused window '{byName}'";
        }
        if (title.Length > 0 && TryFocus(title, 8, out var byPrompt))
        {
            return $"focused window '{byPrompt}'";
        }

        var sessionId = id.StartsWith("claude:", StringComparison.Ordinal) ? id["claude:".Length..] : "";
        if (sessionId.Length == 0) return "not a resumable session";
        return Resume("claude", sessionId, cwd);
    }

    private static string OpenCodex(string sessionId, string title, string cwd)
    {
        // A Codex window is titled with its working directory - "⠋ codex-perm" while it
        // works, "! Action Required | codex-perm" while it waits - not with the
        // conversation's name, so the directory is what can be matched.
        var directory = cwd.Length > 0 ? Path.GetFileName(cwd.TrimEnd('\\')) : "";
        if (directory.Length > 0 && TryFocus(directory, 3, out var byDirectory))
        {
            return $"focused window '{byDirectory}'";
        }
        if (title.Length > 0 && TryFocus(title, 8, out var byTitle))
        {
            return $"focused window '{byTitle}'";
        }

        return Resume("codex", sessionId, cwd);
    }

    private static string OpenMiMo()
    {
        // MiMo Desktop is a single window holding its own list of conversations: there is
        // no per-session window to raise, so the honest action is to raise the window and
        // leave the choice inside it.
        if (FocusProcess("Xiaomi MiMo")) return "focused MiMo Desktop";

        var exe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Xiaomi MiMo", "Xiaomi MiMo.exe");

        if (File.Exists(exe) && TryStart(exe, "")) return "started MiMo Desktop";
        return "MiMo Desktop not running";
    }

    /// <summary>Brings the main window of a running process forward.</summary>
    private static bool FocusProcess(string processName)
    {
        try
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                var handle = process.MainWindowHandle;
                if (handle == IntPtr.Zero) continue;
                if (IsIconic(handle)) ShowWindow(handle, ShowWindowRestore);
                SetForegroundWindow(handle);
                return true;
            }
        }
        catch
        {
            // Fall through: the caller has another option.
        }
        return false;
    }

    private static bool TryFocus(string sessionTitle, int minimumShare, out string windowTitle)
    {
        windowTitle = "";
        var wanted = Normalise(sessionTitle);
        if (wanted.Length < 4) return false;

        var best = IntPtr.Zero;
        var bestTitle = "";
        var bestScore = 0;

        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            var length = GetWindowTextLength(handle);
            if (length == 0) return true;

            var text = new StringBuilder(length + 1);
            GetWindowText(handle, text, text.Capacity);
            var candidate = text.ToString();

            // The terminal truncates the title, and this side keeps more of it, so
            // neither contains the other in general: score by shared prefix and take
            // the window that agrees for longest.
            var score = SharedPrefix(Normalise(candidate), wanted);
            if (score < minimumShare || score <= bestScore) return true;
            best = handle;
            bestTitle = candidate;
            bestScore = score;
            return true;
        }, IntPtr.Zero);

        if (best == IntPtr.Zero) return false;

        if (IsIconic(best)) ShowWindow(best, ShowWindowRestore);
        SetForegroundWindow(best);
        windowTitle = bestTitle;
        return true;
    }

    /// <summary>Reopens a conversation whose terminal has been closed.</summary>
    private static string Resume(string agent, string sessionId, string cwd)
    {
        var directory = cwd.Length > 0 && Directory.Exists(cwd)
            ? cwd
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var command = $"{agent} resume {sessionId}";

        // Windows Terminal is the common host and opens straight into the directory.
        // Its absence is not an error: cmd does the same job with one more window.
        if (TryStart("wt.exe", $"-d \"{directory}\" cmd /k \"{command}\"")) return $"{agent} resumed in a new tab ({directory})";
        if (TryStart("cmd.exe", $"/c start \"\" cmd /k \"cd /d \"{directory}\" && {command}\"")) return $"{agent} resumed in a new console ({directory})";
        return "could not start a terminal";
    }

    private static bool TryStart(string file, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = file,
                Arguments = arguments,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Window titles carry a glyph prefix ("✳"), spacing differs between terminals and
    /// the title may be truncated, so matching is done on letters and digits only.
    /// </summary>
    private static int SharedPrefix(string left, string right)
    {
        var limit = Math.Min(left.Length, right.Length);
        var index = 0;
        while (index < limit && left[index] == right[index]) index++;
        return index;
    }
    private static string Normalise(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    private const int ShowWindowRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);
}

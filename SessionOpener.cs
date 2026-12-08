using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AgentsLight.Sources;

namespace AgentsLight;

/// <summary>
/// Takes a click on a Session to the conversation it describes.
///
/// Preferring to raise an existing window over starting a new one matters: Claude
/// Code writes the conversation title into the terminal title, so the window that is
/// already showing that conversation is the right target. Resuming is the fallback
/// for a conversation whose terminal has been closed, and it is deliberately the
/// second choice - resuming a session that is still open elsewhere would leave two
/// views of one conversation.
/// </summary>
internal static class SessionOpener
{
    /// <summary>Returns a short description of what happened, for the log.</summary>
    public static string Open(string id, string windowName, string title, string cwd)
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
        return Resume(id, cwd);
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

    private static string Resume(string id, string cwd)
    {
        var sessionId = id.StartsWith("claude:", StringComparison.Ordinal)
            ? id["claude:".Length..]
            : "";
        if (sessionId.Length == 0) return "not a resumable session";

        var directory = cwd.Length > 0 && Directory.Exists(cwd)
            ? cwd
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var command = $"claude --resume {sessionId}";

        // Windows Terminal is the common host and opens straight into the directory.
        // Its absence is not an error: cmd does the same job with one more window.
        if (TryStart("wt.exe", $"-d \"{directory}\" cmd /k \"{command}\"")) return $"resumed in a new tab ({directory})";
        if (TryStart("cmd.exe", $"/c start \"\" cmd /k \"cd /d \"{directory}\" && {command}\"")) return $"resumed in a new console ({directory})";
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

using System.Runtime.InteropServices;
using System.Text;

namespace AgentsLight;

/// <summary>
/// Reads "this window is waiting for a human" from the window title.
///
/// Codex's terminal interface marks that state itself: while a turn runs the title is
/// "⠋ name", and once it stops for an approval it becomes
/// "! Action Required | name". That is the one signal that covers the case no hook
/// covers yet, and it costs a listing of the visible windows.
/// </summary>
internal static class WaitingWindows
{
    private const string Marker = "Action Required";

    /// <summary>Names of windows that currently say they need a human.</summary>
    public static IEnumerable<string> Names()
    {
        var found = new List<string>();

        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            var length = GetWindowTextLength(handle);
            if (length == 0) return true;

            var text = new StringBuilder(length + 1);
            GetWindowText(handle, text, text.Capacity);
            var title = text.ToString();
            if (!title.Contains(Marker, StringComparison.Ordinal)) return true;

            // "! Action Required | codex-perm" - the part after the bar names the thing.
            var bar = title.LastIndexOf('|');
            var name = bar >= 0 ? title[(bar + 1)..].Trim() : title.Replace(Marker, "").Trim();
            if (name.Length > 0) found.Add(name);
            return true;
        }, IntPtr.Zero);

        return found;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);
}

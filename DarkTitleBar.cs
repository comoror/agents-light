using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AgentsLight;

/// <summary>
/// Asks the window manager to draw the title bar dark.
///
/// The window paints itself dark already, so the default light title bar sits on top of
/// it like a piece of another program. Windows can be told to use its dark chrome; the
/// attribute number differs between builds, so both are tried and a failure is ignored.
/// </summary>
internal static class DarkTitleBar
{
    public static void Apply(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).EnsureHandle();

            // 20 on current builds, 19 on the ones from before it was renamed.
            var enabled = 1;
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            }

            // Windows 11 rounds the corners of its own windows; without this the dark
            // chrome comes with square corners.
            var rounded = 2;
            DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
        }
        catch
        {
            // Cosmetic only.
        }
    }

    private static readonly int Enabled = 1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}

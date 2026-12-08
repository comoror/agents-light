using System.IO;

namespace AgentsLight;

/// <summary>
/// Decides whether this is the run that should introduce the settings window.
///
/// Once only, and never twice for the same reason: a human who looked at the window
/// and left it alone has answered the question, and re-asking on every launch would
/// be the nagging prompt this design exists to avoid.
/// </summary>
internal static class Onboarding
{
    private static string StateMarker => Path.Combine(MainWindow.StateDirectory, "onboarded");

    /// <summary>Used when the state folder is not writable, so "once" stays once.</summary>
    private static string FallbackMarker => Path.Combine(AppContext.BaseDirectory, "onboarded");

    public static bool FirstRunWithoutHook()
    {
        if (File.Exists(StateMarker) || File.Exists(FallbackMarker)) return false;

        foreach (var path in new[] { StateMarker, FallbackMarker })
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, DateTime.UtcNow.ToString("O"));
                break;
            }
            catch
            {
                // Try the next location; a marker we cannot write only means we may
                // ask again, which is better than never asking.
            }
        }

        return !AgentHooks.All.Any(hooks => hooks.IsInstalled());
    }
}

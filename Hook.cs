using System.IO;
using System.Net.Http;
using System.Text;

namespace AgentsLight;

/// <summary>
/// The command half of the Claude Code Notification hook. Claude runs it with the
/// event on stdin; it forwards that to the strip and exits immediately.
///
/// It never fails loudly: a hook that writes to stderr shows its output in the
/// transcript, and a hook that blocks delays the prompt it is reporting on. Every
/// path here exits 0, including "the strip is not running".
/// </summary>
internal static class Hook
{
    public static int Run()
    {
        Trace("start");
        Log.Write("hook: process started");
        try
        {
            // Console.In is not wired up in a GUI-subsystem executable: the process
            // has no console of its own, so it reads back empty even when the hook
            // is handed a pipe. The raw standard input handle is there regardless.
            using var stdin = Console.OpenStandardInput();
            using var reader = new StreamReader(stdin, Encoding.UTF8);
            var payload = reader.ReadToEnd();
            Trace($"stdin {payload.Length} bytes");
            if (string.IsNullOrWhiteSpace(payload)) return 0;

            var port = Environment.GetEnvironmentVariable("AGENTS_LIGHT_PORT");
            if (string.IsNullOrWhiteSpace(port)) port = "17810";

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            var response = client.PostAsync($"http://127.0.0.1:{port}/hook", content).GetAwaiter().GetResult();
            Trace($"posted {(int)response.StatusCode}");
        }
        catch (Exception error)
        {
            // Silence on purpose; see the comment above.
            Trace($"failed {error.GetType().Name}: {error.Message}");
        }
        return 0;
    }

    /// <summary>Diagnostics only, and only when asked for: hooks must stay quiet.</summary>
    private static void Trace(string message)
    {
        var path = Environment.GetEnvironmentVariable("AGENTS_LIGHT_HOOK_DEBUG");
        if (string.IsNullOrEmpty(path)) return;
        try { File.AppendAllText(path, message + Environment.NewLine); } catch { /* diagnostics only */ }
    }
}

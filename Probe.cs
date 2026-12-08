using System.IO;
using System.Text.Json;
using AgentsLight.Sources;

namespace AgentsLight;

/// <summary>
/// Answers "what does the strip make of this directory?" without starting a window
/// and without touching the running strip. Exists because verifying a state rule
/// against the human's real transcripts used to mean launching a second instance,
/// which the single-instance lock refuses, or pointing the live one at fixtures,
/// which then shows fixtures to the human.
/// </summary>
internal static class Probe
{
    public static int Run(string root)
    {
        var isMimo = root.Contains("desktop-api", StringComparison.OrdinalIgnoreCase);

        if (!isMimo && !Directory.Exists(root))
        {
            Console.WriteLine($"no such directory: {root}");
            return 2;
        }

        IAgentSource source = isMimo ? new MimoSource(root)
            : root.Contains("codex", StringComparison.OrdinalIgnoreCase) ? new CodexSource(root)
            : new ClaudeSource(root);
        var sessions = source.Poll()
            .Select(session => new
            {
                id = session.Id,
                agent = session.Agent,
                state = session.State,
                title = session.Title,
                since = DateTimeOffset.FromUnixTimeMilliseconds(session.Since).ToLocalTime().ToString("HH:mm:ss"),
            })
            .ToList();

        Console.WriteLine(JsonSerializer.Serialize(new { root, count = sessions.Count, sessions },
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
}

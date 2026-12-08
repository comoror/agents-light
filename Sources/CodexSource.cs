using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentsLight.Sources;

/// <summary>
/// Reads Codex CLI sessions from its rollout logs.
///
/// Codex writes one transcript per session under ~/.codex/sessions/YYYY/MM/DD, and
/// unlike Claude it records the turn boundaries explicitly: "task_started" when a turn
/// opens and "task_complete" when it closes. That makes the state a lookup rather than
/// an inference, and it is why this source needs no grace window on the running state.
///
/// A session file grows to megabytes, so each file is read once and then only from the
/// point it was left at. The first read takes the head for session_meta and the tail
/// for the current turn; later reads take the few hundred bytes appended since.
/// </summary>
internal sealed class CodexSource : IAgentSource
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(6);
    private const int HeadBytes = 256 * 1024;

    /// <summary>
    /// How long a started turn may go without a single write before it counts as
    /// over. Codex appends something for every tool result, so a long silence means
    /// the turn was interrupted or the window was closed, not that work continues.
    /// </summary>
    private static readonly TimeSpan BusyGrace = TimeSpan.FromMinutes(3);
    private const int TailBytes = 512 * 1024;

    private readonly string _root;
    private readonly Dictionary<string, Track> _tracks = new(StringComparer.OrdinalIgnoreCase);

    public CodexSource()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions"))
    {
    }

    public CodexSource(string root) => _root = root;

    public string Agent => "codex";

    /// <summary>Reported by /state so a test override is visible.</summary>
    public string Root => _root;

    /// <summary>What has been learned about one file so far.</summary>
    private sealed class Track
    {
        public long Offset;
        public string SessionId = "";
        public string Cwd = "";
        public string Title = "";
        public string LastEvent = "";
        public long Since;
    }

    public IEnumerable<AgentSession> Poll()
    {
        if (!Directory.Exists(_root)) return [];

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(_root)
                .EnumerateFiles("rollout-*.jsonl", SearchOption.AllDirectories)
                .Where(file => DateTime.UtcNow - file.LastWriteTimeUtc < Window)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Take(20)
                .ToList();
        }
        catch
        {
            return [];
        }

        var sessions = new List<AgentSession>(files.Count);
        var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            alive.Add(file.FullName);
            try
            {
                var session = Read(file);
                if (session is not null) sessions.Add(session);
            }
            catch
            {
                // A half-written line is normal while the CLI runs.
            }
        }

        // Forget files that left the window, or the cache grows for the whole day.
        foreach (var stale in _tracks.Keys.Where(path => !alive.Contains(path)).ToList())
        {
            _tracks.Remove(stale);
        }

        return sessions;
    }

    private AgentSession? Read(FileInfo file)
    {
        if (!_tracks.TryGetValue(file.FullName, out var track))
        {
            track = new Track();
            _tracks[file.FullName] = track;

            // First sight: the top names the session, the bottom says what it is doing.
            foreach (var line in Chunk(file.FullName, 0, HeadBytes)) Scan(line, track);
            var length = new FileInfo(file.FullName).Length;
            var from = Math.Max(0, length - TailBytes);
            foreach (var line in Chunk(file.FullName, from, TailBytes)) Scan(line, track);
            track.Offset = length;
        }
        else
        {
            var length = new FileInfo(file.FullName).Length;
            if (length > track.Offset)
            {
                foreach (var line in Chunk(file.FullName, track.Offset, (int)Math.Min(int.MaxValue, length - track.Offset)))
                {
                    Scan(line, track);
                }
                track.Offset = length;
            }
        }

        if (track.SessionId.Length == 0) track.SessionId = SessionIdFromName(file.Name);
        if (track.Title.Length == 0) track.Title = track.Cwd.Length > 0
            ? Path.GetFileName(track.Cwd.TrimEnd('\\'))
            : track.SessionId;
        if (track.SessionId.Length == 0) return null;

        var state = track.LastEvent switch
        {
            "task_started" => "running",
            "task_complete" => "done",
            _ => "idle",
        };

        var age = DateTime.UtcNow - file.LastWriteTimeUtc;
        if (state == "running" && age > BusyGrace) state = "done";

        return new AgentSession("codex", $"codex:{track.SessionId}", Shorten(track.Title), state, track.Since)
        {
            Cwd = track.Cwd,
        };
    }

    private static void Scan(string line, Track track)
    {
        using var document = Parse(line);
        if (document is null) return;

        var root = document.RootElement;
        var type = Text(root, "type");

        if (type == "session_meta")
        {
            if (!root.TryGetProperty("payload", out var payload)) return;
            if (track.SessionId.Length == 0) track.SessionId = Text(payload, "session_id");
            if (track.Cwd.Length == 0) track.Cwd = Text(payload, "cwd");
            return;
        }

        if (type == "response_item" && track.Title.Length == 0)
        {
            var title = UserText(root);
            if (title.Length > 0) track.Title = title;
            return;
        }

        if (type != "event_msg") return;
        if (!root.TryGetProperty("payload", out var message)) return;

        var kind = Text(message, "type");
        if (kind is "task_started" or "task_complete") track.LastEvent = kind;

        if (root.TryGetProperty("timestamp", out var stamp)
            && stamp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(stamp.GetString(), out var parsed))
        {
            track.Since = parsed.ToUnixTimeMilliseconds();
        }
    }

    /// <summary>
    /// Codex opens every session with machine-written context: the environment block,
    /// the project's AGENTS.md text, notices about skills. None of them name the
    /// conversation, so they are skipped and the first human sentence wins.
    /// </summary>
    private static bool IsBoilerplate(string text) =>
        text.StartsWith("<environment_context", StringComparison.Ordinal)
        || text.StartsWith("# AGENTS.md", StringComparison.Ordinal)
        || text.StartsWith("# CLAUDE.md", StringComparison.Ordinal)
        || text.StartsWith("<INSTRUCTIONS>", StringComparison.Ordinal)
        || text.StartsWith("⚠", StringComparison.Ordinal);

    private static string UserText(JsonElement root)
    {
        if (!root.TryGetProperty("payload", out var payload)) return "";
        if (Text(payload, "role") != "user") return "";
        if (!payload.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return "";

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            if (Text(block, "type") is not ("input_text" or "text")) continue;
            var text = Text(block, "text").Trim();
            if (text.Length == 0 || IsBoilerplate(text)) continue;
            return text;
        }
        return "";
    }

    private static string SessionIdFromName(string name)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            name, "([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})");
        return match.Success ? match.Groups[1].Value : Path.GetFileNameWithoutExtension(name);
    }

    private static JsonDocument? Parse(string line)
    {
        if (line.Length == 0) return null;
        try { return JsonDocument.Parse(line); }
        catch { return null; }
    }

    private static IEnumerable<string> Chunk(string path, long offset, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(offset, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new char[Math.Max(1024, Math.Min(count, 1 << 20))];
        var read = reader.ReadBlock(buffer, 0, buffer.Length);
        if (read == 0) yield break;

        var text = new string(buffer, 0, read);
        var lines = text.Split('\n');
        // A chunk that begins mid-line starts with a fragment that cannot be parsed.
        var start = offset == 0 ? 0 : 1;
        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length > 0) yield return line;
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string Shorten(string text)
    {
        var trimmed = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return trimmed.Length <= 80 ? trimmed : trimmed[..79] + "…";
    }
}

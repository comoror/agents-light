using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AgentsLight.Sources;

/// <summary>
/// Reads MiMo Desktop's sessions from the local API it publishes about itself.
///
/// Unlike the command line agents there is no transcript to tail: MiMo Desktop writes
/// its conversations somewhere behind an HTTP server, and announces that server in
/// %APPDATA%\Xiaomi MiMo\desktop-api.json with a port and a token. Two endpoints exist,
/// the session list and one session's messages.
///
/// The message endpoint answers with the entire conversation - three megabytes and half
/// a second for a long one - so it is called only for sessions that moved, and never
/// more than once every few seconds. The session list itself is the cheap half: title,
/// directory and the moment of the last write.
/// </summary>
internal sealed class MimoSource : IAgentSource
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(6);

    /// <summary>How often the session list may be asked for at all.</summary>
    private static readonly TimeSpan ListInterval = TimeSpan.FromSeconds(3);

    /// <summary>How often one session's messages may be fetched.</summary>
    private static readonly TimeSpan MessageInterval = TimeSpan.FromSeconds(4);

    /// <summary>A session touched this recently is doing something, not resting.</summary>
    private static readonly TimeSpan Live = TimeSpan.FromSeconds(150);

    private readonly string _apiPath;
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly Dictionary<string, (DateTimeOffset At, string State)> _states = new(StringComparer.Ordinal);

    private DateTime _listAt = DateTime.MinValue;
    private List<AgentSession> _list = [];

    public MimoSource()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Xiaomi MiMo",
            "desktop-api.json"))
    {
    }

    public MimoSource(string apiPath)
    {
        _apiPath = apiPath;
        _client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public string Agent => "mimo";

    /// <summary>Reported by /state so a test override is visible.</summary>
    public string Root => _apiPath;

    public IEnumerable<AgentSession> Poll()
    {
        if (DateTime.UtcNow - _listAt < ListInterval) return _list;

        _listAt = DateTime.UtcNow;

        var (port, token, alive) = Endpoint();
        if (!alive || port <= 0) return _list = [];

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/sessions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = _client.Send(request);
            if (!response.IsSuccessStatusCode) return _list;

            using var stream = response.Content.ReadAsStream();
            using var document = JsonDocument.Parse(stream);

            _list = [.. ReadSessions(document.RootElement, port, token)];
            return _list;
        }
        catch
        {
            // The desktop app is closing, or the file was rewritten under us.
            return _list;
        }
    }

    private IEnumerable<AgentSession> ReadSessions(JsonElement root, int port, string token)
    {
        if (root.ValueKind != JsonValueKind.Array) yield break;

        var now = DateTimeOffset.UtcNow;
        var sessions = new List<AgentSession>();

        foreach (var entry in root.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;

            var id = Text(entry, "id");
            if (id.Length == 0) continue;

            var updated = Time(entry, "updated");
            if (updated == 0) continue;

            var moment = DateTimeOffset.FromUnixTimeMilliseconds(updated);
            if (now - moment > Window) continue;

            var title = Text(entry, "title");
            if (title.Length == 0) title = Text(entry, "slug");

            var directory = Text(entry, "directory");
            if (title.Length == 0) title = directory.Length > 0 ? Path.GetFileName(directory.TrimEnd('\\')) : id;

            var state = StateOf(id, updated, now, port, token);

            sessions.Add(new AgentSession("mimo", $"mimo:{id}", Shorten(title), state, updated)
            {
                Cwd = directory,
                WindowTitle = Text(entry, "slug"),
            });
        }

        // Newest first, so the strip shows what the human just touched.
        foreach (var session in sessions.OrderByDescending(session => session.Since)) yield return session;
    }

    /// <summary>
    /// Decides what one session is doing. The session's own timestamp is enough to tell
    /// "working" from "resting"; the message list is only read when it is needed, since
    /// it arrives as the whole conversation.
    /// </summary>
    private string StateOf(string id, long updated, DateTimeOffset now, int port, string token)
    {
        var age = now - DateTimeOffset.FromUnixTimeMilliseconds(updated);
        if (age > Live)
        {
            // Nothing has moved for a while: whatever it was doing, it is over.
            _states.Remove(id);
            return "done";
        }

        if (_states.TryGetValue(id, out var known) && now - known.At < MessageInterval) return known.State;

        var state = ReadState(id, port, token) is { } read ? read : known.State;
        if (state.Length == 0) state = "running";

        _states[id] = (now, state);
        return state;
    }

    /// <summary>
    /// Reads the tail of one conversation. A turn that is over leaves a completed
    /// assistant message; a turn that is not leaves either an unanswered user message
    /// or an assistant message whose tool call has not come back.
    /// </summary>
    private string? ReadState(string id, int port, string token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"http://127.0.0.1:{port}/v1/sessions/{Uri.EscapeDataString(id)}/messages");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = _client.Send(request);
            if (!response.IsSuccessStatusCode) return null;

            using var stream = response.Content.ReadAsStream();
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

            var messages = document.RootElement;
            if (messages.GetArrayLength() == 0) return "idle";

            var last = messages[messages.GetArrayLength() - 1];
            if (!last.TryGetProperty("info", out var info)) return null;

            var role = Text(info, "role");
            if (role != "assistant")
            {
                // The human spoke last: the answer is still owed.
                return "running";
            }

            var completed = 0L;
            if (info.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Object
                && time.TryGetProperty("completed", out var done) && done.ValueKind == JsonValueKind.Number)
            {
                completed = done.GetInt64();
            }

            if (completed > 0) return "done";

            // Still writing. A tool call that has not come back is either working or
            // waiting on the human, and the tool's name is what tells them apart: bash
            // is work in progress, question is the agent holding the floor for an answer.
            var pending = PendingTool(last);
            if (pending.Length == 0) return "running";
            return Asks(pending) ? "waiting" : "running";
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The name of a tool call that has not finished, if there is one.</summary>
    private static string PendingTool(JsonElement message)
    {
        if (!message.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return "";

        foreach (var part in parts.EnumerateArray())
        {
            if (Text(part, "type") != "tool") continue;
            if (!part.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object) continue;

            var status = Text(state, "status");
            if (status is "completed" or "error" or "cancelled") continue;
            return Text(part, "tool");
        }

        return "";
    }

    /// <summary>Tools that exist to put a question to the human, rather than to work.</summary>
    private static bool Asks(string tool) =>
        tool is "question" or "permission" or "approval";

    /// <summary>The port and token the desktop app last published, if it is still running.</summary>
    private (int Port, string Token, bool Alive) Endpoint()
    {
        try
        {
            if (!File.Exists(_apiPath)) return (0, "", false);

            using var stream = File.OpenRead(_apiPath);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;

            var port = root.TryGetProperty("port", out var portElement) && portElement.ValueKind == JsonValueKind.Number
                ? portElement.GetInt32()
                : 0;
            var token = Text(root, "token");
            var process = root.TryGetProperty("pid", out var pidElement) && pidElement.ValueKind == JsonValueKind.Number
                ? pidElement.GetInt32()
                : 0;

            var alive = process > 0 && System.Diagnostics.Process.GetProcessById(process) is { HasExited: false };
            return (port, token, alive);
        }
        catch
        {
            return (0, "", false);
        }
    }

    private static long Time(JsonElement entry, string name) =>
        entry.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Object
        && time.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64()
            : 0;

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

using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentsLight.Sources;

/// <summary>
/// Reads Claude Code's transcripts. The CLI appends one JSON object per line to
/// <c>~/.claude/projects/&lt;project&gt;/&lt;sessionId&gt;.jsonl</c>, so the tail of that
/// file is the Session's current state and nothing has to be installed or
/// configured.
///
/// What the transcript cannot tell us is "waiting for approval": that prompt
/// lives in the terminal, not in the log. Such a Session reads as running here,
/// and only a hook can refine it.
/// </summary>
public sealed class ClaudeSource : IAgentSource
{
    private readonly string _root;

    /// <summary>Where this source reads from. Reported by the status endpoint so a
    /// stray test override is visible instead of silently showing fixture data.</summary>
    public string Root => _root;

    /// <summary>Why poll a fixed window: a file older than this is history, not live work.</summary>
    public ClaudeSource()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects"))
    {
    }

    /// <summary>Tests point this at a fixture directory instead of the real one.</summary>
    public ClaudeSource(string root) => _root = root;

    /// <summary>Files untouched for longer than this are history, not live work.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromHours(6);

    /// <summary>Only the tail matters, and some transcripts are megabytes long.</summary>
    private const int TailBytes = 64 * 1024;

    /// <summary>An agent that has not written for this long has stopped, whatever it last said.</summary>
    private static readonly TimeSpan BusyGrace = TimeSpan.FromMinutes(5);

    /// <summary>How long a requested tool may be in flight before the turn counts
    /// as over. The transcript keeps growing while the tool runs, so silence is the
    /// signal - a build can take a minute, but a prompt sitting at the terminal
    /// writes nothing at all.</summary>
    private static readonly TimeSpan ToolGrace = TimeSpan.FromSeconds(45);

    /// <summary>A call whose result never arrived is stale, not pending.</summary>
    private static readonly TimeSpan StaleCall = TimeSpan.FromMinutes(10);

    public string Agent => "claude";

    public IEnumerable<AgentSession> Poll()
    {
        if (!Directory.Exists(_root)) return [];

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(_root)
                .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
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
        foreach (var file in files)
        {
            var session = Read(file);
            if (session is not null) sessions.Add(session);
        }
        return sessions;
    }

    private AgentSession? Read(FileInfo file)
    {
        try
        {
            var lines = ReadTail(file.FullName);
            if (lines.Count == 0) return null;

            string sessionId = Path.GetFileNameWithoutExtension(file.Name);
            string cwd = "";
            string aiTitle = "";
            string title = "";
            string lastKind = "";
            string lastStop = "";
            long since = 0;
            // Tool calls the assistant asked for and no result has answered yet.
            var pending = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var line in lines)
            {
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch { continue; }

                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;

                    var type = Text(root, "type");

                    // Every record carries it; the newest is the current directory.
                    var here = Text(root, "cwd");
                    if (here.Length > 0) cwd = here;

                    // A user-given name wins over everything else.
                    var custom = Text(root, "customTitle");
                    if (type == "custom-title" && custom.Length > 0) title = custom;

                    switch (type)
                    {
                        case "assistant":
                        case "user":
                            lastKind = type;
                            lastStop = root.TryGetProperty("message", out var message)
                                ? Text(message, "stop_reason")
                                : "";

                            // A brand-new Session has no title event yet: the first
                            // thing the human typed is the best label available.
                            // content is a plain string there, but an array of blocks
                            // once attachments or tool results are involved.
                            if (type == "user"
                                && title.Length == 0
                                && root.TryGetProperty("message", out var said)
                                && said.TryGetProperty("content", out var content))
                            {
                                title = content.ValueKind switch
                                {
                                    JsonValueKind.String => content.GetString() ?? "",
                                    JsonValueKind.Array => FirstText(content),
                                    _ => "",
                                };
                            }
                            if (root.TryGetProperty("timestamp", out var stamp)
                                && stamp.ValueKind == JsonValueKind.String
                                && DateTimeOffset.TryParse(stamp.GetString(), out var parsed))
                            {
                                since = parsed.ToUnixTimeMilliseconds();
                            }
                            if (root.TryGetProperty("message", out var body) && body.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
                            {
                                TrackTools(type, blocks, pending);
                            }
                            if (root.TryGetProperty("sessionId", out var id) && id.ValueKind == JsonValueKind.String)
                            {
                                var value = id.GetString();
                                if (!string.IsNullOrEmpty(value)) sessionId = value;
                            }
                            break;

                        case "ai-title":
                            var generated = Text(root, "aiTitle");
                            if (generated.Length > 0) aiTitle = generated;
                            break;

                        case "last-prompt":
                            if (title.Length == 0) title = Text(root, "lastPrompt");
                            break;

                    }
                }
            }

            if (title.Length == 0)
            {
                // Project directory names encode the working directory; that is a
                // better label than nothing.
                title = file.Directory?.Name ?? sessionId;
            }

            var age = DateTime.UtcNow - file.LastWriteTimeUtc;
            var state = Classify(lastKind, lastStop, age, pending.Values);

            return new AgentSession("claude", $"claude:{sessionId}", Shorten(title), state, since)
            {
                Cwd = cwd,
                WindowTitle = aiTitle,
            };
        }
        catch
        {
            // A half-written line or a locked file is expected while the CLI runs.
            return null;
        }
    }

    /// <summary>
    /// Tools that stop the turn until the human answers. Mirrors the amber "owes a
    /// decision" state from the DSH strip: yellow is not "finished", it is "blocked
    /// on you", and green stays for a turn that simply closed.
    /// </summary>
    private static readonly HashSet<string> DecisionTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "AskUserQuestion",
        "ExitPlanMode",
    };

    private static string Classify(string lastKind, string stopReason, TimeSpan age, IEnumerable<string> pendingTools)
    {
        if (lastKind.Length == 0) return "idle";

        // A call that never came back must not pin the light amber forever.
        var pending = age < StaleCall ? pendingTools.ToArray() : [];

        if (pending.Length > 0)
        {
            if (pending.Any(name => DecisionTools.Contains(name))) return "waiting";

            // A tool is running: the transcript grows while it does. Silence means
            // the tool is done and the terminal is back at the prompt.
            return age < ToolGrace ? "running" : "done";
        }

        if (lastKind == "assistant")
        {
            // The turn closed and the CLI is not writing: nothing is owed until the
            // human prompts again.
            if (stopReason is "end_turn" or "stop_sequence" or "max_tokens") return "done";
            return age < ToolGrace ? "running" : "done";
        }

        // A prompt with no answer yet, or anything else fresh, is work in progress.
        return age < BusyGrace ? "running" : "idle";
    }

    /// <summary>Keeps the set of tool calls still waiting for their result.</summary>
    private static void TrackTools(string kind, JsonElement blocks, Dictionary<string, string> pending)
    {
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var blockType = Text(block, "type");

            if (kind == "assistant" && blockType == "tool_use")
            {
                var id = Text(block, "id");
                if (id.Length > 0) pending[id] = Text(block, "name");
            }
            else if (kind == "user" && blockType == "tool_result")
            {
                var id = Text(block, "tool_use_id");
                if (id.Length > 0) pending.Remove(id);
            }
        }
    }

    /// <summary>The transcript can be megabytes; only its last lines describe the present.</summary>
    private static List<string> ReadTail(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        var start = Math.Max(0, length - TailBytes);
        stream.Seek(start, SeekOrigin.Begin);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();

        var lines = text.Split('\n');
        // A window that starts mid-line yields a broken first entry.
        return lines.Skip(start == 0 ? 0 : 1)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith('{'))
            .ToList();
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string FirstText(JsonElement blocks)
    {
        foreach (var block in blocks.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && Text(block, "type") == "text"
                && block.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String)
            {
                var value = text.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        return "";
    }
    private static string Shorten(string text)
    {
        var single = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return single.Length > 80 ? single[..79] + "…" : single;
    }
}

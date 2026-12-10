using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentsLight;

/// <summary>
/// The optional hook that tells this strip "a human answer is owed", written into an
/// agent's own configuration file.
///
/// Both agents store hooks the same way - a map from event name to a list of matcher
/// groups, each with a list of commands - so one implementation serves both. What
/// differs is the file, the event that means "waiting on you", and nothing else.
///
/// The edit is careful on purpose: it is somebody else's configuration, other tools
/// write to it, and a broken file stops the agent from starting at all.
/// </summary>
internal sealed class AgentHooks
{
    private readonly string _path;
    private readonly string _event;

    private AgentHooks(string name, string path, string eventName)
    {
        Name = name;
        _path = path;
        _event = eventName;
    }

    public string Name { get; }

    /// <summary>The key AgentIcon knows this agent by.</summary>
    public string AgentKey => Name == "Claude Code" ? "claude" : "codex";

    public string Path2 => _path;

    public string Event => _event;

    public static AgentHooks Claude { get; } = new(
        "Claude Code",
        Environment.GetEnvironmentVariable("AGENTS_LIGHT_CLAUDE_SETTINGS") is { Length: > 0 } custom
            ? custom
            : System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json"),
        "Notification");

    public static AgentHooks Codex { get; } = new(
        "Codex",
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "hooks.json"),
        "PermissionRequest");

    public static IEnumerable<AgentHooks> All => [Claude, Codex];

    public string SettingsPath => _path;

    public string BackupPath => _path + ".bak";

    /// <summary>The command line the agent should run, quoting the path itself.</summary>
    public string Command
    {
        get
        {
            var exe = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "agents-light.exe");
            return $"\"{exe}\" --hook";
        }
    }

    public bool IsInstalled() => NotificationEntries(ReadSettings()).Any(ContainsCommand);

    public string Install()
    {
        Log.Write($"{Name}: install into {_path} (exists={File.Exists(_path)})");
        try
        {
            var root = ReadSettings();
            if (root["hooks"] is not JsonObject hooks)
            {
                hooks = new JsonObject();
                root["hooks"] = hooks;
            }

            if (hooks[_event] is not JsonArray list)
            {
                list = new JsonArray();
                hooks[_event] = list;
            }

            // Replace any older entry: a hook pointing at a copy that has since moved is
            // worse than no hook, and keeping it would look installed.
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] is JsonObject existing && ContainsCommand(existing))
                {
                    list.RemoveAt(i);
                    Log.Write($"{Name}: replaced a previous entry");
                }
            }

            list.Add(new JsonObject
            {
                ["matcher"] = "*",
                ["hooks"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = Command,
                    },
                },
            });

            Write(root);
            Log.Write($"{Name}: installed");
            return $"已写入 {_path}\n原文件备份为 {BackupPath}\n新开的会话生效。";
        }
        catch (Exception error)
        {
            Log.Write($"{Name}: install failed {error.GetType().Name} {error.Message}");
            return IsPermissionProblem(error)
                ? $"没有权限写入 {_path}。"
                : $"写入失败：{error.Message}";
        }
    }

    public string Uninstall()
    {
        try
        {
            var root = ReadSettings();
            if (root["hooks"] is not JsonObject hooks || hooks[_event] is not JsonArray list)
            {
                return "配置里没有这一项，无需移除。";
            }

            var removed = false;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] is JsonObject entry && ContainsCommand(entry))
                {
                    list.RemoveAt(i);
                    removed = true;
                }
            }

            if (!removed) return "配置里没有这一项，无需移除。";

            // Leave no empty containers behind: this file is read by humans too.
            if (list.Count == 0) hooks.Remove(_event);
            if (hooks.Count == 0) root.Remove("hooks");

            Write(root);
            Log.Write($"{Name}: removed");
            return "已移除。";
        }
        catch (Exception error)
        {
            Log.Write($"{Name}: remove failed {error.GetType().Name} {error.Message}");
            return $"移除失败：{error.Message}";
        }
    }

    /// <summary>True when the file exists but does not parse, so the window can say so.</summary>
    public bool SettingsFileIsBroken()
    {
        try
        {
            if (!File.Exists(_path)) return false;
            var text = File.ReadAllText(_path);
            if (string.IsNullOrWhiteSpace(text)) return false;
            JsonNode.Parse(text);
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static bool IsPermissionProblem(Exception error) =>
        error is UnauthorizedAccessException
        || error is System.Security.SecurityException
        || (error is IOException io && (io.HResult & 0xFFFF) is 5 or 32);

    /// <summary>What the reader sees, for diagnosing a hand-edited file.</summary>
    public string Describe()
    {
        var root = ReadSettings();
        var report = new System.Text.StringBuilder();
        report.AppendLine($"file: {_path}");
        report.AppendLine($"exists: {File.Exists(_path)}");
        report.AppendLine($"hooks: {root["hooks"]?.GetType().Name ?? "null"}");
        var list = root["hooks"]?[_event];
        report.AppendLine($"{_event}: {list?.GetType().Name ?? "null"}");
        if (list is JsonArray entries)
        {
            report.AppendLine($"entries: {entries.Count}");
            foreach (var entry in entries)
            {
                report.AppendLine($"  command: {entry?["hooks"]?[0]?["command"]?.GetValue<string>() ?? ""}");
                report.AppendLine($"  matches: {(entry is JsonObject obj && ContainsCommand(obj))}");
            }
        }
        report.AppendLine($"hook configured: {IsInstalled()}");
        report.AppendLine($"agent installed: {AgentIcon.Installed(AgentKey)}");
        return report.ToString();
    }

    private bool ContainsCommand(JsonObject entry)
    {
        if (entry["hooks"] is not JsonArray inner) return false;
        return inner.Any(hook =>
            hook is JsonObject command
            && (command["command"]?.GetValue<string>() ?? "").Contains("--hook", StringComparison.Ordinal)
            && (command["command"]?.GetValue<string>() ?? "").Contains("agents-light", StringComparison.OrdinalIgnoreCase));
    }

    private IEnumerable<JsonObject> NotificationEntries(JsonNode root)
    {
        if (root["hooks"]?[_event] is not JsonArray list) yield break;
        foreach (var entry in list)
        {
            if (entry is JsonObject item) yield return item;
        }
    }

    private JsonObject ReadSettings()
    {
        try
        {
            if (!File.Exists(_path)) return new JsonObject();
            var text = File.ReadAllText(_path);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private void Write(JsonObject root)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        if (File.Exists(_path) && !File.Exists(BackupPath))
        {
            File.Copy(_path, BackupPath);
        }

        // The human may well open this file: escape only what JSON requires, so
        // apostrophes and Chinese stay readable instead of turning into \uXXXX.
        var text = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        // Write then move: a half-written settings file stops the agent starting.
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, text);
        File.Move(temporary, _path, overwrite: true);
    }
}

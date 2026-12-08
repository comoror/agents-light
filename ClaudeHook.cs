using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentsLight;

/// <summary>
/// Reads and edits the Notification hook in Claude Code's global settings.
///
/// The hook is optional: everything except the permission-prompt light works from
/// the transcript alone. It is also an edit to a file the user owns and other tools
/// may already be writing to, so every install is backed up first, the rest of the
/// document is preserved field for field, and uninstalling removes exactly what was
/// added.
/// </summary>
internal static class ClaudeHook
{
    /// <summary>
    /// The hook lives in Claude Code's global settings. The variable exists so the
    /// installer can be exercised against a copy instead of the human's real file.
    /// </summary>
    public static string SettingsPath { get; } =
        Environment.GetEnvironmentVariable("AGENTS_LIGHT_CLAUDE_SETTINGS") is { Length: > 0 } custom
            ? custom
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");

    public static string BackupPath => SettingsPath + ".bak";

    /// <summary>The command line Claude Code should run, quoting the path itself.</summary>
    public static string Command
    {
        get
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "agents-light.exe");
            return $"\"{exe}\" --hook";
        }
    }

    /// <summary>
    /// The same entry as a paste-ready fragment, for a machine where the app is not
    /// allowed to write the file itself. Same JSON the installer would have written.
    /// </summary>
    public static string Snippet =>
        "  \"Notification\": [\n" +
        "    {\n" +
        "      \"matcher\": \"*\",\n" +
        "      \"hooks\": [\n" +
        "        {\n" +
        "          \"type\": \"command\",\n" +
        "          \"command\": \"" + Command.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n" +
        "        }\n" +
        "      ]\n" +
        "    }\n" +
        "  ]";
    public static bool IsInstalled()
    {
        var hooks = ReadNotificationHooks(ReadSettings());
        return hooks.Any(entry => ContainsCommand(entry));
    }

    public static string Install()
    {
        try
        {
            var root = ReadSettings();
            if (root["hooks"] is not JsonObject hooks)
            {
                hooks = new JsonObject();
                root["hooks"] = hooks;
            }

            if (hooks["Notification"] is not JsonArray list)
            {
                list = new JsonArray();
                hooks["Notification"] = list;
            }

            // Drop any older entry first, even one that points at a previous copy of
            // this executable: a hook that calls a binary that has since moved is
            // worse than no hook, and silently keeping it would look installed.
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] is JsonObject existing && ContainsCommand(existing))
                {
                    list.RemoveAt(i);
                    Log.Write("install: replaced a previous entry");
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
            return $"已写入 {SettingsPath}\n原文件备份为 {BackupPath}\n新开的 Claude Code 会话生效。";
        }
        catch (Exception error)
        {
            Log.Write($"install failed: {error.GetType().Name} {error.Message}");
            return IsPermissionProblem(error)
                ? $"需要管理员权限才能写入 {SettingsPath}。"
                : $"写入失败：{error.Message}";
        }
    }

    public static string Uninstall()
    {
        try
        {
            var root = ReadSettings();
            if (root["hooks"] is not JsonObject hooks || hooks["Notification"] is not JsonArray list)
            {
                return "配置里没有通知 hook，无需移除。";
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

            if (!removed) return "配置里没有通知 hook，无需移除。";

            // Leave no empty arrays behind: an empty Notification list is noise in a
            // file the human reads by hand.
            if (list.Count == 0) hooks.Remove("Notification");
            if (hooks.Count == 0) root.Remove("hooks");

            Write(root);
            return "已移除通知 hook。";
        }
        catch (Exception error)
        {
            return $"移除失败：{error.Message}";
        }
    }

    /// <summary>What the reader sees, for diagnosing a hand-edited file.</summary>
    public static string Describe()
    {
        var root = ReadSettings();
        var report = new System.Text.StringBuilder();
        report.AppendLine($"file: {SettingsPath}");
        report.AppendLine($"exists: {File.Exists(SettingsPath)}");
        var hooksNode = root["hooks"];
        report.AppendLine($"hooks: {hooksNode?.GetType().Name ?? "null"}");
        var notification = hooksNode?["Notification"];
        report.AppendLine($"Notification: {notification?.GetType().Name ?? "null"}");
        if (notification is JsonArray list)
        {
            report.AppendLine($"entries: {list.Count}");
            foreach (var entry in list)
            {
                var command = entry?["hooks"]?[0]?["command"]?.GetValue<string>() ?? "";
                report.AppendLine($"  command: {command}");
                report.AppendLine($"  matches: {(entry is JsonObject obj && ContainsCommand(obj))}");
            }
        }
        report.AppendLine($"installed: {IsInstalled()}");
        return report.ToString();
    }
    /// <summary>Access denied, sharing violation and the like: the fix is a bigger token.</summary>
    public static bool IsPermissionProblem(Exception error) =>
        error is UnauthorizedAccessException
        || error is System.Security.SecurityException
        || (error is IOException io && (io.HResult & 0xFFFF) is 5 or 32);
    private static bool ContainsCommand(JsonObject entry)
    {
        if (entry["hooks"] is not JsonArray inner) return false;
        return inner.Any(hook =>
            hook is JsonObject command
            && (command["command"]?.GetValue<string>() ?? "").Contains("--hook", StringComparison.Ordinal)
            && (command["command"]?.GetValue<string>() ?? "").Contains("agents-light", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<JsonObject> ReadNotificationHooks(JsonNode root)
    {
        if (root["hooks"]?["Notification"] is not JsonArray list) yield break;
        foreach (var entry in list)
        {
            if (entry is JsonObject item) yield return item;
        }
    }

    /// <summary>
    /// The file as an object, or an empty one when it cannot be read. A settings file
    /// that someone broke by hand must not take the strip down with it: the worst
    /// case here is that we offer to install something that is already there.
    /// </summary>
    private static JsonObject ReadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new JsonObject();
            var text = File.ReadAllText(SettingsPath);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    /// <summary>True when the file exists but does not parse, so the window can say so.</summary>
    public static bool SettingsFileIsBroken()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return false;
            var text = File.ReadAllText(SettingsPath);
            if (string.IsNullOrWhiteSpace(text)) return false;
            JsonNode.Parse(text);
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void Write(JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        if (File.Exists(SettingsPath) && !File.Exists(BackupPath))
        {
            File.Copy(SettingsPath, BackupPath);
        }

        // The human may well open this file: escape only what JSON requires, so
        // apostrophes and Chinese stay readable instead of turning into \uXXXX.
        var text = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        // Write then move: a half-written settings file stops Claude Code starting.
        var temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, text);
        File.Move(temporary, SettingsPath, overwrite: true);
    }
}

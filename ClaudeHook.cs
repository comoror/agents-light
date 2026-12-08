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

            if (list.Any(entry => entry is JsonObject existing && ContainsCommand(existing)))
            {
                return "已经配置过了。";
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
            return $"写入失败：{error.Message}\n如果本程序是从脚本或自动化工具启动的，它可能没有写用户目录的权限。请关闭后从资源管理器正常启动，再试一次。";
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

    private static JsonObject ReadSettings()
    {
        if (!File.Exists(SettingsPath)) return new JsonObject();
        var text = File.ReadAllText(SettingsPath);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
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

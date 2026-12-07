using System.IO;
using System.Text;
using AgentsLight.Sources;

namespace AgentsLight;

/// <summary>
/// Runs the source parsers against fixtures instead of the human's real history.
/// Kept in the shipped binary on purpose: the shapes it checks are the shapes the
/// agents actually write, and those change without warning, so re-running this on
/// a new machine is cheaper than re-deriving the format from scratch.
/// </summary>
internal static class SelfTest
{
    public static int Run()
    {
        // Next to the executable, not in %TEMP%: a process started from a
        // restricted shell may be allowed to write only its own folder.
        var root = Path.Combine(AppContext.BaseDirectory, "selftest-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var project = Path.Combine(root, "D--SuperXiaoai-demo");
            Directory.CreateDirectory(project);

            // A turn that is still open: the last event is an assistant message
            // whose stop_reason says a tool is running.
            Write(Path.Combine(project, "running.jsonl"), new[]
            {
                """{"type":"user","sessionId":"run-1","timestamp":"TIMESTAMP","message":{"role":"user"}}""",
                """{"type":"last-prompt","lastPrompt":"把 parser 重构一下"}""",
                """{"type":"assistant","sessionId":"run-1","timestamp":"TIMESTAMP","message":{"role":"assistant","stop_reason":"tool_use"}}""",
            });

            // A finished turn.
            Write(Path.Combine(project, "done.jsonl"), new[]
            {
                """{"type":"last-prompt","lastPrompt":"修一下构建失败"}""",
                """{"type":"assistant","sessionId":"done-1","timestamp":"TIMESTAMP","message":{"role":"assistant","stop_reason":"end_turn"}}""",
            });

            // A user-assigned title must win over the first prompt.
            Write(Path.Combine(project, "titled.jsonl"), new[]
            {
                """{"type":"last-prompt","lastPrompt":"一段很长的初始提示"}""",
                """{"type":"custom-title","customTitle":"重构 parser"}""",
                """{"type":"assistant","sessionId":"titled-1","timestamp":"TIMESTAMP","message":{"role":"assistant","stop_reason":"end_turn"}}""",
            });

            // A tool that stops the turn until the human answers: the amber state.
            Write(Path.Combine(project, "waiting.jsonl"), new[]
            {
                """{"type":"last-prompt","lastPrompt":"这个方案可行吗"}""",
                """{"type":"assistant","sessionId":"wait-1","timestamp":"TIMESTAMP","message":{"role":"assistant","stop_reason":"tool_use","content":[{"type":"tool_use","id":"toolu_1","name":"AskUserQuestion"}]}}""",
            });

            // The same shape, but the tool is an ordinary one that answers itself:
            // that is work in progress, not a decision owed.
            Write(Path.Combine(project, "busy.jsonl"), new[]
            {
                """{"type":"last-prompt","lastPrompt":"跑一下测试"}""",
                """{"type":"assistant","sessionId":"busy-1","timestamp":"TIMESTAMP","message":{"role":"assistant","stop_reason":"tool_use","content":[{"type":"tool_use","id":"toolu_2","name":"Bash"}]}}""",
            });

            var found = new ClaudeSource(root).Poll().ToDictionary(session => session.Id);
            var failures = 0;

            failures += Expect(found, "claude:run-1", "running", "把 parser 重构一下");
            failures += Expect(found, "claude:done-1", "done", "修一下构建失败");
            failures += Expect(found, "claude:titled-1", "done", "重构 parser");
            failures += Expect(found, "claude:wait-1", "waiting", "这个方案可行吗");
            failures += Expect(found, "claude:busy-1", "running", "跑一下测试");

            Console.WriteLine(failures == 0
                ? $"ok - {found.Count} sessions parsed (running / done / custom title / waiting / busy)"
                : $"{failures} checks failed");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup only */ }
        }
    }

    private static int Expect(Dictionary<string, AgentSession> found, string id, string state, string title)
    {
        if (!found.TryGetValue(id, out var session))
        {
            Console.WriteLine($"FAIL {id}: missing");
            return 1;
        }

        var ok = true;
        if (session.State != state)
        {
            Console.WriteLine($"FAIL {id}: state={session.State}, want {state}");
            ok = false;
        }
        if (session.Title != title)
        {
            Console.WriteLine($"FAIL {id}: title='{session.Title}', want '{title}'");
            ok = false;
        }
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Fixtures need a fresh timestamp: the source ignores transcripts whose file
    /// is older than its live window, and a fixed date would rot within hours.
    /// </summary>
    private static void Write(string path, string[] lines)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("O");
        var text = string.Join("\n", lines.Select(line => line.Replace("TIMESTAMP", stamp)));
        File.WriteAllText(path, text + "\n", new UTF8Encoding(false));
    }
}

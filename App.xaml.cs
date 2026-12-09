using System.Threading;
using System.Windows;

namespace AgentsLight;

public partial class App : Application
{
    private Mutex? _instanceLock;
    private bool _ownsLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        // One strip per desktop: a second instance would fight for port 17800
        // and silently serve nothing. After a self-update the predecessor is
        // still alive for a moment, so that case waits instead of exiting.
        var afterUpdate = Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals("--after-update", StringComparison.OrdinalIgnoreCase));

        // A parser that only ever sees the human's real history is untestable, so
        // this mode runs it against fixtures and prints what it concluded. It runs
        // before the single-instance check: a test must not be blocked by the
        // strip the human is already using.
        if (Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            var code = SelfTest.Run();
            Environment.Exit(code);
            return;
        }

        // Same reason as the self-test: answering "what would the strip show for
        // this directory?" must not require stopping the strip the human is using,
        // and a second instance would be refused by the single-instance lock.
        var probeIndex = Array.FindIndex(
            Environment.GetCommandLineArgs(),
            argument => argument.Equals("--probe", StringComparison.OrdinalIgnoreCase));
        if (probeIndex >= 0 && probeIndex + 1 < Environment.GetCommandLineArgs().Length)
        {
            var code = Probe.Run(Environment.GetCommandLineArgs()[probeIndex + 1]);
            Environment.Exit(code);
            return;
        }

        // Claude Code runs this with the notification event on stdin. It must exit
        // before the single-instance lock: it is a short-lived helper, not a strip.
        if (Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals("--hook", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(Hook.Run());
            return;
        }

        if (Environment.GetCommandLineArgs().Any(a => a.Equals("--windows", StringComparison.OrdinalIgnoreCase)))
        {
            var names = WaitingWindows.Names().ToList();
            Console.WriteLine($"waiting windows: {names.Count}");
            foreach (var name in names) Console.WriteLine($"  [{name}]");
            Environment.Exit(0);
            return;
        }

        // Also usable headless: the checkbox in the settings window is the normal way,
        // but a script or a fresh install has no window to click.
        var flags = Environment.GetCommandLineArgs();
        if (flags.Any(a => a.Equals("--autostart-on", StringComparison.OrdinalIgnoreCase)))
        {
            var (ok, message) = Autostart.Enable();
            Console.WriteLine(message);
            Environment.Exit(ok ? 0 : 1);
            return;
        }

        if (flags.Any(a => a.Equals("--autostart-off", StringComparison.OrdinalIgnoreCase)))
        {
            var (ok, message) = Autostart.Disable();
            Console.WriteLine(message);
            Environment.Exit(ok ? 0 : 1);
            return;
        }

        if (flags.Any(a => a.Equals("--autostart-check", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(Autostart.IsEnabled ? "on" : "off");
            Environment.Exit(0);
            return;
        }
        var iconIndex = Array.FindIndex(Environment.GetCommandLineArgs(), a => a.Equals("--icons", StringComparison.OrdinalIgnoreCase));
        if (iconIndex >= 0)
        {
            foreach (var agent in new[] { "claude", "codex", "dsh", "mimo" })
            {
                Console.WriteLine($"{agent}:");
                Console.Write(AgentIcon.Describe(agent));
            }
            Environment.Exit(0);
            return;
        }

        if (Environment.GetCommandLineArgs().Any(a => a.Equals("--check-hook", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(AgentHooks.Claude.Describe());
            Console.WriteLine(AgentHooks.Codex.Describe());
            Environment.Exit(0);
            return;
        }

        // The same two actions the settings window offers, for a scripted install.
        Log.Write("start: " + string.Join(" ", flags));

        if (flags.Any(a => a.Equals("--install-hook", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(AgentHooks.Claude.Install());
            Console.WriteLine(AgentHooks.Codex.Install());
            Environment.Exit(0);
            return;
        }
        if (flags.Any(a => a.Equals("--uninstall-hook", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(AgentHooks.Claude.Uninstall());
            Console.WriteLine(AgentHooks.Codex.Uninstall());
            Environment.Exit(0);
            return;
        }

        _instanceLock = new Mutex(false, @"Local\AgentsLight.SingleInstance");
        _ownsLock = afterUpdate
            ? _instanceLock.WaitOne(TimeSpan.FromSeconds(12))
            : _instanceLock.WaitOne(0);

        if (!_ownsLock)
        {
            // Another strip owns the lock. Asking that one to open its settings window
            // is the only way that works: this copy is not the process that serves the
            // endpoint or draws anything.
            var settingsWanted = Environment.GetCommandLineArgs()
                .Any(argument => argument.Equals("--settings", StringComparison.OrdinalIgnoreCase));

            if (settingsWanted) AskRunningInstanceToOpenSettings();

            // Nothing is built yet: the window is created below, after the lock is
            // held. Assigning a null StartupUri here used to throw instead.
            Shutdown();
            return;
        }

        base.OnStartup(e);
        new MainWindow().Show();

        // Shown once, and only when the optional hook is missing: a first run that
        // finds everything already in place stays quiet.
        var settingsRequested = Environment.GetCommandLineArgs()
            .Any(argument => argument.Equals("--settings", StringComparison.OrdinalIgnoreCase));

        if (settingsRequested) new SettingsWindow().Show();
        else if (Onboarding.FirstRunWithoutHook()) new SettingsWindow().Show();
    }

    /// <summary>
    /// Tells the running strip to open its settings window. Best effort: if it does not
    /// answer, there is nothing left to do from here anyway.
    /// </summary>
    private static void AskRunningInstanceToOpenSettings()
    {
        try
        {
            var port = int.TryParse(Environment.GetEnvironmentVariable("AGENTS_LIGHT_PORT"), out var custom)
                ? custom
                : 17810;

            using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var content = new System.Net.Http.StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            client.PostAsync($"http://127.0.0.1:{port}/settings", content).GetAwaiter().GetResult();
            Log.Write("settings forwarded to the running instance");
        }
        catch (Exception error)
        {
            Log.Write($"settings forward failed: {error.Message}");
        }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsLock)
        {
            try { _instanceLock?.ReleaseMutex(); } catch { /* already gone */ }
        }
        _instanceLock?.Dispose();
        base.OnExit(e);
    }
}

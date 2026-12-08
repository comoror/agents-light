using AgentsLight.Sources;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AgentsLight;

/// <summary>
/// One always-on-top capsule at the top of the screen: one light per DSH Session.
/// The Host plugin pushes whole snapshots here; this window only renders them.
/// </summary>
public partial class MainWindow : Window
{
    // ---------------------------------------------------------------- tuning
    // Two builds cannot share a port, and testing a new one must not disturb the
    // strip that is already running, so the port can be overridden.
    private static readonly int Port =
        int.TryParse(Environment.GetEnvironmentVariable("AGENTS_LIGHT_PORT"), out var port) ? port : 17810;
    private const double Scale = 1.0;
    private const int DoneGreenHold = 0;      // reserved; done stays green
    private const int MaxLights = 8;

    private static readonly double FontMain = Math.Round(13 * Scale);
    private static readonly double DotSize = Math.Round(17 * Scale);
    private static readonly double PadH = Math.Round(16 * Scale);
    private static readonly double PadV = Math.Round(9 * Scale);
    /// <summary>Half the rail width, so the ends are semicircles, not ellipses.
    /// A larger radius gets clamped horizontally and the cap looks pointed.</summary>
    private static readonly double Radius = Math.Round(18 * Scale);
    private static readonly double Gap = Math.Round(16 * Scale);
    private static readonly double LabelGap = Math.Round(8 * Scale);
    private static readonly double BrandGap = Math.Round(14 * Scale);
    private static readonly int TitleChars = (int)Math.Round(16 / Math.Max(Scale, 0.5));

    // The rail shows lights only; the panel adds the titles on hover. The window
    // keeps the wider size at all times so opening does not have to move it.
    /// <summary>Collapsed rail: just wide enough for one light, so nothing else shows.</summary>
    private static readonly double ExpandedWidth = Math.Round(360 * Scale);
    private static readonly double RowGap = Math.Round(3 * Scale);
    /// <summary>Same height in both views, so the capsule never jumps on hover.</summary>
    /// <summary>How long a hook-reported ask stays live without transcript progress.</summary>
    private static readonly TimeSpan AskLifetime = TimeSpan.FromMinutes(15);

    private static readonly double RowHeight = Math.Round(DotSize + 10 * Scale);
    private static readonly double IconGap = Math.Round(8 * Scale);
    /// <summary>Title column width: panel minus icon, light and gaps.</summary>
    private static readonly double LabelWidth = Math.Round(ExpandedWidth - 24 * Scale - (DotSize + 3) - DotSize - 24 * Scale);
    /// <summary>The rail hugs its lights; the wide padding is for the open panel.</summary>
    private static readonly double RailPadH = Math.Round(9 * Scale);
    private static readonly double RailWidth = Math.Round(DotSize + RailPadH * 2);
    private static readonly double RightMargin = Math.Round(6 * Scale);
    private static readonly TimeSpan Slide = TimeSpan.FromMilliseconds(160);
    private static readonly double PanelWidth = Math.Round(ExpandedWidth - RailPadH * 2);
    /// <summary>How long an already-opened row lingers grey before it leaves.</summary>
    private static readonly long AckHideMs = 10 * 60 * 1000;

    // ----------------------------------------------------------------- state
    private sealed class SessionInfo
    {
        public string Id = "";
        public string Title = "";
        public string State = "idle";
        /// <summary>Which agent produced this Session: "dsh" or a source's Agent id.</summary>
        public string Agent = "dsh";
        public long Since;
        /// <summary>Where the agent was working; empty when unknown.</summary>
        public string Cwd = "";
        /// <summary>Name the agent writes into the window title; used to find it.</summary>
        public string WindowTitle = "";
        /// <summary>Arrival order, so a lane never moves once it is on screen.</summary>
        public long FirstSeen;
    }

    private readonly Dictionary<string, SessionInfo> _hostSessions = new();
    /// <summary>Rebuilt from the local sources on every poll, never from a push.</summary>
    private readonly Dictionary<string, SessionInfo> _localSessions = new();
    private readonly IAgentSource[] _sources = CreateSources();

    /// <summary>Tests point the Claude reader at fixtures instead of real history.</summary>
    private static IAgentSource[] CreateSources()
    {
        var root = Environment.GetEnvironmentVariable("AGENTS_LIGHT_CLAUDE_ROOT");
        var claude = string.IsNullOrWhiteSpace(root) ? new ClaudeSource() : new ClaudeSource(root);

        var codexRoot = Environment.GetEnvironmentVariable("AGENTS_LIGHT_CODEX_ROOT");
        var codex = string.IsNullOrWhiteSpace(codexRoot) ? new CodexSource() : new CodexSource(codexRoot);

        var mimoApi = Environment.GetEnvironmentVariable("AGENTS_LIGHT_MIMO_API");
        var mimo = string.IsNullOrWhiteSpace(mimoApi) ? new MimoSource() : new MimoSource(mimoApi);

        // Said out loud on every start: a leftover override once made the strip show
        // fixture Sessions for an hour while a real one was running.
        Console.Error.WriteLine($"claude source: {claude.Root}");
        Console.Error.WriteLine($"codex source: {codex.Root}");
        Console.Error.WriteLine($"mimo source: {mimo.Root}");
        return [claude, codex, mimo];
    }
    private readonly Dictionary<string, string> _acked = new();

    /// <summary>
    /// Sessions a hook said are waiting on the human, keyed by session id, valued
    /// by when the hook said it. A permission prompt never reaches the transcript,
    /// so this is the only evidence that the CLI is blocked rather than busy.
    /// </summary>
    private readonly Dictionary<string, DateTime> _asks = new();

    /// <summary>Asks that came from a window title, so clearing only touches those.</summary>
    private readonly HashSet<string> _windowAsks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastStates = new();
    private readonly Dictionary<string, SolidColorBrush> _brushes = new();
    private long _nextSeen;
    private bool _expanded;
    /// <summary>Titles and icons: hidden while collapsed so the rail shows lights only.</summary>
    private readonly List<UIElement> _reveal = new();
    /// <summary>Row/highlight pairs: hover is polled, not event-driven, because a
    /// row rebuilt under a stationary pointer never receives MouseEnter.</summary>
    private readonly List<Grid> _rows = new();
    private DispatcherTimer? _collapseTimer;
    private bool _soundEnabled;
    private DateTime _lastSoundAt = DateTime.MinValue;
    private bool _updateCheckEnabled;
    /// <summary>True when the DSH plugin started this process and owns updates.</summary>
    private bool _managed;
    private MenuItem? _checkItem;
    private string? _latestTag;
    private string? _releaseUrl;
    private string _updateSummary = "unchecked";
    private string? _pending;
    private string _lastAck = "";
    private DateTime _lastPush = DateTime.MinValue;
    private string _signature = "";
    private IntPtr _dshHwnd = IntPtr.Zero;
    private double _lastLeft = double.NaN;
    private bool _hovered;
    private double _opacityTarget = -1;
    /// <summary>Set once the human drags the strip; auto-centering then stops.</summary>
    private bool _pinned;
    private int _clicks;
    private string _focusTrace = "";
    private IntPtr _selfHandle;

    private readonly TcpListener? _listener;
    private readonly DispatcherTimer _timer;

    public MainWindow()
    {
        InitializeComponent();

        Shell.CornerRadius = new CornerRadius(Radius);
        // Padding belongs to the open panel; the collapsed rail sets its own.
        Shell.Padding = new Thickness(RailPadH, PadV + 3, RailPadH, PadV + 3);
        Hint.FontSize = FontMain;
        Hint.Visibility = Visibility.Collapsed;

        // Settings live here; without this the first write fails and the strip
        // dies on a machine that has never run it.
        System.IO.Directory.CreateDirectory(StateDir);

        // The capsule rests as a narrow rail of lights and slides open to the
        // left on hover, so the strip stays out of the way until asked.
        Width = ExpandedWidth;
        PanelHost.Width = PanelWidth;
        Shell.Width = RailWidth;
        MouseEnter += (_, _) => Expand();
        MouseLeave += (_, _) => ScheduleCollapse();


        try
        {
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
        }
        catch (Exception error)
        {
            MessageBox.Show(
                $"DSH Lights could not listen on 127.0.0.1:{Port}.\n\n{error.Message}",
                "DSH Lights");
            Application.Current.Shutdown(1);
            _listener = null;
        }

        if (_listener is not null)
        {
            var server = new Thread(ServeLoop) { IsBackground = true, Name = "dsh-lights-http" };
            server.Start();
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        _timer.Tick += (_, _) =>
        {
            RefreshDshHandle();
            Tick();
        };
        _timer.Start();

        Loaded += async (_, _) =>
        {
            Place();
            // Render once up front: with no Host ever connected no snapshot
            // arrives, so this is the only chance to say "no data" instead of
            // leaving whatever placeholder the XAML carries.
            Rebuild();
            UnpinDshIfTopmost();

            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--update", StringComparison.OrdinalIgnoreCase)))
            {
                await Task.Delay(500);
                await SilentUpdateAsync();
                return;
            }

            if (!UpdatesEnabled || !_updateCheckEnabled) return;
            if (LoadLastAutomaticCheck() == DateTime.Today)
            {
                LogFocus("update: already checked today");
                return;
            }

            await Task.Delay(3000);
            await CheckForUpdatesAsync(manual: false);
        };
        _soundEnabled = LoadSound();
        // Launched by the DSH plugin: that half owns the binary and its updates,
        // so a self-update here would fork the installation into two copies.
        _managed = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--managed", StringComparison.OrdinalIgnoreCase));
        _updateCheckEnabled = !_managed && LoadUpdateCheck();
        RestorePosition();
        ContextMenu = BuildMenu();

        // Open the menu explicitly: on an activatable topmost window the first
        // right-click is spent activating the window, so the implicit
        // ContextMenuOpening path swallows it.
        MouseRightButtonUp += (_, args) =>
        {
            args.Handled = true;
            if (ContextMenu is null) return;
            ContextMenu.PlacementTarget = this;
            ContextMenu.IsOpen = true;
        };
        // The settings are one right-click away: the strip has no menu bar, and a
        // gear on a twenty pixel capsule would be worse than a context menu.
        Shell.MouseRightButtonUp += (_, _) => OpenSettings();
        MouseEnter += (_, _) => { _hovered = true; ApplyOpacity(); };
        MouseLeave += (_, _) => { _hovered = false; ApplyOpacity(); };
        SourceInitialized += (_, _) => HardenChrome();

        // Dragging belongs to the whole capsule, not just the grip: rows consume
        // their own clicks, so anything else on the rail is free to move it.
        void Drag(MouseButtonEventArgs args)
        {
            args.Handled = true;
            try { DragMove(); } catch { /* button released mid-drag */ }
            _pinned = true;
            SavePosition();
        }

        Shell.MouseLeftButtonDown += (_, args) => Drag(args);
        GripBox.MouseLeftButtonDown += (_, args) => Drag(args);
        Closed += (_, _) =>
        {
            _timer.Stop();
            try { _listener?.Stop(); } catch { /* shutting down */ }
        };
    }

    /// <summary>
    /// One distinct cue per meaningful transition. The tones are synthesised
    /// instead of delegated to MessageBeep on purpose: system sound schemes
    /// frequently map several events to the same WAV, and "finished" sounding
    /// exactly like "needs your decision" defeats the point.
    /// </summary>
    private void ConsiderSound(string previous, string current)
    {
        if (!_soundEnabled) return;

        string? file;
        (int Frequency, int Milliseconds)[] fallback;
        var gain = 1.0;

        switch (current)
        {
            case "waiting":
                // Windows "Exclamation": a restrained two-tone nudge.
                file = MediaPath("Windows Exclamation.wav");
                fallback = [(660, 90), (990, 110)];
                break;
            case "error":
                // "Critical Stop": the shortest cue Windows ships that still
                // sounds like something went wrong.
                file = MediaPath("Windows Critical Stop.wav");
                fallback = [(520, 90), (392, 90), (294, 120)];
                break;
            case "done" when previous is "running" or "waiting":
                // "tada" is the one Windows cue that reads as "that is done".
                file = MediaPath("tada.wav");
                fallback = [(587, 130)];
                gain = 0.60;
                break;
            default:
                return;
        }

        // Trimmed or non-standard Windows: fall back to the synthesised cue.
        if (!System.IO.File.Exists(file)) file = null;

        // Several lanes finishing together must not become a machine gun.
        if ((DateTime.UtcNow - _lastSoundAt).TotalSeconds < 2)
        {
            LogFocus($"sound {previous}->{current} suppressed (debounce)");
            return;
        }
        _lastSoundAt = DateTime.UtcNow;

        LogFocus($"sound {previous}->{current} play={(file is null ? "tone" : System.IO.Path.GetFileName(file))}");
        if (file is not null) PlayWaveFile(file);
        else PlayTones(fallback, gain);
    }

    private static string MediaPath(string name) => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", name);

    private static void PlayWaveFile(string path)
    {
        try
        {
            PlaySoundFile(path, IntPtr.Zero, SndFilename | SndAsync | SndNoDefault);
        }
        catch
        {
            // No audio device: silence beats a crash.
        }
    }

    private static IntPtr _soundBuffer = IntPtr.Zero;

    private static void PlayTones((int Frequency, int Milliseconds)[] notes, double gain)
    {
        try
        {
            var wav = BuildWave(notes, gain);
            if (_soundBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_soundBuffer);
            _soundBuffer = Marshal.AllocHGlobal(wav.Length);
            Marshal.Copy(wav, 0, _soundBuffer, wav.Length);
            PlaySoundMem(_soundBuffer, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
        }
        catch
        {
            // No audio device, no permission: silence beats a crash.
        }
    }

    /// <summary>16-bit mono PCM at 22 kHz with short fades, so notes do not click.</summary>
    private static byte[] BuildWave((int Frequency, int Milliseconds)[] notes, double gain)
    {
        const int rate = 22050;
        var amplitude = 9000 * gain;
        var samples = new List<short>();

        foreach (var (frequency, milliseconds) in notes)
        {
            var count = rate * milliseconds / 1000;
            var fade = Math.Max(1, rate / 100); // 10ms attack/release: no edge click
            for (var i = 0; i < count; i++)
            {
                var envelope = Math.Min(1.0, Math.Min((double)i / fade, (double)(count - i) / fade));
                var value = Math.Sin(2 * Math.PI * frequency * i / rate) * amplitude * envelope;
                samples.Add((short)value);
            }
            for (var i = 0; i < rate / 40; i++) samples.Add(0);
        }

        using var stream = new System.IO.MemoryStream();
        using var writer = new System.IO.BinaryWriter(stream);
        var dataBytes = samples.Count * 2;
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);
        foreach (var sample in samples) writer.Write(sample);
        writer.Flush();
        return stream.ToArray();
    }

    // ------------------------------------------------------------------ update
    // Off until this project has a release channel of its own. The strip was
    // copied from dsh-lights, and inheriting its manifest meant a fresh
    // agents-light 0.1.0 was offered "0.3.2" and would have replaced itself with
    // the other product's build.
    private static readonly bool UpdatesEnabled = false;

    // Primary source: a static manifest on the author's update site. No rate
    // limit, and it carries sha256 + release notes; the GitHub API is only the
    // fallback because anonymous calls are capped at 60/hour per IP.
    private const string ManifestUrl = "https://update.0310298.com/agents-light/version.json";
    private const string LatestReleaseApi =
        "https://api.github.com/repos/comoror/agents-light/releases/latest";
    private const string ReleasesPage = "https://github.com/comoror/agents-light/releases";

    private sealed record UpdateInfo(string Version, string? DownloadUrl, string? Notes, string? Sha256);

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        // GitHub rejects requests without a User-Agent.
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"dsh-lights/{CurrentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static string CurrentVersion
    {
        get
        {
            var version = typeof(MainWindow).Assembly.GetName().Version;
            return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    private static string UpdateFile => System.IO.Path.Combine(StateDir, "update.txt");

    private static bool LoadUpdateCheck()
    {
        try
        {
            return !System.IO.File.Exists(UpdateFile)
                || System.IO.File.ReadAllText(UpdateFile).Trim() != "off";
        }
        catch
        {
            return true;
        }
    }

    private void SaveUpdateCheck()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(UpdateFile, _updateCheckEnabled ? "on" : "off");
        }
        catch
        {
            // A read-only profile just forgets the preference.
        }
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkItem is not null) _checkItem.Header = manual ? Strings.MenuChecking : Strings.MenuCheck;

        var info = await FetchUpdateInfoAsync();
        if (info is null)
        {
            _updateSummary = "failed";
            if (_checkItem is not null) _checkItem.Header = Strings.MenuCheck;
            if (manual) MessageBox.Show(Strings.CheckFailed, "DSH Lights");
            return;
        }

        var behind = CompareVersions(info.Version, CurrentVersion) > 0;
        _latestTag = info.Version;
        _releaseUrl = info.DownloadUrl ?? ReleasesPage;
        _updateSummary = $"current={CurrentVersion} latest={info.Version} behind={behind}";
        LogFocus($"update {_updateSummary}");
        if (!manual) SaveLastAutomaticCheck();

        if (_checkItem is not null)
        {
            _checkItem.Header = behind ? Strings.MenuCheckAvailable(info.Version) : Strings.MenuCheck;
        }

        if (!behind)
        {
            _pendingUpdate = null;
            if (manual) MessageBox.Show(Strings.UpToDate(CurrentVersion), "DSH Lights");
            return;
        }

        _pendingUpdate = info;
        var body = Strings.NewVersion(info.Version, CurrentVersion);
        if (!string.IsNullOrWhiteSpace(info.Notes)) body += $"\n\n{info.Notes.Trim()}";

        // Offer once per version per run: a strip that nags on every launch is
        // worse than one that stays quiet and keeps the news in the menu.
        if (!manual && _offeredVersion == info.Version) return;
        _offeredVersion = info.Version;

        // Only an .exe asset may be fetched automatically: the GitHub fallback
        // hands back a release *page*, and saving that would produce a broken file.
        var canDownload = !string.IsNullOrWhiteSpace(info.DownloadUrl)
            && info.DownloadUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var prompt = canDownload
            ? $"{body}\n\n{Strings.InstallPrompt}"
            : $"{body}\n\n{Strings.ManualDownloadPrompt}";

        var answer = MessageBox.Show(prompt, "DSH Lights",
            MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer != MessageBoxResult.Yes) return;

        if (canDownload) await DownloadAndLaunchAsync(info, silent: false);
        else OpenReleasePage();
    }

    /// <summary>
    /// Saves the new build into the downloads folder and hands over to it.
    /// Nothing is overwritten: every build keeps its version in the file name,
    /// so a bad update can never destroy the copy that is currently running.
    /// </summary>
    private async Task DownloadAndLaunchAsync(UpdateInfo info, bool silent)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl)) return;

        var folder = UpdateFolder();
        var target = System.IO.Path.Combine(folder, $"dsh-lights-{info.Version}.exe");
        var partial = target + ".part";

        // A previous run may already have fetched this build; re-downloading it
        // every day would be pointless.
        if (System.IO.File.Exists(target) && HashMatches(target, info.Sha256))
        {
            LogFocus($"update already downloaded {target}, launching");
            LaunchBuild(target, folder, silent);
            return;
        }

        if (_checkItem is not null) _checkItem.Header = Strings.MenuDownloading;
        LogFocus($"update download start {info.Version} -> {target}");

        try
        {
            using var response = await Http.GetAsync(info.DownloadUrl);
            response.EnsureSuccessStatusCode();
            await using (var file = System.IO.File.Create(partial))
            {
                await response.Content.CopyToAsync(file);
            }

            if (!string.IsNullOrWhiteSpace(info.Sha256))
            {
                var actual = await Task.Run(() => Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.IO.File.ReadAllBytes(partial))).ToLowerInvariant());
                if (!string.Equals(actual, info.Sha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                {
                    System.IO.File.Delete(partial);
                    throw new InvalidOperationException(Strings.ChecksumMismatch);
                }
            }

            System.IO.File.Move(partial, target, overwrite: true);
        }
        catch (Exception error)
        {
            LogFocus($"update download failed: {error.GetType().Name} {error.Message}");
            if (_checkItem is not null) _checkItem.Header = Strings.MenuCheck;
            try { if (System.IO.File.Exists(partial)) System.IO.File.Delete(partial); } catch { /* best effort */ }
            if (silent) { Application.Current.Shutdown(1); return; }
            MessageBox.Show(Strings.DownloadFailed(error.Message), "DSH Lights");
            return;
        }

        LogFocus($"update saved {target}, launching it");
        LaunchBuild(target, folder, silent);
    }

    /// <summary>Hands over to the freshly downloaded build and steps aside.</summary>
    private void LaunchBuild(string target, string folder, bool silent)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = true,
                Arguments = "--after-update",
                WorkingDirectory = folder,
            });
        }
        catch (Exception error)
        {
            LogFocus($"update launch failed: {error.GetType().Name}");
            if (!silent)
            {
                MessageBox.Show(Strings.LaunchFailed(target), "DSH Lights");
            }
            return;
        }

        Application.Current.Shutdown();
    }

    private static bool HashMatches(string path, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;
        try
        {
            var actual = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(path)))
                .ToLowerInvariant();
            return string.Equals(actual, expected.Trim().ToLowerInvariant(), StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The user's Downloads folder, falling back to the profile root.</summary>
    private static string DownloadsFolder()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = System.IO.Path.Combine(profile, "Downloads");
        return System.IO.Directory.Exists(downloads) ? downloads : profile;
    }

    /// <summary>
    /// First folder this process may actually write to: Downloads, then the
    /// program's own folder, then temp. Locked-down machines exist.
    /// </summary>
    private static string UpdateFolder()
    {
        string?[] candidates =
        [
            DownloadsFolder(),
            System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty),
            System.IO.Path.GetTempPath(),
        ];

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                var probe = System.IO.Path.Combine(candidate, "dsh-lights-write-probe.tmp");
                System.IO.File.WriteAllText(probe, "probe");
                System.IO.File.Delete(probe);
                return candidate;
            }
            catch
            {
                // Try the next one.
            }
        }

        return DownloadsFolder();
    }

    /// <summary>
    /// Unattended update, used by <c>--update</c>: check, install, restart, exit.
    /// No dialogs, because a headless caller cannot answer them.
    /// </summary>
    private async Task SilentUpdateAsync()
    {
        var info = await FetchUpdateInfoAsync();
        if (info is null)
        {
            LogFocus("silent update: check failed");
            Application.Current.Shutdown(1);
            return;
        }

        if (CompareVersions(info.Version, CurrentVersion) <= 0)
        {
            LogFocus($"silent update: already at {CurrentVersion}");
            Application.Current.Shutdown(0);
            return;
        }

        if (string.IsNullOrWhiteSpace(info.DownloadUrl) || string.IsNullOrWhiteSpace(info.Sha256))
        {
            LogFocus($"silent update: {info.Version} has no checksum, refusing");
            Application.Current.Shutdown(1);
            return;
        }

        LogFocus($"silent update: {CurrentVersion} -> {info.Version}");
        await DownloadAndLaunchAsync(info, silent: true);
    }

    private static string LastCheckFile => System.IO.Path.Combine(StateDir, "last-check.txt");

    /// <summary>Date of the last successful automatic check, or MinValue.</summary>
    private static DateTime LoadLastAutomaticCheck()
    {
        try
        {
            return System.IO.File.Exists(LastCheckFile)
                && DateTime.TryParse(System.IO.File.ReadAllText(LastCheckFile).Trim(), out var date)
                ? date.Date
                : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static void SaveLastAutomaticCheck()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(LastCheckFile, DateTime.Now.ToString("yyyy-MM-dd"));
        }
        catch
        {
            // Unwritable profile: the worst case is one extra request per launch.
        }
    }

    private async Task<UpdateInfo?> FetchUpdateInfoAsync()
    {
        try
        {
            using var response = await Http.GetAsync(ManifestUrl);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = document.RootElement;
                var version = root.TryGetProperty("version", out var v) ? v.GetString() : null;
                if (!string.IsNullOrWhiteSpace(version))
                {
                    return new UpdateInfo(
                        version!,
                        root.TryGetProperty("download_url", out var d) ? d.GetString() : null,
                        root.TryGetProperty("notes", out var n) ? n.GetString() : null,
                        root.TryGetProperty("sha256", out var s) ? s.GetString() : null);
                }
            }
        }
        catch (Exception error)
        {
            LogFocus($"manifest failed: {error.GetType().Name}");
        }

        try
        {
            using var response = await Http.GetAsync(LatestReleaseApi);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = document.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) return null;
            return new UpdateInfo(
                tag!,
                root.TryGetProperty("html_url", out var u) ? u.GetString() : null,
                root.TryGetProperty("body", out var b) ? b.GetString() : null,
                null); // the release API exposes no checksum: download stays manual
        }
        catch (Exception error)
        {
            LogFocus($"release api failed: {error.GetType().Name}");
            return null;
        }
    }

    private UpdateInfo? _pendingUpdate;
    private string? _offeredVersion;

    private void OpenReleasePage()
    {
        var url = _releaseUrl ?? ReleasesPage;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No browser association: the URL is in the log.
        }
    }

    /// <summary>Compares dotted versions, ignoring a leading v and any suffix.</summary>
    private static int CompareVersions(string left, string right)
    {
        static int[] Parts(string value) => value
            .TrimStart('v', 'V')
            .Split('-')[0]
            .Split('.')
            .Select(part => int.TryParse(part, out var number) ? number : 0)
            .ToArray();

        var a = Parts(left);
        var b = Parts(right);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    // ------------------------------------------------------------- lifecycle
    internal static string StateDirectory => StateDir;

    private static string StateDir => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agents-light");

    private static string StateFile => System.IO.Path.Combine(StateDir, "window.txt");

    private static string SoundFile => System.IO.Path.Combine(StateDir, "sound.txt");

    private static bool LoadSound()
    {
        try
        {
            // Opt-in: a fresh install is silent until the menu turns cues on.
            return System.IO.File.Exists(SoundFile)
                && System.IO.File.ReadAllText(SoundFile).Trim() == "on";
        }
        catch
        {
            return false;
        }
    }

    private void SaveSound()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(SoundFile, _soundEnabled ? "on" : "off");
        }
        catch
        {
            // A read-only profile just forgets the preference.
        }
    }

    /// <summary>Restore the hand-placed position from the last run.</summary>
    private void RestorePosition()
    {
        try
        {
            if (!System.IO.File.Exists(StateFile)) return;
            var parts = System.IO.File.ReadAllText(StateFile).Split(';');
            if (parts.Length != 2) return;
            if (!double.TryParse(parts[0], out var left)) return;
            if (!double.TryParse(parts[1], out var top)) return;
            Left = left;
            Top = top;
            _pinned = true;
            _lastLeft = left;
        }
        catch
        {
            // A corrupt position file must not stop the strip from starting.
        }
    }

    private void SavePosition()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(StateFile, $"{Left};{Top}");
        }
        catch
        {
            // Read-only profile: the strip just starts centred next time.
        }
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item(Strings.MenuResetPosition, () =>
        {
            _pinned = false;
            _lastLeft = double.NaN;
            Place();
            try { System.IO.File.Delete(StateFile); } catch { /* first run */ }
        }));
        menu.Items.Add(new Separator());

        var autostart = new MenuItem { Header = Strings.MenuAutostart, IsCheckable = true, IsChecked = AutostartEnabled() };
        autostart.Click += (_, _) => SetAutostart(autostart.IsChecked);
        menu.Items.Add(autostart);

        // A checkbox is the conventional affordance for a toggle; naming the
        // state in the header as well was redundant and looked busy.
        var sound = new MenuItem { Header = Strings.MenuSound, IsCheckable = true, IsChecked = _soundEnabled };
        sound.Click += (_, _) =>
        {
            _soundEnabled = sound.IsChecked;
            SaveSound();
        };
        menu.Items.Add(sound);

        // Managed mode has no update items at all: the plugin that started this
        // process keeps the binary current, and offering a second update path
        // would leave two copies with different versions.
        if (!_managed && UpdatesEnabled)
        {
            var checkAuto = new MenuItem { Header = Strings.MenuCheckOnStart, IsCheckable = true, IsChecked = _updateCheckEnabled };
            checkAuto.Click += (_, _) =>
            {
                _updateCheckEnabled = checkAuto.IsChecked;
                SaveUpdateCheck();
            };
            menu.Items.Add(checkAuto);

            _checkItem = new MenuItem { Header = Strings.MenuCheck };
            _checkItem.Click += async (_, _) =>
            {
                // A pending update turns the item into the install action, so the
                // user does not have to wait through another network round trip.
                if (_pendingUpdate is not null)
                {
                    await DownloadAndLaunchAsync(_pendingUpdate, silent: false);
                    return;
                }
                await CheckForUpdatesAsync(manual: true);
            };
            menu.Items.Add(_checkItem);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Strings.MenuQuit, () =>
        {
            SavePosition();
            Application.Current.Shutdown();
        }));
        return menu;
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "DshLights";

    private static bool AutostartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string;
        }
        catch
        {
            return false;
        }
    }

    private static void SetAutostart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe)) key.SetValue(RunName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunName, false);
            }
        }
        catch
        {
            // HKCU is writable in practice; a locked-down profile simply skips it.
        }
    }

    // ------------------------------------------------------------- appearance
    private SolidColorBrush Solid(string hex)
    {
        if (_brushes.TryGetValue(hex, out var cached)) return cached;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        _brushes[hex] = brush;
        return brush;
    }


    private static string StateColor(string state) => state switch
    {
        "waiting" => "#FFFFB020",
        "running" => "#FFE6E9EE",
        "error" => "#FFFF453A",
        "done" => "#FF32D74B",
        _ => "#FF6B7280",
    };

    /// <summary>
    /// The same colour blended most of the way into the capsule, for a light whose
    /// session has already been opened. Dim rather than a different hue: the state is
    /// still readable, it just stops asking for attention.
    /// </summary>
    private static string Recede(string color)
    {
        var value = color.TrimStart('#');
        if (value.Length != 8) return color;

        var alpha = Convert.ToByte(value[..2], 16);
        var red = Convert.ToByte(value.Substring(2, 2), 16);
        var green = Convert.ToByte(value.Substring(4, 2), 16);
        var blue = Convert.ToByte(value.Substring(6, 2), 16);

        // The capsule is #14161B; 35% of the colour is enough to still tell green from
        // grey, and little enough that a seen light no longer competes.
        const double keep = 0.35;
        byte Mix(byte channel, byte floor) => (byte)Math.Clamp(channel * keep + floor * (1 - keep), 0, 255);

        return $"#FF{Mix(red, 0x14):X2}{Mix(green, 0x16):X2}{Mix(blue, 0x1B):X2}";
    }
    private static string Key(SessionInfo session) => $"{session.State}:{session.Since}";

    private bool IsAcked(SessionInfo session) =>
        _acked.TryGetValue(session.Id, out var key) && key == Key(session);

    /// <summary>A row the human already opened leaves after a short grace period.</summary>
    private static bool IsAckExpired(SessionInfo session) =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - session.Since > AckHideMs;

    private static FrameworkElement MakeDot(double size, SolidColorBrush brush)
    {
        return new Ellipse
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = brush,
        };
    }

    /// <summary>
    /// Claude Code's own mark: a green tile with a white twelve-spoke star, as its
    /// terminal tab shows it. claude.exe still carries the older orange star, so
    /// this is drawn rather than extracted, and drawn as vectors so it stays sharp
    /// at twenty pixels.
    /// </summary>
    private FrameworkElement MakeClaudeCodeMark(double size, bool acked)
    {
        var grid = new Grid();
        for (var spoke = 0; spoke < 12; spoke++)
        {
            // Each spoke sits in its own rotating frame and only fills the outer
            // half, so twelve of them radiate from the centre instead of piling up
            // into a blob there.
            var frame = new Grid
            {
                Width = size,
                Height = size,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(spoke * 30),
            };
            frame.Children.Add(new Border
            {
                Width = size * 0.08,
                Height = size * 0.29,
                Margin = new Thickness(0, size * 0.155, 0, 0),
                CornerRadius = new CornerRadius(size * 0.045),
                Background = Solid(acked ? "#D0FFFFFF" : "#FFFFFFFF"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
            });
            grid.Children.Add(frame);
        }

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.28),
            Background = Solid(acked ? "#B300D070" : "#FF00D070"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = grid,
        };
    }
    private FrameworkElement MakeSpinner(double size, string color)
    {
        var radius = (size - 2) / 2;
        var center = size / 2;
        var figure = new PathFigure { StartPoint = new Point(center, center - radius) };
        figure.Segments.Add(new ArcSegment(
            new Point(center - radius, center),
            new Size(radius, radius),
            0,
            true,
            SweepDirection.Clockwise,
            true));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);

        var path = new Path
        {
            Data = geometry,
            Width = size,
            Height = size,
            Stroke = Solid(color),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };

        var rotate = new RotateTransform(0);
        path.RenderTransform = rotate;
        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        });
        return path;
    }

    private string Truncate(string text) =>
        text.Length > TitleChars ? text[..(TitleChars - 1)] + "…" : text;

    /// <summary>Sessions in display order: hand-made position first, then arrival order.</summary>
    /// <summary>Every Session the strip knows about, whichever agent produced it.</summary>
    private IEnumerable<SessionInfo> AllSessions()
    {
        foreach (var session in _hostSessions.Values) yield return Asking(session);
        foreach (var session in _localSessions.Values) yield return Asking(session);
    }

    /// <summary>
    /// Turns a Session amber while a hook says the CLI is blocked on the human. A
    /// permission prompt never reaches the transcript, so this is the only evidence
    /// that the CLI is blocked rather than busy. The ask expires on its own, and any
    /// transcript progress after it retires it: a stale amber light is worse than none.
    /// </summary>
    private SessionInfo Asking(SessionInfo session)
    {
        if (!_asks.TryGetValue(session.Id, out var askedAt)) return session;

        var answered = session.Since > new DateTimeOffset(askedAt, TimeSpan.Zero).ToUnixTimeMilliseconds();
        if (answered || DateTime.UtcNow - askedAt > AskLifetime)
        {
            _asks.Remove(session.Id);
            return session;
        }

        if (session.State == "waiting") return session;
        return new SessionInfo
        {
            Id = session.Id,
            Title = session.Title,
            State = "waiting",
            Agent = session.Agent,
            Since = session.Since,
            Cwd = session.Cwd,
            WindowTitle = session.WindowTitle,
            FirstSeen = session.FirstSeen,
        };
    }

    /// <summary>
    /// A tiny terminal prompt pinned to the corner of a CLI agent's icon. It says
    /// "this one runs in a console", which is the whole difference between Claude
    /// Code and the Claude desktop app at a glance.
    /// </summary>
    private UIElement MakeConsoleBadge(double size)
    {
        var chevron = new Path
        {
            Data = Geometry.Parse("M0,0 L0.55,0.5 L0,1"),
            Stroke = Solid("#FFFFFFFF"),
            StrokeThickness = 1.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = size * 0.42,
            Height = size * 0.52,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        return new Border
        {
            Width = size,
            Height = size,
            Background = Solid("#F212141A"),
            BorderBrush = Solid("#CCFFFFFF"),
            BorderThickness = new Thickness(0.9),
            CornerRadius = new CornerRadius(size * 0.3),
            Child = chevron,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -1.5, -1.5),
            IsHitTestVisible = false,
        };
    }

    private List<SessionInfo> OrderedSessions() => AllSessions()
        .Where(session => !(IsAcked(session) && IsAckExpired(session)))
        // Arrival order only: a lane that flips running -> done must stay put,
        // otherwise the row under the pointer changes while you aim at it.
        .OrderBy(session => IsAcked(session) ? 1 : 0)
        .ThenBy(session => session.FirstSeen)
        .ToList();

    private void Rebuild()
    {
        Lights.Children.Clear();
        RailHost.Children.Clear();
        _reveal.Clear();
        _rows.Clear();

        var ordered = OrderedSessions();

        var shown = 0;
        foreach (var session in ordered)
        {
            if (shown >= MaxLights) break;
            shown++;

            var acked = IsAcked(session);
            // A seen light recedes. It used to be painted one fixed pale grey whatever
            // the session was doing, which made two greys mean different things and made
            // "already read" the brightest of them - backwards.
            var glyphColor = acked ? Recede(StateColor(session.State)) : StateColor(session.State);

            // Three columns: identity, title, light. The title column takes the
            // slack, which is what pins the light to the right edge - a horizontal
            // StackPanel stops laying out where its content ends, and the light
            // then travelled left whenever a title was short.
            var panel = new Grid
            {
                Height = RowHeight,
                // No vertical margin: the hover wash has to reach the separator,
                // and a margin would leave a band of capsule colour above and below it.
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Tag = session,
                // Null background is not hit-testable: the whole row would only
                // react on the exact glyphs and the dot.
                Background = Brushes.Transparent,
            };
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _rows.Add(panel);

            // Same size as the collapsed rail: the light must not grow when the
            // panel opens.
            var mark = session.State == "running"
                ? MakeSpinner(DotSize - 4, glyphColor)
                : MakeDot(DotSize - 3, Solid(glyphColor));

            var title = string.IsNullOrWhiteSpace(session.Title)
                ? (session.Id.Length > 8 ? "…" + session.Id[^6..] : session.Id)
                : session.Title;

            // Identity is carried by the agent's own icon, never by colour:
            // colour belongs to the state.
            var icon = AgentIcon.For(session.Agent);
            {
                // Claude Code got a new mark in v2: a green tile with a white star,
                // which is what its terminal tab shows. The orange star inside
                // claude.exe is the old one, so that mark is drawn rather than read.
                FrameworkElement chip;
                if (session.Agent == "claude")
                {
                    // The green mark is itself the CLI's identity now; the little
                    // console corner badge only made a 17 DIP tile look busy.
                    var green = MakeClaudeCodeMark(DotSize, acked);
                    green.Margin = new Thickness(3, 0, 0, 0);
                    chip = green;
                }
                else
                {
                    var box = new Grid { Width = DotSize, Height = DotSize, Margin = new Thickness(3, 0, 0, 0) };
                    if (icon is not null)
                    {
                        // Codex ships a detailed dark mark that turns to grey mush at
                        // seventeen pixels. Its tray icon is the same brand drawn by hand
                        // for this size range, so that one is used on a white tile and
                        // left alone - masking it would throw away its anti-aliasing.
                        if (session.Agent == "codex")
                        {
                            box.Children.Add(new Border
                            {
                                CornerRadius = new CornerRadius(DotSize * 0.28),
                                Background = Solid(acked ? "#D9FFFFFF" : "#FFFFFFFF"),
                            });

                            var glyph = new Image
                            {
                                Margin = new Thickness(DotSize * 0.1),
                                Source = icon,
                                Stretch = Stretch.Uniform,
                                Opacity = acked ? 0.6 : 1.0,
                            };
                            RenderOptions.SetBitmapScalingMode(glyph, BitmapScalingMode.HighQuality);
                            box.Children.Add(glyph);
                        }
                        else if (session.Agent == "mimo" && AgentIcon.Inverted(session.Agent) is { } light)
                        {
                            // Its own icon, inverted: the black tile with pale marks
                            // becomes a white tile with dark marks, corners and spacing
                            // intact.
                            var lightMark = new Image
                            {
                                // No inset: the icon already fills its own square, and
                                // an inset here would make this mark smaller than the
                                // tiles the other agents are drawn on.
                                Margin = new Thickness(0),
                                Source = light,
                                Stretch = Stretch.Uniform,
                                Opacity = acked ? 0.6 : 1.0,
                            };
                            RenderOptions.SetBitmapScalingMode(lightMark, BitmapScalingMode.HighQuality);
                            box.Children.Add(lightMark);
                        }
                        else
                        {
                            box.Children.Add(new Image
                            {
                                Margin = new Thickness(1.5),
                                Source = icon,
                                Stretch = Stretch.Uniform,
                                Opacity = acked ? 0.55 : 0.95,
                            });
                        }
                    }
                    else
                    {
                        // No icon to read (agent not installed, or the lookup was
                        // refused): a letter still says which agent this is.
                        box.Children.Add(new TextBlock
                        {
                            Text = session.Agent.Length > 0 ? session.Agent[..1].ToUpperInvariant() : "?",
                            FontSize = DotSize * 0.7,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Solid(acked ? "#FF8B94A3" : "#FFC9D1DC"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        });
                    }
                    chip = box;
                }

                Grid.SetColumn(chip, 0);
                panel.Children.Add(chip);
                _reveal.Add(chip);
                chip.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
            }

            // Width is computed rather than stretched: a StackPanel gives its
            // children exactly what they ask for, and the light has to land on the
            // right edge however long the title is.
            var label = new TextBlock
            {
                Text = Truncate(title),
                FontSize = FontMain,
                FontWeight = FontWeights.Normal,
                Foreground = Solid(acked ? "#FFB4BCC8" : "#FFD8DEE9"),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Left,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(IconGap, 0, LabelGap, 0),
                // Chinese glyphs sit low in their line box, measured half a pixel
                // below the icon's centre, and the eye reads that as misaligned.
                RenderTransform = new TranslateTransform(0, -1),
            };
            TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(label, TextRenderingMode.Grayscale);
            Grid.SetColumn(label, 1);
            panel.Children.Add(label);
            _reveal.Add(label);
            label.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;

            Grid.SetColumn(mark, 2);
            panel.Children.Add(mark);
            panel.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                if (panel.Tag is not SessionInfo target) return;
                _clicks++;
                LogFocus($"click #{_clicks} id={target.Id} state={target.State}");
                _pending = target.Id;
                _acked[target.Id] = Key(target);
                _signature = "";
                if (target.Agent == "dsh")
                {
                    FocusDsh();
                    LogFocus($"trace {_focusTrace}");
                }
                else
                {
                    var outcome = SessionOpener.Open(target.Id, target.WindowTitle, target.Title, target.Cwd);
                    Log.Write($"click {target.Id}: {outcome}");
                }
            };

            Lights.Children.Add(panel);
            // A hairline between rows: at this size alternating tints read as a
            // selected row rather than a list, and lines survive any row count.
            if (shown < ordered.Count && shown < MaxLights)
            {
                Lights.Children.Add(new Rectangle
                {
                    Height = 1,
                    Fill = Solid("#1FFFFFFF"),
                    Margin = new Thickness(DotSize + 12, 0, 0, 0),
                });
            }

            // The collapsed view: same lights, nothing else.
            var railDot = session.State == "running"
                ? MakeSpinner(DotSize - 4, glyphColor)
                : MakeDot(DotSize - 3, Solid(glyphColor));
            // Same box as the open row, so the capsule does not change height on hover.
            var railCell = new Grid
            {
                Height = RowHeight,
                // Same width and right edge as the panel's light column, so the
                // light lands on the same pixel in both views.
                Width = DotSize - 3,
                HorizontalAlignment = HorizontalAlignment.Right,
                // The open view puts a one DIP hairline between rows; the rail has
                // to account for the same pitch or the lights shift when the panel
                // opens. The last cell gets no tail, so both views end level.
                Margin = new Thickness(0, 0, 0, shown < ordered.Count && shown < MaxLights ? 1 : 0),
            };
            railCell.Children.Add(railDot);
            RailHost.Children.Add(railCell);

            if (session.State == "waiting")
            {
                mark.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(420))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                });
            }
        }

        // "idle" is a Session state, so it may only appear once the Host has
        // spoken. With no snapshot ever received the honest label is "no data".
        var everConnected = _lastPush != DateTime.MinValue;
        Hint.Text = everConnected ? Strings.Idle : Strings.NoHost;
        Hint.ToolTip = everConnected ? null : Strings.NoHostTip;
        Hint.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        // The brand must never change width on its own: a heartbeat-driven dot
        // made the whole capsule pulse every few seconds.

        ApplyOpacity();
        Place();
    }

    /// <summary>
    /// Resting state is deliberately a little see-through so the strip does not
    /// compete with whatever is underneath; pointing at it makes it solid. A
    /// dead Host still dims hard, because that state must read as "no data".
    /// </summary>
    private SettingsWindow? _settings;

    /// <summary>A second settings window would let two copies of the same edit race.</summary>
    private void OpenSettings()
    {
        if (_settings is not null)
        {
            _settings.Activate();
            return;
        }

        _settings = new SettingsWindow();
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
    }
    /// <summary>
    /// Keeps the amber state in step with window titles that announce a prompt.
    ///
    /// This covers what no hook covers yet: Codex stops for an approval without
    /// writing anything to its transcript and, in this version, without firing its
    /// PermissionRequest hook, but its terminal title does say "Action Required".
    /// The entry is refreshed every tick while the title says so, and dropped when it
    /// stops - that way the light cannot outlive the prompt.
    /// </summary>
    private void SyncWindowAsks()
    {
        List<string> waiting;
        try { waiting = WaitingWindows.Names().ToList(); }
        catch { return; }

        // Several finished sessions can share a directory name, and the window belongs
        // to the newest one: only that one is allowed to turn amber.
        var newest = _localSessions.Values
            .Where(session => session.Agent == "codex")
            .GroupBy(session => NameOf(session), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(session => session.Since).First().Id)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var session in _localSessions.Values)
        {
            if (session.Agent != "codex") continue;

            var name = NameOf(session);
            var matches = waiting.Any(window =>
                window.Equals(name, StringComparison.OrdinalIgnoreCase)
                || window.Contains(name, StringComparison.OrdinalIgnoreCase)
                || name.Contains(window, StringComparison.OrdinalIgnoreCase));

            // A terminal tab can outlive the agent inside it and keep announcing
            // "Action Required" with nothing behind it, so the session itself has to be
            // recent for its window title to be believed.
            var stale = session.Since > 0
                        && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - session.Since
                           > AskLifetime.TotalMilliseconds;

            if (matches && !stale && newest.Contains(session.Id))
            {
                var fresh = !_asks.ContainsKey(session.Id);
                _asks[session.Id] = DateTime.UtcNow;
                _windowAsks.Add(session.Id);
                if (fresh) _signature = "";
            }
            else if (_windowAsks.Remove(session.Id))
            {
                if (_asks.Remove(session.Id)) _signature = "";
            }
        }
    }

    /// <summary>The name a Codex window would carry for this session: its directory.</summary>
    private static string NameOf(SessionInfo session) =>
        session.Cwd.Length > 0
            ? System.IO.Path.GetFileName(session.Cwd.TrimEnd('\\'))
            : session.Title;
    private void ApplyOpacity()
    {
        // Sessions can come from the Host or from a local source; either way there
        // is something to look at, so the strip takes the resting tone instead of
        // the dimmed "no data" one.
        var connected = (_lastPush != DateTime.MinValue
                         && (DateTime.UtcNow - _lastPush).TotalSeconds < 6)
                        || _localSessions.Count > 0;
        // Resting translucency is what let text behind the capsule show through as
        // a ladder of dashes. 0.90 keeps it unobtrusive without ghosting.
        var target = !connected ? 0.75 : _hovered ? 1.0 : 0.90;
        if (Math.Abs(target - _opacityTarget) < 0.001) return;
        _opacityTarget = target;
        Shell.BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(140)));
    }

    /// <summary>
    /// Collects Sessions from agents that keep their own records. A poll is a
    /// complete picture, not a delta, so the local set is rebuilt every time -
    /// that is what makes a closed agent's lights disappear without bookkeeping.
    /// </summary>
    /// <summary>
    /// Paints the row under the pointer. Polled rather than driven by MouseEnter:
    /// rows are rebuilt whenever a Session changes, and a row that appears under a
    /// stationary pointer never gets an enter event.
    /// </summary>
    private void RefreshRowHover()
    {
        // Position-based, not IsMouseOver: a layered, click-through window does not
        // reliably deliver enter/leave to children, but the cursor position is
        // always readable.
        var pointer = Mouse.GetPosition(Lights);
        var inside = _expanded
                     && pointer.X >= 0 && pointer.X <= Lights.ActualWidth
                     && pointer.Y >= 0 && pointer.Y <= Lights.ActualHeight;

        foreach (var row in _rows)
        {
            var hovered = false;
            if (inside)
            {
                var top = row.TranslatePoint(new Point(0, 0), Lights).Y;
                hovered = pointer.Y >= top && pointer.Y <= top + row.ActualHeight;
            }
            var wanted = hovered ? Solid("#1FFFFFFF") : Brushes.Transparent;
            if (!ReferenceEquals(row.Background, wanted)) row.Background = wanted;
        }
    }

    private void PollSources()
    {
        if (_sources.Length == 0) return;

        var collected = new Dictionary<string, SessionInfo>();
        foreach (var source in _sources)
        {
            IEnumerable<AgentSession> found;
            try
            {
                found = source.Poll();
            }
            catch
            {
                // One unreadable agent must not hide the others.
                continue;
            }

            foreach (var session in found)
            {
                var firstSeen = _localSessions.TryGetValue(session.Id, out var known)
                    ? known.FirstSeen
                    : ++_nextSeen;
                collected[session.Id] = new SessionInfo
                {
                    Id = session.Id,
                    Title = session.Title,
                    State = session.State,
                    Agent = session.Agent,
                    Since = session.Since,
                    Cwd = session.Cwd,
                    WindowTitle = session.WindowTitle,
                    FirstSeen = firstSeen,
                };
            }
        }

        _localSessions.Clear();
        foreach (var pair in collected) _localSessions[pair.Key] = pair.Value;
    }

    private void Tick()
    {
        // A quiet Host is not the same as quiet Sessions: once pushes stop the
        // last snapshot goes stale, and stale green lights read as "still
        // running". Drop them so the strip tells the truth.
        if (_hostSessions.Count > 0
            && _lastPush != DateTime.MinValue
            && (DateTime.UtcNow - _lastPush).TotalSeconds > 30)
        {
            _hostSessions.Clear();
            _acked.Clear();
            _signature = "";
        }

        PollSources();
        SyncWindowAsks();
        RefreshRowHover();

        var signature = string.Join("|", AllSessions()
            .OrderBy(session => session.Id, StringComparer.Ordinal)
            // Since is deliberately left out: it changes on every update and nothing
            // draws it. Including it rebuilt the rows continuously, and each rebuild
            // started the running spinner's animation from zero - which looks exactly
            // like a spinner that is not spinning.
            .Select(session => $"{session.Id}:{session.State}:{session.Title}"));
        ApplyOpacity();
        if (signature == _signature) return;
        _signature = signature;
        Rebuild();
    }

    /// <summary>
    /// Opens the panel the titles live in. The capsule is right-aligned inside a
    /// window that is always wide, so growing its width slides the panel out to
    /// the left instead of moving the lights off the screen edge.
    /// </summary>
    private void Expand()
    {
        _collapseTimer?.Stop();
        if (_expanded) return;
        _expanded = true;
        PanelHost.Visibility = Visibility.Visible;
        RailHost.Visibility = Visibility.Collapsed;
        foreach (var element in _reveal) element.Visibility = Visibility.Visible;
        // The hint only speaks when there is nothing to show.
        Hint.Visibility = Lights.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SlideShell(ExpandedWidth);
    }

    /// <summary>Collapses shortly after the pointer leaves, so a short overshoot is free.</summary>
    private void ScheduleCollapse()
    {
        _collapseTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _collapseTimer.Stop();
        _collapseTimer.Tick -= OnCollapseTick;
        _collapseTimer.Tick += OnCollapseTick;
        _collapseTimer.Start();
    }

    /// <summary>True when the pointer is physically on the visible capsule.</summary>
    private bool CursorOverCapsule()
    {
        try
        {
            if (!GetCursorPos(out var cursor)) return false;

            var origin = Shell.PointToScreen(new Point(0, 0));
            var corner = Shell.PointToScreen(new Point(Shell.ActualWidth, Shell.ActualHeight));
            return cursor.X >= origin.X && cursor.X <= corner.X
                && cursor.Y >= origin.Y && cursor.Y <= corner.Y;
        }
        catch
        {
            return false;
        }
    }
    private void OnCollapseTick(object? sender, EventArgs e)
    {
        _collapseTimer?.Stop();

        // IsMouseOver goes false for a moment whenever the rows are rebuilt, and a click
        // rebuilds them; the pointer's real position decides instead. A strip that folds
        // itself up under the cursor reads as the click having closed it.
        if (IsMouseOver || CursorOverCapsule()) return;
        _expanded = false;
        PanelHost.Visibility = Visibility.Collapsed;
        RailHost.Visibility = Visibility.Visible;
        Hint.Visibility = Visibility.Collapsed;
        SlideShell(RailWidth);
    }

    private void SlideShell(double width)
    {
        var animation = new DoubleAnimation(width, Slide)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        // FillBehavior.Stop clears the animation, so commit the value as it ends.
        animation.Completed += (_, _) =>
        {
            Shell.Width = width;
            if (!_expanded)
            {
                PanelHost.Visibility = Visibility.Collapsed;
                RailHost.Visibility = Visibility.Visible;
                Hint.Visibility = Visibility.Collapsed;
            }
        };
        Shell.BeginAnimation(WidthProperty, animation);
    }

    private void Place()
    {
        // Once the human positioned the strip, centering must never move it again
        // (state changes re-enter here on every rebuild).
        if (_pinned)
        {
            ClampToScreen();
            return;
        }

        UpdateLayout();
        var area = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : ExpandedWidth;

        // Anchored to the right edge and centred vertically: a rail of lights on
        // the edge of the screen is out of the way, which is the point.
        var left = Math.Round(area.Right - width - RightMargin);
        left = Math.Min(Math.Max(left, area.Left), Math.Max(area.Left, area.Right - width));

        var height = ActualHeight > 0 ? ActualHeight : 0;
        var top = Math.Round(area.Top + Math.Max(0, (area.Height - height) / 2));

        if (Math.Abs(left - Left) < 1 && Math.Abs(top - Top) < 1) return;
        Left = left;
        Top = top;
    }

    /// <summary>Keep a hand-placed strip on screen when its width changes.</summary>
    private void ClampToScreen()
    {
        var area = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(Left) || double.IsNaN(Top)) return;
        var left = Math.Min(Math.Max(Left, area.Left), Math.Max(area.Left, area.Right - width));
        var top = Math.Min(Math.Max(Top, area.Top), Math.Max(area.Top, area.Bottom - ActualHeight));
        if (Math.Abs(left - Left) > 0.5) Left = left;
        if (Math.Abs(top - Top) > 0.5) Top = top;
    }

    // ----------------------------------------------------------- window chrome
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out WindowRect rect);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int command);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int command);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundMem(IntPtr data, IntPtr module, uint flags);
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundFile(string file, IntPtr module, uint flags);
    private const uint SndAsync = 0x0001;
    private const uint SndMemory = 0x0004;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFilename = 0x00020000;
    private const int SwRestore = 9;
    private const uint WmSysCommand = 0x0112;
    private static readonly IntPtr ScRestore = new(0xF120);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hWnd, bool altTab);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    private static readonly IntPtr HwndTop = new(0);
    private static readonly IntPtr HwndNoTopmost = new(-2);
    private const int WsExTopmost = 0x00000008;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    private const byte VkMenu = 0x12;
    private const uint KeyEventKeyUp = 0x0002;

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private void HardenChrome()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        // ToolWindow keeps the strip out of Alt-Tab. WS_EX_NOACTIVATE is
        // deliberately NOT set: a real click on a non-activating window does not
        // grant this process foreground rights, which makes every later
        // SetForegroundWindow(dsh) a no-op. Taking focus for the click and then
        // handing it to DSH is the only path that survives the foreground lock.
        SetWindowLong(handle, GwlExStyle, style | WsExToolWindow);
        _selfHandle = handle;
    }

    /// <summary>
    /// Undoes an older build's mistake. It raised DSH with HWND_TOPMOST and
    /// never cleared the flag, which pinned the window above every other
    /// window — including this strip — until the app restarted. Runs once at
    /// startup; a window the user pinned deliberately is not our business, but
    /// DSH being topmost is the signature of that bug.
    /// </summary>
    private void UnpinDshIfTopmost()
    {
        RefreshDshHandle();
        if (_dshHwnd == IntPtr.Zero || !IsWindow(_dshHwnd)) return;

        var style = GetWindowLong(_dshHwnd, GwlExStyle);
        if ((style & WsExTopmost) == 0) return;

        var ok = SetWindowPos(_dshHwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        var error = Marshal.GetLastWin32Error();
        var after = GetWindowLong(_dshHwnd, GwlExStyle);
        LogFocus($"unpin dsh hwnd={_dshHwnd.ToInt64()} ok={ok} err={error} before=0x{style:X8} after=0x{after:X8}");
    }

    private void RefreshDshHandle()
    {
        if (_dshHwnd != IntPtr.Zero && IsWindow(_dshHwnd)) return;
        _dshHwnd = FindDshWindow();
        if (_dshHwnd != IntPtr.Zero) return;

        // Fallback: some launch layouts hide the main process from
        // GetProcessesByName, so title matching is only the primary path.
        foreach (var process in Process.GetProcessesByName("DeepSeek Harness"))
        {
            if (process.MainWindowHandle != IntPtr.Zero)
            {
                _dshHwnd = process.MainWindowHandle;
                break;
            }
        }
    }

    /// <summary>
    /// Find the DSH window by title. Process enumeration is unreliable here: the
    /// strip only sees a subset of the Desktop's helper processes, and the one
    /// that owns the window is often not in that list.
    /// </summary>
    private static IntPtr FindDshWindow()
    {
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            var length = GetWindowTextLength(handle);
            if (length <= 0) return true;
            var text = new StringBuilder(length + 1);
            GetWindowText(handle, text, text.Capacity);
            var title = text.ToString();
            if (title.EndsWith("DeepSeek Harness", StringComparison.Ordinal) && title.Contains('—'))
            {
                found = handle;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private void FocusDsh()
    {
        var handle = _dshHwnd;
        _focusTrace = $"want={handle.ToInt64()} valid={IsWindow(handle)} fg0={GetForegroundWindow().ToInt64()}";
        if (handle == IntPtr.Zero || !IsWindow(handle)) return;

        // Restoring another process's minimised window must go through the async
        // variant: the synchronous ShowWindow is unreliable across threads, and a
        // foreground set on a minimised window is what made the strip look dead.
        if (IsIconic(handle))
        {
            ShowWindowAsync(handle, SwRestore);
            if (IsIconic(handle))
            {
                PostMessage(handle, WmSysCommand, ScRestore, IntPtr.Zero);
            }
            if (IsIconic(handle))
            {
                ShowWindow(handle, SwRestore);
            }
            _focusTrace += $" restore={!IsIconic(handle)}";
        }

        // Z-order is not subject to the foreground lock, so raising the window
        // helps even when focus cannot be handed over. Raise it only within the
        // normal band: HWND_TOPMOST would pin DSH above everything, including
        // this strip, and nothing would ever clear that again.
        SetWindowPos(handle, HwndTop, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        BringWindowToTop(handle);

        if (Raised(handle))
        {
            _focusTrace += " plain=ok";
            ScheduleForegroundCheck();
            return;
        }
        _focusTrace += " plain=no";

        // A foreground grant handed out for a single input event is taken back as
        // soon as the system re-evaluates it. The durable way is to legitimately
        // become the foreground process first (this process just handled a
        // click), then hand the foreground to DSH from that position.
        var self = _selfHandle != IntPtr.Zero ? _selfHandle : new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(self, GwlExStyle);
        SetWindowLong(self, GwlExStyle, style & ~WsExNoActivate);
        try
        {
            SetForegroundWindow(self);
            _focusTrace += $" self={GetForegroundWindow() == self}";

            if (Raised(handle))
            {
                _focusTrace += " handoff=ok";
                ScheduleForegroundCheck();
                return;
            }

            keybd_event(VkMenu, 0, 0, UIntPtr.Zero);
            keybd_event(VkMenu, 0, KeyEventKeyUp, UIntPtr.Zero);
            if (Raised(handle))
            {
                _focusTrace += " alt=ok";
                ScheduleForegroundCheck();
                return;
            }

            SwitchToThisWindow(handle, true);
            _focusTrace += $" switch=no fg1={GetForegroundWindow().ToInt64()}";
            ScheduleForegroundCheck();
        }
        finally
        {
            SetWindowLong(self, GwlExStyle, style);
        }
    }

    /// <summary>Records where the foreground ended up, after the hand-off settled.</summary>
    private void ScheduleForegroundCheck()
    {
        var target = _dshHwnd;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var foreground = GetForegroundWindow();
            LogFocus($"settled fg={foreground.ToInt64()} target={target.ToInt64()}"
                + $" targetVisible={IsWindowVisible(target)} targetIconic={IsIconic(target)}"
                + $" targetRect={DescribeRect(target)} fgRect={DescribeRect(foreground)}");
        };
        timer.Start();
    }

    private static string DescribeRect(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return "none";
        return $"{rect.Left},{rect.Top},{rect.Right - rect.Left}x{rect.Bottom - rect.Top}";
    }

    private static readonly string FocusLogPath =
        System.IO.Path.Combine(AppContext.BaseDirectory, "focus.log");

    private static void LogFocus(string line)
    {
        try
        {
            System.IO.File.AppendAllText(FocusLogPath, $"{DateTime.Now:HH:mm:ss.fff} {line}\n");
        }
        catch
        {
            // Diagnostics must never break the strip.
        }
    }

    private static bool Raised(IntPtr handle)
    {
        SetForegroundWindow(handle);
        return GetForegroundWindow() == handle;
    }

    // ------------------------------------------------------------- http server
    private void ServeLoop()
    {
        var listener = _listener;
        if (listener is null) return;

        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch { return; }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using (client)
                    {
                        client.ReceiveTimeout = 500;
                        var stream = client.GetStream();
                        var request = ReadRequest(stream);
                        if (request is null) return;
                        var (method, path, body) = request.Value;

                        var response = "{}";
                        Dispatcher.Invoke(() => response = Handle(method, path, body));

                        var bytes = Encoding.UTF8.GetBytes(response);
                        var head = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/json\r\n" +
                            "Access-Control-Allow-Origin: *\r\n" +
                            "Access-Control-Allow-Headers: content-type\r\n" +
                            "Access-Control-Allow-Private-Network: true\r\n" +
                            $"Content-Length: {bytes.Length}\r\n" +
                            "Connection: close\r\n\r\n");
                        stream.Write(head);
                        stream.Write(bytes);
                        stream.Flush();
                    }
                }
                catch
                {
                    try { client.Close(); } catch { /* client already gone */ }
                }
            });
        }
    }

    private static (string Method, string Path, string Body)? ReadRequest(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var text = new StringBuilder();
        var deadline = DateTime.UtcNow.AddMilliseconds(400);

        while (DateTime.UtcNow < deadline)
        {
            if (!stream.DataAvailable)
            {
                if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                Thread.Sleep(4);
                continue;
            }
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }

        var raw = text.ToString();
        if (raw.Length == 0) return null;

        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split >= 0 ? raw[..split] : raw;
        var body = split >= 0 ? raw[(split + 4)..] : "";
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        var method = parts.Length > 0 ? parts[0] : "";
        var path = parts.Length > 1 ? parts[1].Split('?')[0] : "/";

        var length = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line[15..].Trim(), out length);
            }
        }

        while (body.Length < length && DateTime.UtcNow < deadline)
        {
            if (!stream.DataAvailable) { Thread.Sleep(4); continue; }
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            body += Encoding.UTF8.GetString(buffer, 0, read);
        }

        return (method, path, body);
    }

    private string Handle(string method, string path, string body)
    {
        if (method == "POST" && path == "/snapshot")
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
                {
                    var seen = new HashSet<string>();
                    foreach (var item in sessions.EnumerateArray())
                    {
                        var id = item.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? "" : "";
                        if (id.Length == 0) continue;
                        seen.Add(id);
                        // Keep the original arrival order: re-sorting by state
                        // made lanes jump around every time one changed state.
                        var firstSeen = _hostSessions.TryGetValue(id, out var known)
                            ? known.FirstSeen
                            : ++_nextSeen;
                        _hostSessions[id] = new SessionInfo
                        {
                            Id = id,
                            Title = item.TryGetProperty("title", out var titleElement) ? titleElement.GetString() ?? "" : "",
                            State = item.TryGetProperty("state", out var stateElement) ? stateElement.GetString() ?? "idle" : "idle",
                            Since = item.TryGetProperty("since", out var sinceElement) && sinceElement.TryGetInt64(out var since) ? since : 0,
                            FirstSeen = firstSeen,
                        };
                    }
                    foreach (var id in _hostSessions.Keys.Where(k => !seen.Contains(k)).ToList())
                    {
                        _hostSessions.Remove(id);
                    }
                    foreach (var id in _acked.Keys.Where(k => !_hostSessions.ContainsKey(k)).ToList())
                    {
                        _acked.Remove(id);
                    }

                    // Sound rides on state changes, which only the Host can see.
                    foreach (var id in seen)
                    {
                        var state = _hostSessions[id].State;
                        if (_lastStates.TryGetValue(id, out var previous) && previous != state)
                        {
                            ConsiderSound(previous, state);
                        }
                        _lastStates[id] = state;
                    }
                    foreach (var id in _lastStates.Keys.Where(k => !seen.Contains(k)).ToList())
                    {
                        _lastStates.Remove(id);
                    }
                }
                _lastPush = DateTime.UtcNow;
            }
            catch
            {
                // A malformed body must never take the server down.
            }
            return "{\"ok\":true}";
        }

        if (method == "POST" && path == "/settings")
        {
            // A second copy of this program cannot show the window - it exits at the
            // single-instance lock - so it asks this one instead.
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    var window = new SettingsWindow();
                    window.Show();
                    window.Activate();
                }
                catch (Exception error)
                {
                    Log.Write($"settings window failed: {error.Message}");
                }
            });

            return "{\"ok\":true}";
        }
        if (method == "POST" && path == "/hook")
        {
            // Claude Code fires a Notification hook on the moments the transcript
            // cannot show: a permission prompt, an elicitation dialog. The CLI's
            // own hook command posts here, and the answer is always cheap: a hook
            // that blocks would delay the thing it reports.
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;

                // Two agents, one endpoint. Claude reports a notification_type; Codex
                // reports hook_event_name, and its PermissionRequest is the same moment
                // Claude calls permission_prompt: a human answer is owed.
                var notification = root.TryGetProperty("notification_type", out var kindElement)
                    ? kindElement.GetString() ?? ""
                    : "";
                var eventName = root.TryGetProperty("hook_event_name", out var eventElement)
                    ? eventElement.GetString() ?? ""
                    : "";
                var sessionId = root.TryGetProperty("session_id", out var idElement)
                    ? idElement.GetString() ?? ""
                    : "";

                // Claude sends hook_event_name too (it is always "Notification"), so the
                // notification_type decides first and only a missing one means Codex.
                // Getting this backwards filed Claude's prompts under codex: and the
                // light never came on.
                var agent = notification.Length > 0 ? "claude" : "codex";
                var kind = notification.Length > 0 ? notification : eventName;

                if (sessionId.Length > 0)
                {
                    var key = $"{agent}:{sessionId}";
                    var owes = notification is "permission_prompt" or "elicitation_dialog"
                               || eventName == "PermissionRequest";

                    // Codex has no "answered" event; the tool running or the turn ending
                    // is what says the question is behind us.
                    var settled = notification is "elicitation_complete" or "elicitation_response"
                                  || eventName is "PostToolUse" or "Stop" or "UserPromptSubmit"
                                      or "Interrupt" or "SessionEnd";

                    // idle_prompt deliberately does nothing: Claude fires it when the
                    // session has been quiet, which includes sitting on a permission
                    // prompt waiting for the human.
                    if (owes)
                    {
                        _asks[key] = DateTime.UtcNow;
                        _signature = "";
                    }
                    else if (settled)
                    {
                        if (_asks.Remove(key)) _signature = "";
                    }

                    LogFocus($"hook {agent} {kind} {sessionId}");
                }

                LogFocus($"hook {kind} {sessionId}");
            }
            catch
            {
                // A malformed hook body must never take the server down.
            }
            return "{\"ok\":true}";
        }

        if (method == "POST" && path == "/host-ready")
        {
            _lastPush = DateTime.UtcNow;
            // Kept for diagnosis: the Host half posts capability probes here.
            if (body.Length > 0)
            {
                LogFocus($"host-ready {body[..Math.Min(body.Length, 2000)]}");
            }
            return "{\"ok\":true}";
        }

        if (method == "POST" && path == "/ack")
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var id = document.RootElement.TryGetProperty("sessionId", out var idElement) ? idElement.GetString() ?? "" : "";
                var result = document.RootElement.TryGetProperty("result", out var resultElement) ? resultElement.GetString() ?? "" : "";
                _lastAck = $"{id} {result}";
                if (result.StartsWith("failed", StringComparison.Ordinal) && id.Length > 0)
                {
                    _acked.Remove(id);
                    _signature = "";
                }
            }
            catch
            {
                // ignore malformed ack
            }
            _pending = null;
            return "{\"ok\":true}";
        }

        if (method == "GET" && path == "/pending")
        {
            var id = _pending;
            _pending = null;
            return id is null ? "{\"sessionId\":null}" : $"{{\"sessionId\":\"{id}\"}}";
        }

        if (method == "GET" && path == "/diag")
        {
            var seen = new List<object>();
            try
            {
                foreach (var process in Process.GetProcessesByName("DeepSeek Harness"))
                {
                    string title;
                    try { title = process.MainWindowTitle; } catch { title = "<err>"; }
                    seen.Add(new { pid = process.Id, hwnd = process.MainWindowHandle.ToInt64(), title });
                }
            }
            catch (Exception error)
            {
                seen.Add(new { error = error.Message });
            }
            return JsonSerializer.Serialize(new { cached = _dshHwnd.ToInt64(), processes = seen });
        }

        if (method == "GET" && path == "/focus")
        {
            // Diagnostics hook: isolates "can this process raise DSH at all" from
            // "did the click land on a light".
            FocusDsh();
            return "{\"ok\":true}";
        }

        if (method == "GET" && path == "/selftest")
        {
            // Diagnostics hook: which locations may this process actually write?
            var exeFolder = System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? ".";
            var candidates = new (string Label, string Directory)[]
            {
                ("state", StateDir),
                ("downloads", DownloadsFolder()),
                ("temp", System.IO.Path.GetTempPath()),
                ("profile", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                ("public", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "..")),
                ("exe-folder", exeFolder),
            };

            var results = new List<object>();
            foreach (var (label, directory) in candidates)
            {
                var probe = System.IO.Path.Combine(directory, $"dsh-lights-probe-{Environment.ProcessId}.txt");
                try
                {
                    System.IO.File.WriteAllText(probe, "probe");
                    System.IO.File.Delete(probe);
                    results.Add(new { label, directory, ok = true, error = "" });
                }
                catch (Exception error)
                {
                    results.Add(new { label, directory, ok = false, error = $"{error.GetType().Name}: {error.Message}" });
                }
            }

            return JsonSerializer.Serialize(new
            {
                user = Environment.UserName,
                processPath = Environment.ProcessPath,
                results,
            });
        }

        if (method == "GET" && path == "/layout")
        {
            UpdateLayout();
            var row = Lights.Children.Count > 0 && Lights.Children[0] is FrameworkElement first
                ? $"{first.ActualWidth:0.#}"
                : "none";
            string D(FrameworkElement e) => $"{e.GetType().Name}/{e.Visibility}/w{e.ActualWidth:0.#}/h{e.ActualHeight:0.#}";

            var parts = string.Join(";", new FrameworkElement[] { PanelHost, RailHost, Lights, Hint, GripBox }
                .Select(D));
            return $"{{\"panel\":\"{parts}\",\"railKids\":{RailHost.Children.Count},\"panelKids\":{Lights.Children.Count}," +
                   $"\"window\":{ActualWidth:0.#},\"shell\":{Shell.ActualWidth:0.#},\"shellWidth\":{Shell.Width:0.#}," +
                   $"\"padding\":{Shell.Padding.Left:0.#},\"panelHost\":{PanelHost.ActualWidth:0.#}," +
                   $"\"lights\":{Lights.ActualWidth:0.#},\"row\":{row},\"expanded\":{(_expanded ? "true" : "false")}," +
                   $"\"rail\":{RailWidth:0.#},\"panel\":{PanelWidth:0.#},\"dot\":{DotSize:0.#}}}";
        }
        if (method == "GET" && path == "/update")
        {
            // Diagnostics hook: run a check without clicking the menu.
            if (!UpdatesEnabled) return "{\"ok\":true,\"enabled\":false}";
            _ = CheckForUpdatesAsync(manual: false);
            return "{\"ok\":true}";
        }

        // The plugin uses this to replace a running build: asking beats killing,
        // because the strip saves its position on the way out.
        if (method == "POST" && path == "/quit")
        {
            LogFocus("quit requested over HTTP");
            SavePosition();
            _ = Dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown()));
            return "{\"ok\":true}";
        }

        if (method == "GET" && path == "/state")
        {
            var sources = _sources.Select(source => new
        {
            agent = source.Agent,
            root = source switch
            {
                ClaudeSource claude => claude.Root,
                CodexSource codex => codex.Root,
                MimoSource mimo => mimo.Root,
                _ => "",
            },
        }).ToList();

        var sessions = AllSessions().Select(session => new
            {
                id = session.Id,
                agent = session.Agent,
                title = session.Title,
                cwd = session.Cwd,
                windowTitle = session.WindowTitle,
                state = session.State,
                since = session.Since,
                muted = IsAcked(session),
            }).ToList();

            var payload = new
            {
            sources,
                pending = _pending,
                lastAck = _lastAck,
                clicks = _clicks,
                focusTrace = _focusTrace,
                version = CurrentVersion,
                // The plugin needs the pid to reap a build that will not quit.
                pid = Environment.ProcessId,
                update = _updateSummary,
                connected = _lastPush != DateTime.MinValue && (DateTime.UtcNow - _lastPush).TotalSeconds < 6,
                order = OrderedSessions().Select(session => session.Id).ToList(),
                sessions,
            };
            return JsonSerializer.Serialize(payload);
        }

        return "{\"ok\":true}";
    }
}
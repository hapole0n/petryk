using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.Rendering;
using Petryk.Speech;
using Petryk.Taskbar;
using Petryk.UI;
using Petryk.Usage;
using Placement = Petryk.Taskbar.Placement;

namespace Petryk;

/// <summary>
/// WPF application for the UI modes: the taskbar widget with its popup, tooltip and menu. Normal mode shows
/// <see cref="UsageService"/> data and listens for the wake word (<see cref="SpeechService"/>, the finger rules of
/// <see cref="FingerController"/>); --demo shows <see cref="DemoDriver"/> data, never touches the network and never opens the
/// microphone. Everything here runs on the UI thread; data events are marshalled to it. Closing a window never ends the app;
/// only Shutdown() does.
/// </summary>
public partial class App : Application
{
    private static readonly MicState DemoMic = new("Demo microphone (fake data)", true, MicProblem.None, null);

    private TaskbarHost _host = null!;
    private WidgetRenderer _renderer = null!;
    private HareAnimator _animator = null!;
    private DetailsPopup _popup = null!;
    private WidgetTooltip _tooltip = null!;
    private WidgetMenu _menu = null!;
    private DispatcherTimer _animation = null!, _hover = null!, _fingerTimer = null!;
    private UsageService? _usage;
    private SpeechService? _speech;
    private FingerController? _finger;
    private DemoDriver? _demo;
    private MicState _mic = DemoMic;
    private DateTimeOffset? _lastTrigger;
    private UsageView? _view;
    private WidgetTheme _theme;
    private PlacementFit? _fit;
    private bool _hasContent;
    private string? _refreshStatus;
    private DateTimeOffset _refreshStatusAt;
    private int _uiErrors;
    private SettingsWindow? _settings;
    private MicTestWindow? _micTest;
    private DemoCalibrationSource? _demoCalibration;

    public AppMode Mode { get; init; }

    /// <summary>--mic-file: normal mode with this WAV file played in place of the microphone (developer check).</summary>
    public string? MicFile { get; init; }

    /// <summary>Use the top-level window from the start: set after the watchdog restarted a hung child surface.</summary>
    public bool ForceTopLevel { get; init; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log.Info($"Petryk {AppInfo.Version} started ({Mode}{(ForceTopLevel ? ", top-level window" : "")}"
            + $"{(MicFile is null ? "" : ", microphone replaced by " + MicFile)})");

        var atlas = SpriteAtlas.LoadEmbedded();
        _renderer = new WidgetRenderer(atlas);
        _animator = new HareAnimator(atlas, TimeProvider.System, new Random());
        _theme = ReadTheme();
        _animation = new DispatcherTimer();
        _animation.Tick += (_, _) => Animate();
        _hover = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _hover.Tick += (_, _) => ShowTooltip();
        _fingerTimer = new DispatcherTimer();
        _fingerTimer.Tick += (_, _) => ArmFinger();

        _popup = new DetailsPopup { RefreshStatusText = () => _refreshStatus ?? "" };
        _popup.RefreshRequested += RefreshNow;
        _tooltip = new WidgetTooltip();
        _menu = new WidgetMenu { MicrophoneOn = () => _speech?.Settings.MicrophoneOn };
        _menu.RefreshNow += RefreshNow;
        _menu.OpenSettings += ShowSettings;
        _menu.MicrophoneTest += ShowMicTest;
        _menu.ToggleMicrophone += () =>
        {
            if (_speech is { } speech)
                speech.SetMicrophoneOn(!speech.Settings.MicrophoneOn);
        };
        _menu.OpenLogs += () => Shell.OpenFolder(AppPaths.LogsDir);
        _menu.Restart += () => Restart(topLevel: false);
        _menu.Exit += () => Shutdown();

        _host = new TaskbarHost(Dispatcher, new TaskbarHostOptions(ForceTopLevel));
        _host.SurfaceHung += () =>
        {
            if (!Restart(topLevel: true))
                Shutdown(); // even without a new instance: only the exit of this process unfreezes the taskbar
        };
        _host.LayoutChanged += _ => Render();
        _host.ThemeChanged += () =>
        {
            _theme = ReadTheme();
            Render();
        };
        _host.ShownChanged += shown =>
        {
            if (shown)
                Animate();
            else
                _animation.Stop();
        };
        _host.HoverChanged += OnHover;
        _host.Clicked += OnClick;
        _host.RightClicked += OnRightClick;
        _host.Resumed += () =>
        {
            _usage?.OnResumedFromSleep();
            _speech?.Restart();
        };
        _host.TimeChanged += () => _usage?.OnTimeChanged();
        _host.DisplayStateChanged += on => _speech?.SetDisplayOn(on); // the first report comes right after Start
        _host.Start();

        if (Mode == AppMode.Demo)
        {
            _demo = new DemoDriver(TimeProvider.System);
            _demo.ViewChanged += view => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => OnView(view));
            _demo.FingerChanged += on => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => SetFinger(on));
            _demo.Start();
        }
        else
        {
            var settings = AppSettings.Load(AppPaths.SettingsFile);
            var usage = _usage = UsageService.Create(settings);
            // Always render Current: with two threads composing, the events can arrive in either order.
            usage.ViewChanged += () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => OnView(usage.Current));
            usage.Start();

            SpeechService speech = null!; // the microphone reads the saved device from the service at every attempt to open
            IAudioSource source = MicFile is null
                ? new MicrophoneCapture(() => speech.Settings.MicrophoneDeviceId, TimeProvider.System)
                : new WavFileSource(MicFile);
            _speech = speech = new SpeechService(settings, source);
            _mic = speech.Mic;
            _finger = new FingerController(TimeProvider.System, () =>
            {
                var s = speech.Settings;
                return new FingerOptions(TimeSpan.FromSeconds(s.FingerHoldSeconds), TimeSpan.FromSeconds(s.FingerMaxSeconds),
                    TimeSpan.FromSeconds(s.FingerCooldownSeconds));
            });
            _finger.FingerChanged += SetFinger;
            speech.MicChanged += _ => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => OnMic(speech.Mic));
            speech.WordDetected += w => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => OnWord(w));
            speech.SpeechChanged += on => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => OnSpeech(on));
            speech.Start(); // loads the models on the thread pool: the widget never waits for them
        }

        // Set last, so a failure above still ends the app. From here on one failed render or click must not remove the
        // widget until the next logon (nothing restarts it).
        DispatcherUnhandledException += (_, e) =>
        {
            if (Log.Sample(ref _uiErrors))
                Log.Error($"UI error (error {_uiErrors})", e.Exception);
            e.Handled = true;
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _animation?.Stop();
        _hover?.Stop();
        _fingerTimer?.Stop();
        _demo?.Dispose();
        _demoCalibration?.Dispose();
        // Bounded: process exit frees the microphone and the native memory anyway, and after SurfaceHung only the exit of
        // this process unfreezes the taskbar, so a hung audio stack must not hold it (a normal stop takes about 0.2 s).
        if (_speech is { } speech && !Task.Run(speech.Dispose).Wait(TimeSpan.FromSeconds(2)))
            Log.Warn("Speech service still stopping after 2 s: exiting anyway");
        _usage?.Dispose();
        _host?.Dispose();
        Log.Info("Petryk stopped");
        base.OnExit(e);
    }

    private static WidgetTheme ReadTheme() => ThemeReader.IsTaskbarLight() ? WidgetTheme.Light : WidgetTheme.Dark;

    private void OnView(UsageView view)
    {
        _view = view;
        if (view.UpdatedAtUtc > _refreshStatusAt)
            _refreshStatus = null; // data newer than the last "Refresh now" result: that result is old news
        UpdatePopup();
        Render();
    }

    /// <summary>The popup (when open) and an open tooltip show the latest data, microphone state and last trigger.</summary>
    private void UpdatePopup()
    {
        if (_view is { } view)
            _popup.Update(view, _mic, _lastTrigger);
        if (_tooltip.IsVisible)
            ShowTooltip(); // updates the text in place
    }

    private void OnMic(MicState mic)
    {
        _mic = mic;
        UpdatePopup();
    }

    /// <summary>A wake word: FINGER and the popup's last trigger. The service has logged it.</summary>
    private void OnWord(WakeWordEvent word)
    {
        _lastTrigger = word.Utc;
        _finger?.OnWord();
        ArmFinger();
        UpdatePopup();
    }

    private void OnSpeech(bool speaking)
    {
        _finger?.OnSpeech(speaking);
        ArmFinger();
    }

    /// <summary>Advances the finger rules to now and waits for their next deadline (no timer while the hare shows its head).</summary>
    private void ArmFinger()
    {
        _fingerTimer.Stop();
        if (_finger?.Tick() is { } delay)
        {
            _fingerTimer.Interval = delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1);
            _fingerTimer.Start();
        }
    }

    /// <summary>New data, theme, layout or DPI: picks the widest mode that fits the gap, renders the content, shows a frame.</summary>
    private void Render()
    {
        if (_view is not { } view || _host.Layout is not { } layout)
            return; // no data yet, or no usable taskbar (the host keeps the widget hidden)
        var height = layout.BandBottom - layout.BandTop;
        var (full, compact) = _renderer.MeasureWidths(view, height, layout.Dpi);
        var fit = Placement.Decide(layout.GapRect.Width, full, compact);
        if (fit != _fit)
            Log.Info($"Widget mode {fit}: gap {layout.GapRect.Width} px, full {full} px, compact {compact} px");
        _fit = fit;
        // Hidden: present the compact frame anyway; the host keeps it hidden until the gap is wide enough.
        _renderer.SetContent(view, _theme, height, layout.Dpi, fit == PlacementFit.Full ? WidgetMode.Full : WidgetMode.Compact);
        _hasContent = true;
        _host.Present(_renderer.ComposeFrame(_animator.CurrentFrame));
    }

    /// <summary>Advances the hare and shows a changed frame; the timer runs only while the widget is shown.</summary>
    private void Animate()
    {
        _animation.Stop();
        var before = _animator.CurrentFrame;
        var delay = _animator.Tick();
        if (_hasContent && _animator.CurrentFrame != before)
            _host.Present(_renderer.ComposeFrame(_animator.CurrentFrame));
        if (_host.IsShown && delay is { } d)
        {
            _animation.Interval = d > TimeSpan.Zero ? d : TimeSpan.FromMilliseconds(1);
            _animation.Start();
        }
    }

    private void SetFinger(bool on)
    {
        _animator.SetFinger(on);
        Animate();
    }

    private void OnHover(bool on)
    {
        _hover.Stop();
        if (on && !_popup.IsOpen)
            _hover.Start();
        else
            _tooltip.Hide();
    }

    private void ShowTooltip()
    {
        _hover.Stop();
        if (_view is { } view && _host.WidgetScreenRect is { } r && !_popup.IsOpen && !_menu.IsOpen)
            _tooltip.ShowAt(r, UsageFormatter.Tooltip(view) + (MicStatusText.TooltipHint(_mic) is { } hint ? "\n" + hint : ""));
    }

    private void OnClick()
    {
        OnHover(false);
        if (_host.WidgetScreenRect is { } r)
            _popup.Toggle(r, _host.ForegroundBeforeClick);
    }

    private void OnRightClick()
    {
        OnHover(false);
        _popup.Close();
        if ((UiNative.CursorPos() ?? _host.WidgetScreenRect?.Location) is { } p)
            _menu.Show(p); // returns when the menu has closed (and its command has run)
    }

    private async void RefreshNow()
    {
        if (_usage is not { } usage)
        {
            SetRefreshStatus("Demo mode: nothing to refresh");
            return;
        }
        SetRefreshStatus("Refreshing…");
        try
        {
            var result = await usage.RefreshNowAsync();
            SetRefreshStatus(PopupText.RefreshResult(result, usage.OAuth.State.ManualRefreshAtUtc, DateTimeOffset.UtcNow, TimeZoneInfo.Local));
        }
        catch (Exception e)
        {
            Log.Error("Manual refresh failed", e);
            SetRefreshStatus("Refresh failed: " + e.Message);
        }
    }

    private void SetRefreshStatus(string text)
    {
        (_refreshStatus, _refreshStatusAt) = (text, DateTimeOffset.UtcNow);
        if (_view is { } view)
            _popup.Update(view, _mic, _lastTrigger); // re-renders at once when open
    }

    private void ShowSettings()
    {
        if (_settings is null)
        {
            var window = new SettingsWindow();
            window.Saved += s =>
            {
                Log.Info("Settings saved; the usage poll interval applies after a restart");
                _speech?.Apply(s); // microphone, sensitivity, speech model, debug recording: at once
            };
            window.Closed += (_, _) => _settings = null;
            (_settings = window).Show();
        }
        _settings.Activate();
    }

    private void ShowMicTest()
    {
        if (_micTest is null)
        {
            var window = new MicTestWindow((ICalibrationSource?)_speech ?? (_demoCalibration ??= new DemoCalibrationSource(DemoMic)));
            window.Closed += (_, _) => _micTest = null;
            (_micTest = window).Show();
        }
        _micTest.Activate();
    }

    /// <summary>
    /// Starts a new instance that waits for this one's mutex (<see cref="Program.RestartedFlag"/>), then exits; false when the
    /// new instance could not be started. <paramref name="topLevel"/>: the new one uses the top-level window (<see cref="Program.TopLevelFlag"/>).
    /// </summary>
    private bool Restart(bool topLevel)
    {
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Mode == AppMode.Demo)
                start.ArgumentList.Add("--demo");
            if (MicFile is not null)
            {
                start.ArgumentList.Add(Program.MicFileFlag);
                start.ArgumentList.Add(MicFile);
            }
            if (topLevel)
                start.ArgumentList.Add(Program.TopLevelFlag);
            start.ArgumentList.Add(Program.RestartedFlag);
            Process.Start(start)?.Dispose();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            Log.Error("Restart failed: could not start a new instance", e);
            return false;
        }
        Log.Info(topLevel ? "Restarting with the top-level window" : "Restarting");
        Shutdown();
        return true;
    }
}

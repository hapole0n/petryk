#pragma warning disable WPF0001 // ThemeMode (Fluent) is still marked experimental; it gives the native Windows 11 controls.
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Shapes;
using System.Windows.Threading;
using ClaudePetryk.Audio;
using ClaudePetryk.Speech;

namespace ClaudePetryk.UI;

/// <summary>
/// Microphone test and calibration: device and state, input level with peak hold, voice activity, the
/// sensitivity slider (saved at once), recent KWS candidates and events, and the live partial text, which is only ever shown
/// here, never logged or saved. Calibration runs while the window is open. The source's events come on any thread and are
/// coalesced into at most 15 UI updates per second.
/// </summary>
public partial class MicTestWindow : Window
{
    private const string AccessHint =
        "Turn on “Microphone access” and “Let desktop apps access your microphone” there. ClaudePetryk never changes these settings itself.";

    private readonly ICalibrationSource _source;
    private readonly ObservableCollection<CalibrationRow> _rows = [];
    private readonly CalibrationFeed _feed = new(TimeZoneInfo.Local);
    private readonly UiThrottle _throttle = new(TimeSpan.FromSeconds(1.0 / 15));
    private readonly PeakHold _peak = new(TimeSpan.FromSeconds(1.5));
    private readonly DispatcherTimer _frame;
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly Lock _gate = new();
    // Handed over from the source's threads under _gate, taken by Render.
    private readonly List<WakeWordEvent> _words = [];
    private SpeechTelemetry? _telemetry;
    private MicState? _mic;
    private int _sensitivity;
    private bool? _speechShown;
    private bool _listening, _closed;

    public MicTestWindow(ICalibrationSource source)
    {
        _source = source;
        ThemeMode = ThemeMode.System;
        InitializeComponent();
        RowsList.ItemsSource = _rows;
        _frame = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _frame.Tick += (_, _) =>
        {
            _frame.Stop();
            _throttle.Ran(Now); // before Render takes the state: whatever arrives from here on schedules the next update
            if (!_closed)
                Render();
        };

        _sensitivity = Math.Clamp(source.Sensitivity, KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);
        SensitivitySlider.Value = _sensitivity;
        SensitivityText.Text = KwsThreshold.Describe(_sensitivity);
        SensitivitySlider.ValueChanged += (_, e) => OnSensitivity((int)Math.Round(e.NewValue));
        ShowMic(source.Mic);

        Loaded += (_, _) =>
        {
            source.Telemetry += OnTelemetry;
            source.WordDetected += OnWord;
            source.MicChanged += OnMic;
            OnMic(source.Mic); // in case it changed before the subscription
            source.BeginCalibration();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _frame.Stop();
            source.Telemetry -= OnTelemetry;
            source.WordDetected -= OnWord;
            source.MicChanged -= OnMic;
            source.EndCalibration();
        };
    }

    private TimeSpan Now => Stopwatch.GetElapsedTime(_start);

    private void OnTelemetry(SpeechTelemetry t)
    {
        lock (_gate)
            _telemetry = t;
        Schedule();
    }

    private void OnWord(WakeWordEvent e)
    {
        lock (_gate)
        {
            if (_words.Count == CalibrationFeed.MaxRows)
                _words.RemoveAt(0); // bounded even while the UI thread is stuck
            _words.Add(e);
        }
        Schedule();
    }

    private void OnMic(MicState state)
    {
        lock (_gate)
            _mic = state;
        Schedule();
    }

    private void Schedule()
    {
        if (_throttle.Request(Now) is { } delay)
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                _frame.Interval = delay;
                _frame.Start();
            });
    }

    private void Render()
    {
        SpeechTelemetry? telemetry;
        MicState? mic;
        WakeWordEvent[] words = [];
        lock (_gate)
        {
            (telemetry, mic, _telemetry, _mic) = (_telemetry, _mic, null, null);
            if (_words.Count > 0)
            {
                words = [.. _words];
                _words.Clear();
            }
        }
        if (mic is not null)
            ShowMic(mic);
        if (telemetry is not null && _listening) // a late update must not repaint the meter under a problem
            ShowTelemetry(telemetry); // candidates before events: a word is a candidate first
        foreach (var w in words)
            _feed.AddEvent(_rows, w);
        EventsText.Text = $"Events this session: {_feed.Events}";
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowMic(MicState mic)
    {
        var text = MicStatusText.Mic(mic);
        var problem = mic.Problem != MicProblem.None;
        DeviceText.Text = text;
        DeviceText.Visibility = problem ? Visibility.Collapsed : Visibility.Visible;
        ProblemText.Text = text;
        ProblemHint.Text = mic.Problem == MicProblem.AccessDenied ? AccessHint : "";
        ProblemHint.Visibility = ProblemHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ProblemBar.Visibility = problem ? Visibility.Visible : Visibility.Collapsed;
        _listening = !problem && mic.Listening;
        if (!_listening)
            ShowNoAudio();
    }

    private void ShowTelemetry(SpeechTelemetry t)
    {
        var width = Meter.ActualWidth;
        LevelFill.Width = LevelMeter.Fraction(t.LevelDbfs) * width;
        var peak = _peak.Update(t.PeakDbfs, Now);
        PeakMark.Visibility = peak >= LevelMeter.MinDb ? Visibility.Visible : Visibility.Collapsed;
        PeakMark.Margin = new Thickness(Math.Clamp(LevelMeter.Fraction(peak) * width - 1, 0, Math.Max(0, width - 2)), 0, 0, 0);
        LevelText.Text = LevelMeter.Text(t.LevelDbfs);
        ShowSpeech(t.Speech);
        PartialText.Text = t.LivePartialText ?? "";
        _feed.AddCandidates(_rows, t.RecentCandidates, KwsThreshold.For(_sensitivity));
    }

    private void ShowNoAudio()
    {
        LevelFill.Width = 0;
        PeakMark.Visibility = Visibility.Collapsed;
        LevelText.Text = "—";
        ShowSpeech(null);
        PartialText.Text = "—";
    }

    private void ShowSpeech(bool? speech)
    {
        if (speech == _speechShown)
            return;
        _speechShown = speech;
        VadText.Text = speech switch { true => "Speech", false => "Silence", null => "No audio" };
        VadDot.SetResourceReference(Shape.FillProperty, speech == true ? "SystemFillColorSuccessBrush" : "ControlStrongFillColorDisabledBrush");
    }

    private void OnSensitivity(int sensitivity)
    {
        if (sensitivity == _sensitivity)
            return;
        _sensitivity = sensitivity;
        SensitivityText.Text = KwsThreshold.Describe(sensitivity);
        _source.SetSensitivity(sensitivity);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

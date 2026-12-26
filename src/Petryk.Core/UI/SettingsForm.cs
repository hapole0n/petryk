using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.Speech;

namespace Petryk.UI;

/// <summary>One entry of a settings combo box: what it shows and the value it saves.</summary>
public sealed record Choice(string Label, string? Value);

/// <summary>
/// The settings the window edits, copied out of <see cref="AppSettings"/> and back with range checks (user input). The debug
/// recording is not here: it is an explicit settings.json option only, and a save keeps its value.
/// </summary>
public sealed class SettingsForm
{
    public const string UkrainianModel = "vosk-model-small-uk-v3-nano-beam10", RussianModel = "vosk-model-small-ru-0.22";

    /// <summary>1..10, see <see cref="KwsThreshold"/>.</summary>
    public int KwsSensitivity { get; set; } = 5;
    public IReadOnlyList<Choice> Microphones { get; private init; } = [];
    public Choice? Microphone { get; set; }
    public IReadOnlyList<Choice> SpeechModels { get; private init; } = [];
    public Choice? SpeechModel { get; set; }
    public double FingerHoldSeconds { get; set; }
    public double FingerMaxSeconds { get; set; }
    public double FingerCooldownSeconds { get; set; }
    public int UsagePollSeconds { get; set; }

    private int? _openedSensitivity; // what From read: the Microphone test's slider may have saved a newer value since

    /// <summary><paramref name="devices"/>: the active capture devices (<see cref="CaptureDevices.ListActive"/>).</summary>
    public static SettingsForm From(AppSettings s, IReadOnlyList<CaptureDevice> devices)
    {
        var saved = string.IsNullOrWhiteSpace(s.MicrophoneDeviceId) ? null : s.MicrophoneDeviceId;
        var microphones = MicrophoneChoices(devices, saved);
        var current = devices.FirstOrDefault(d => Matches(d, saved)) is { } device ? device.StableId ?? device.Id : saved; // an old Id selects its device
        var models = SpeechModelChoices(s.VoskModel);
        return new SettingsForm
        {
            KwsSensitivity = s.KwsSensitivity,
            Microphones = microphones,
            Microphone = microphones.First(c => c.Value == current),
            SpeechModels = models,
            SpeechModel = models.FirstOrDefault(c => c.Value == s.VoskModel) ?? models[0],
            FingerHoldSeconds = s.FingerHoldSeconds,
            FingerMaxSeconds = s.FingerMaxSeconds,
            FingerCooldownSeconds = s.FingerCooldownSeconds,
            UsagePollSeconds = s.UsagePollSeconds,
            _openedSensitivity = s.KwsSensitivity,
        };
    }

    /// <summary>Writes the form into <paramref name="s"/>, clamped; NaN or infinity keeps the old value. Other settings stay, and
    /// so does the sensitivity unless it was changed here.</summary>
    public void ApplyTo(AppSettings s)
    {
        if (KwsSensitivity != _openedSensitivity)
            s.KwsSensitivity = Math.Clamp(KwsSensitivity, KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);
        if (Microphone is not null)
            s.MicrophoneDeviceId = Microphone.Value;
        if (SpeechModel?.Value is { } model)
            s.VoskModel = model;
        s.FingerHoldSeconds = Clamp(FingerHoldSeconds, 0.5, 30, s.FingerHoldSeconds);
        s.FingerMaxSeconds = Clamp(FingerMaxSeconds, 5, 600, s.FingerMaxSeconds);
        s.FingerCooldownSeconds = Clamp(FingerCooldownSeconds, 0, 30, s.FingerCooldownSeconds);
        s.UsagePollSeconds = Math.Clamp(UsagePollSeconds, 60, 3600); // never more often than once a minute
    }

    /// <summary>
    /// "Automatic — built-in microphone (name or not found)" (saves null), then the active devices by name, the Windows
    /// default marked; each saves its StableId, else its Id. A saved device that is not active now stays as a choice, so a
    /// save does not drop it.
    /// </summary>
    public static IReadOnlyList<Choice> MicrophoneChoices(IReadOnlyList<CaptureDevice> devices, string? savedId)
    {
        var choices = new List<Choice> { new($"Automatic — built-in microphone ({CaptureDevices.PickBuiltIn(devices)?.Name ?? "not found"})", null) };
        choices.AddRange(devices.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new Choice(d.IsDefault ? d.Name + " (default)" : d.Name, d.StableId ?? d.Id)));
        if (savedId is not null && !devices.Any(d => Matches(d, savedId)))
            choices.Add(new Choice("Previously chosen device (not connected now)", savedId));
        return choices;
    }

    /// <summary>Ukrainian (default), Russian or none; a hand-edited model name stays as one more choice.</summary>
    public static IReadOnlyList<Choice> SpeechModelChoices(string? saved)
    {
        List<Choice> choices =
        [
            new("Ukrainian (default)", UkrainianModel), new("Russian", RussianModel),
            new("None: English and Polish only, less memory", SpeechModelPaths.NoVosk),
        ];
        if (!string.IsNullOrWhiteSpace(saved) && saved is not (UkrainianModel or RussianModel or SpeechModelPaths.NoVosk))
            choices.Add(new Choice(saved, saved));
        return choices;
    }

    private static bool Matches(CaptureDevice d, string? id) => id is not null && (d.StableId == id || d.Id == id);

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

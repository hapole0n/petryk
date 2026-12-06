using ClaudePetryk.Audio;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.UI;

/// <summary>One entry of a settings combo box: what it shows and the value it saves.</summary>
public sealed record Choice(string Label, string? Value);

/// <summary>The settings the window edits, copied out of <see cref="AppSettings"/> and back with range checks (user input).</summary>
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
    public bool DebugSaveLastTrigger { get; set; }

    /// <summary><paramref name="devices"/>: the active capture devices (<see cref="CaptureDevices.ListActive"/>).</summary>
    public static SettingsForm From(AppSettings s, IReadOnlyList<CaptureDevice> devices)
    {
        var saved = string.IsNullOrWhiteSpace(s.MicrophoneDeviceId) ? null : s.MicrophoneDeviceId;
        var microphones = MicrophoneChoices(devices, saved);
        var current = devices.FirstOrDefault(d => Matches(d, saved)) is { } device ? device.StableId ?? device.Id : saved; // an old Id selects its device
        var models = SpeechModelChoices(s.VoskModel);
        return new SettingsForm
        {
            KwsSensitivity = SensitivityLevel(s.KwsSensitivity),
            Microphones = microphones,
            Microphone = microphones.First(c => c.Value == current),
            SpeechModels = models,
            SpeechModel = models.FirstOrDefault(c => c.Value == s.VoskModel) ?? models[0],
            FingerHoldSeconds = s.FingerHoldSeconds,
            FingerMaxSeconds = s.FingerMaxSeconds,
            FingerCooldownSeconds = s.FingerCooldownSeconds,
            UsagePollSeconds = s.UsagePollSeconds,
            DebugSaveLastTrigger = s.DebugSaveLastTrigger,
        };
    }

    /// <summary>Writes the form into <paramref name="s"/>, clamped; NaN or infinity keeps the old value. Other settings stay.</summary>
    public void ApplyTo(AppSettings s)
    {
        s.KwsSensitivity = Math.Clamp(KwsSensitivity, KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);
        if (Microphone is not null)
            s.MicrophoneDeviceId = Microphone.Value;
        if (SpeechModel?.Value is { } model)
            s.VoskModel = model;
        s.FingerHoldSeconds = Clamp(FingerHoldSeconds, 0.5, 30, s.FingerHoldSeconds);
        s.FingerMaxSeconds = Clamp(FingerMaxSeconds, 5, 600, s.FingerMaxSeconds);
        s.FingerCooldownSeconds = Clamp(FingerCooldownSeconds, 0, 30, s.FingerCooldownSeconds);
        s.UsagePollSeconds = Math.Clamp(UsagePollSeconds, 60, 3600); // never more often than once a minute
        s.DebugSaveLastTrigger = DebugSaveLastTrigger;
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

    /// <summary>Ukrainian (default) and Russian; a hand-edited model name stays as a third choice.</summary>
    public static IReadOnlyList<Choice> SpeechModelChoices(string? saved)
    {
        List<Choice> choices = [new("Ukrainian (default)", UkrainianModel), new("Russian", RussianModel)];
        if (!string.IsNullOrWhiteSpace(saved) && saved is not (UkrainianModel or RussianModel))
            choices.Add(new Choice(saved, saved));
        return choices;
    }

    /// <summary>
    /// The 1..10 level of a stored sensitivity: 1 and above is a level, below 1 the old 0..1 fraction (round(1 + 9 v)); clamped.
    /// A double, so it reads AppSettings.KwsSensitivity both as the old double and as the int it becomes in phase 4b.
    /// </summary>
    public static int SensitivityLevel(double stored) => Math.Clamp(
        double.IsNaN(stored) ? 5 : (int)Math.Round(stored >= 1 ? stored : 1 + 9 * Math.Max(stored, 0)),
        KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);

    private static bool Matches(CaptureDevice d, string? id) => id is not null && (d.StableId == id || d.Id == id);

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

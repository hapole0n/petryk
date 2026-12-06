using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.UI;

/// <summary>The settings the window edits, copied out of <see cref="AppSettings"/> and back with range checks (user input).</summary>
public sealed class SettingsForm
{
    public int KwsSensitivity { get; set; }
    public double FingerHoldSeconds { get; set; }
    public double FingerMaxSeconds { get; set; }
    public double FingerCooldownSeconds { get; set; }
    public int UsagePollSeconds { get; set; }
    public bool DebugSaveLastTrigger { get; set; }

    public static SettingsForm From(AppSettings s) => new()
    {
        KwsSensitivity = s.KwsSensitivity,
        FingerHoldSeconds = s.FingerHoldSeconds,
        FingerMaxSeconds = s.FingerMaxSeconds,
        FingerCooldownSeconds = s.FingerCooldownSeconds,
        UsagePollSeconds = s.UsagePollSeconds,
        DebugSaveLastTrigger = s.DebugSaveLastTrigger,
    };

    /// <summary>Writes the form into <paramref name="s"/>, clamped; NaN or infinity keeps the old value. Other settings stay.</summary>
    public void ApplyTo(AppSettings s)
    {
        s.KwsSensitivity = Math.Clamp(KwsSensitivity, 1, 10);
        s.FingerHoldSeconds = Clamp(FingerHoldSeconds, 0.5, 30, s.FingerHoldSeconds);
        s.FingerMaxSeconds = Clamp(FingerMaxSeconds, 5, 600, s.FingerMaxSeconds);
        s.FingerCooldownSeconds = Clamp(FingerCooldownSeconds, 0, 30, s.FingerCooldownSeconds);
        s.UsagePollSeconds = Math.Clamp(UsagePollSeconds, 60, 3600); // never more often than once a minute
        s.DebugSaveLastTrigger = DebugSaveLastTrigger;
    }

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

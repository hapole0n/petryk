using Petryk.Audio;

namespace Petryk.UI;

/// <summary>Microphone status for the details popup, the tooltip and the microphone test window.</summary>
public static class MicStatusText
{
    /// <summary>Where Windows keeps the switch, with no-break spaces: it wraps as a whole.</summary>
    private const string SettingsPath = "Settings\u00A0›\u00A0Privacy\u00A0&\u00A0security\u00A0›\u00A0Microphone";

    /// <summary>The popup's two lines: <see cref="Mic"/>, then "Last “Petryk”: 14:03:22" in local time, or "never".</summary>
    public static string Line(MicState state, DateTimeOffset? lastTriggerUtc) =>
        Mic(state) + "\n" + PopupText.LastTrigger(lastTriggerUtc, DateTimeOffset.UtcNow, TimeZoneInfo.Local);

    /// <summary>"Microphone: Microphone Array (Realtek(R) Audio), listening", or what is wrong and what to do about it.</summary>
    public static string Mic(MicState state)
    {
        var device = string.IsNullOrWhiteSpace(state.DeviceName) ? null : state.DeviceName;
        string On(string text) => device is null ? text : $"{device},\u00A0{text}"; // a wrapped line starts with the status, not a lone word
        return "Microphone: " + state.Problem switch
        {
            MicProblem.None when state.Listening => On("listening"),
            MicProblem.None => On("starting…"),
            MicProblem.PausedDisplayOff => On("paused while the display is off"),
            MicProblem.SwitchedOff => "switched off in the menu",
            MicProblem.AccessDenied => "access is off in Windows " + SettingsPath,
            MicProblem.NotFound => "built-in microphone not found, choose one in Settings",
            MicProblem.DeviceLost => device is null ? "device lost, reconnecting" : $"{device} lost,\u00A0reconnecting",
            MicProblem.ModelsMissing => "speech models missing, reinstall Petryk",
            _ => "error, " + (string.IsNullOrWhiteSpace(state.Detail) ? "see the logs" : state.Detail),
        };
    }

    /// <summary>One short line for the widget tooltip, only when something is wrong; null while listening, starting or paused.</summary>
    public static string? TooltipHint(MicState state) => state.Problem switch
    {
        MicProblem.None or MicProblem.PausedDisplayOff => null,
        MicProblem.SwitchedOff => "Microphone switched off in the menu",
        MicProblem.AccessDenied => "Microphone blocked in Windows privacy settings",
        MicProblem.NotFound => "Built-in microphone not found, choose one in Settings",
        MicProblem.DeviceLost => "Microphone lost, reconnecting",
        MicProblem.ModelsMissing => "Speech models missing, reinstall Petryk",
        _ => "Microphone error, see the logs",
    };
}

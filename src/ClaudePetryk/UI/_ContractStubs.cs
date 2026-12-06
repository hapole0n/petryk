// Phase 4b contract stubs: the types below belong to the audio and speech builders and are missing in the ui branch.
// Defined as the shared contract writes them, so the UI compiles on its own. The integrator deletes this file.

namespace ClaudePetryk.Audio
{
    public sealed record CaptureDevice(string Id, string? StableId, string Name, int Score, bool IsDefault);

    public static class CaptureDevices
    {
        public static IReadOnlyList<CaptureDevice> ListActive() => [];

        /// <summary>Max score >= 50; ties: smaller Id (the real one prefers MICROPHONE_ARRAY first). Never the default device as a fallback.</summary>
        public static CaptureDevice? PickBuiltIn(IReadOnlyList<CaptureDevice> devices) =>
            devices.Where(d => d.Score >= 50).OrderByDescending(d => d.Score).ThenBy(d => d.Id, StringComparer.Ordinal).FirstOrDefault();
    }

    public enum MicProblem { None, NotFound, AccessDenied, DeviceLost, ModelsMissing, PausedDisplayOff, Error }

    public sealed record MicState(string? DeviceName, bool Listening, MicProblem Problem, string? Detail);
}

namespace ClaudePetryk.Speech
{
    public sealed record WakeWordEvent(DateTimeOffset Utc, string Source, string Keyword, double? Confidence);

    public sealed record KwsCandidate(DateTimeOffset Utc, string Keyword, double HighestThresholdFired);

    public sealed record SpeechTelemetry(double LevelDbfs, double PeakDbfs, bool Speech, IReadOnlyList<KwsCandidate> RecentCandidates,
        string? LivePartialText);
}

namespace ClaudePetryk.Infrastructure
{
    // The speech builder adds VoskModel to AppSettings itself (and makes KwsSensitivity an int 1..10).
    public sealed partial class AppSettings
    {
        public string VoskModel { get; set; } = "vosk-model-small-uk-v3-nano-beam10";
    }
}

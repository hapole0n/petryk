using System.Diagnostics;
using System.Globalization;
using ClaudePetryk.Infrastructure;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace ClaudePetryk.Audio;

/// <summary>
/// --dev-mic [seconds] [--release-test]: lists the active capture endpoints with their scores, opens the chosen one through
/// <see cref="MicrophoneCapture"/> and prints the 16 kHz level once per second. Never stores audio. --release-test releases
/// the endpoint at 5 s and takes it again at 10 s, and checks read-only that this process's capture session on the endpoint
/// goes from Active to not active and back (the WASAPI session state, which the microphone indicator follows). It also
/// prints LastUsedTimeStart / LastUsedTimeStop from the privacy store, which this Windows build no longer updates.
/// </summary>
internal static class DevMic
{
    public static int Run(string[] args, TextWriter o)
    {
        var (seconds, releaseTest) = (20, false);
        foreach (var a in args)
        {
            if (a == "--release-test")
                releaseTest = true;
            else if (int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s is >= 1 and <= 3600)
                seconds = s;
            else
            {
                o.WriteLine("Usage: ClaudePetryk.exe --dev-mic [seconds 1..3600, default 20] [--release-test]");
                return 2;
            }
        }
        if (releaseTest)
            seconds = Math.Max(seconds, 14);

        var preferred = AppSettings.Load(AppPaths.SettingsFile).MicrophoneDeviceId;
        var devices = CaptureDevices.ListActive();
        o.WriteLine($"Active capture endpoints: {devices.Count}");
        foreach (var d in devices.OrderByDescending(d => d.Score))
        {
            var t = d.Traits!;
            o.WriteLine($"  score {d.Score,4}  {d.Name}{(d.IsDefault ? "  [default device]" : "")}");
            o.WriteLine($"              container {(t.ContainerId == CaptureDevices.LocalMachineContainer ? "local machine" : t.ContainerId?.ToString() ?? "-")}, "
                + $"jack {t.JackSubType?.ToString() ?? "-"}, form factor {t.FormFactor?.ToString(CultureInfo.InvariantCulture) ?? "-"}, enumerator {t.Enumerator ?? "-"}");
            o.WriteLine($"              id {d.Id}, stable id {d.StableId ?? "-"}");
        }
        var pick = CaptureDevices.Resolve(devices, preferred);
        o.WriteLine($"Saved device: {preferred ?? "none (automatic)"}; chosen: {(pick is null ? "NONE (not found)" : $"{pick.Name}, score {pick.Score}")}");

        var meter = new LevelMeter();
        var clock = Stopwatch.StartNew();
        using var mic = new MicrophoneCapture(() => preferred, TimeProvider.System);
        mic.Samples += meter.Add;
        mic.StateChanged += s => o.WriteLine(FormattableString.Invariant(
            $"[{clock.Elapsed.TotalSeconds,5:0.0}s] state {s.Problem}{(s.Listening ? ", listening" : "")}, {s.DeviceName ?? "no device"}{(s.Detail is { } x ? ": " + x : "")}"));
        mic.Start();

        var exe = Environment.ProcessPath ?? "";
        var failures = 0;
        for (var t = 1; t <= seconds; t++)
        {
            var wait = TimeSpan.FromSeconds(t) - clock.Elapsed;
            if (wait > TimeSpan.Zero)
                Thread.Sleep(wait);
            var (rms, peak, count) = meter.Take();
            o.WriteLine(FormattableString.Invariant($"t={t,3}s  level rms {Db(rms),6:0.0} dBFS  peak {Db(peak),6:0.0} dBFS  samples {count}"));
            if (t == 1)
                o.WriteLine($"Format: {mic.FormatPath ?? "(not open)"}");
            if (!releaseTest)
                continue;
            switch (t)
            {
                case 5:
                    failures += Check(o, "before the release", pick, active: true, exe);
                    o.WriteLine("Release test: SetDisplayOn(false)");
                    mic.SetDisplayOn(false);
                    break;
                case 7:
                    failures += Check(o, "released", pick, active: false, exe);
                    break;
                case 10:
                    o.WriteLine("Release test: SetDisplayOn(true)");
                    mic.SetDisplayOn(true);
                    break;
                case 12:
                    failures += Check(o, "resumed", pick, active: true, exe);
                    break;
            }
        }
        if (releaseTest)
            o.WriteLine($"Release test: {(failures == 0 ? "PASS" : "FAIL")}");
        return failures == 0 ? 0 : 1;
    }

    private static int Check(TextWriter o, string when, CaptureDevice? device, bool active, string exe)
    {
        var states = device is null ? [] : SessionStates(device.Id);
        var ok = states.Contains(nameof(AudioSessionState.AudioSessionStateActive)) == active;
        o.WriteLine($"Release test, {when}: our capture sessions [{string.Join(", ", states)}], expected {(active ? "an active one" : "no active one")}: "
            + $"{(ok ? "ok" : "WRONG")}; privacy store {Times(MicrophonePrivacy.LastUsed(exe))}");
        return ok ? 0 : 1;
    }

    /// <summary>States of this process's audio sessions on the endpoint (a read-only enumeration; opens no stream).</summary>
    private static List<string> SessionStates(string deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(deviceId);
        using var sessions = device.AudioSessionManager.Sessions;
        var pid = (uint)Environment.ProcessId;
        var states = new List<string>();
        for (var i = 0; i < sessions.Count; i++)
        {
            using var session = sessions[i];
            if (session.GetProcessID == pid)
                states.Add(session.State.ToString());
        }
        return states;
    }

    private static string Times((long Start, long Stop) t) =>
        t is (0, 0) ? "has no entry for this exe" : $"LastUsedTimeStart {Time(t.Start)}, LastUsedTimeStop {Time(t.Stop)}";

    private static string Time(long fileTime) =>
        fileTime <= 0 ? "0" : DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static double Db(double amplitude) => amplitude > 0 ? 20 * Math.Log10(amplitude) : double.NegativeInfinity;

    /// <summary>RMS and peak of everything since the last <see cref="Take"/>. <see cref="Add"/> runs on the capture thread.</summary>
    private sealed class LevelMeter
    {
        private readonly Lock _gate = new();
        private double _sumSquares;
        private float _peak;
        private int _count;

        public void Add(ReadOnlySpan<float> samples)
        {
            double sum = 0;
            var peak = 0f;
            foreach (var s in samples)
            {
                sum += s * s;
                peak = Math.Max(peak, Math.Abs(s));
            }
            lock (_gate)
                (_sumSquares, _peak, _count) = (_sumSquares + sum, Math.Max(_peak, peak), _count + samples.Length);
        }

        public (double Rms, double Peak, int Count) Take()
        {
            lock (_gate)
            {
                var result = (_count > 0 ? Math.Sqrt(_sumSquares / _count) : 0, (double)_peak, _count);
                (_sumSquares, _peak, _count) = (0, 0, 0);
                return result;
            }
        }
    }
}

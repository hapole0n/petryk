using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ClaudePetryk.Infrastructure;
using NAudio.CoreAudioApi;

namespace ClaudePetryk.Audio;

/// <summary>An active capture endpoint. <see cref="Score"/>: the built-in microphone heuristic (docs/recon/audio.md).</summary>
public sealed record CaptureDevice(string Id, string? StableId, string Name, int Score, bool IsDefault)
{
    /// <summary>The properties <see cref="Score"/> came from (for diagnostics and the tie-break).</summary>
    internal EndpointTraits? Traits { get; init; }

    /// <summary>KSNODETYPE_MICROPHONE_ARRAY or PROCESSING_MICROPHONE_ARRAY: the first tie-break of <see cref="CaptureDevices.PickBuiltIn"/>.</summary>
    internal bool IsMicrophoneArray => Traits?.JackSubType is { } j && (j == CaptureDevices.MicrophoneArray || j == CaptureDevices.ProcessingMicrophoneArray);
}

/// <summary>The endpoint properties the heuristic reads; null = the property is missing.</summary>
public sealed record EndpointTraits(string Name, Guid? ContainerId, Guid? JackSubType, uint? FormFactor, string? Enumerator);

/// <summary>Finds the laptop's built-in microphone among the capture endpoints. Never picks the default device by itself.</summary>
public static partial class CaptureDevices
{
    public const int BuiltInThreshold = 50;

    /// <summary>PKEY_Device_ContainerId of devices built into the PC.</summary>
    internal static readonly Guid LocalMachineContainer = new("00000000-0000-0000-ffff-ffffffffffff");

    // KSNODETYPE_* (ksmedia.h)
    internal static readonly Guid Microphone = new("DFF21BE1-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid MicrophoneArray = new("DFF21BE5-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid ProcessingMicrophoneArray = new("DFF21BE6-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid Handset = new("DFF21DE1-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid Headset = new("DFF21DE2-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid AnalogConnector = new("DFF21FE1-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid LineConnector = new("DFF21FE3-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid LegacyAudioConnector = new("DFF21FE4-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid Synthesizer = new("DFF220F3-F70F-11D0-B917-00A0C9223196");
    internal static readonly Guid AudioLoopback = new("8F42C0B2-91CE-4BCF-9CCD-0E599037AB35");

    private static readonly PropertyKey ContainerIdKey = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    private static readonly PropertyKey EnumeratorNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);
    /// <summary>PKEY_AudioEndpoint_StableId (Windows 11 24H2): survives driver reinstalls; opaque, compared as is.</summary>
    private static readonly PropertyKey StableIdKey = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 12);

    /// <summary>The scale of docs/recon/audio.md ("Эвристика выбора встроенного микрофона"), same as Get-BuiltInScore.</summary>
    public static int Score(EndpointTraits t)
    {
        var local = t.ContainerId == LocalMachineContainer;
        var s = local ? 40 : 0;
        if (t.JackSubType is { } jack)
        {
            if (jack == MicrophoneArray || jack == ProcessingMicrophoneArray)
                s += 30;
            else if (jack == Headset || jack == Handset || jack == AnalogConnector || jack == LineConnector
                     || jack == LegacyAudioConnector || jack == AudioLoopback || jack == Synthesizer)
                s -= 40;
        }
        s += t.FormFactor switch { null => 0, 4 => 20, 5 or 6 => -50, _ => -40 }; // 4 Microphone, 5 Headset, 6 Handset
        s += t.Enumerator?.ToUpperInvariant() switch
        {
            "HDAUDIO" or "INTELAUDIO" => 15, // also Bluetooth through Intel SST offload: a weak plus only
            "ROOT" or "SWD" => -60, // virtual drivers (Iriun, VB-Cable, ...) sit in the local container too
            { } e when e.StartsWith("BTH", StringComparison.Ordinal) => -60,
            "USB" when !local => -20, // an internal USB webcam microphone is in the local container
            _ => 0,
        };
        if (BuiltInName().IsMatch(t.Name))
            s += 10; // weak hint: names are localized
        if (VirtualName().IsMatch(t.Name))
            s -= 30;
        return s;
    }

    /// <summary>Highest score of at least <see cref="BuiltInThreshold"/>; ties: a microphone array, then the smaller Id. Null when none qualifies.</summary>
    public static CaptureDevice? PickBuiltIn(IReadOnlyList<CaptureDevice> devices) =>
        devices.Where(d => d.Score >= BuiltInThreshold)
            .OrderByDescending(d => d.Score)
            .ThenByDescending(d => d.IsMicrophoneArray)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>
    /// The saved device (<paramref name="preferredId"/> is its StableId or Id) when it is among <paramref name="active"/>, else
    /// <see cref="PickBuiltIn"/>, else null (problem NotFound). Never falls back to the default device.
    /// </summary>
    public static CaptureDevice? Resolve(IReadOnlyList<CaptureDevice> active, string? preferredId) =>
        (preferredId is { Length: > 0 }
            ? active.FirstOrDefault(d => d.StableId == preferredId) ?? active.FirstOrDefault(d => d.Id == preferredId)
            : null)
        ?? PickBuiltIn(active);

    /// <summary>Every ACTIVE capture endpoint with its score; endpoints that cannot be read are skipped.</summary>
    public static IReadOnlyList<CaptureDevice> ListActive()
    {
        using var enumerator = new MMDeviceEnumerator();
        return ListActive(enumerator);
    }

    internal static List<CaptureDevice> ListActive(MMDeviceEnumerator enumerator)
    {
        string? defaultId = null;
        if (enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var defaultDevice))
            using (defaultDevice)
                defaultId = defaultDevice.ID;
        var list = new List<CaptureDevice>();
        using var collection = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        foreach (var device in collection)
        {
            using (device)
            {
                try
                {
                    var p = device.Properties;
                    var t = new EndpointTraits(
                        TryGet(p, PropertyKeys.PKEY_Device_FriendlyName) as string ?? "",
                        TryGet(p, ContainerIdKey) as Guid?,
                        Guid.TryParse(TryGet(p, PropertyKeys.PKEY_AudioEndpoint_JackSubType) as string, out var jack) ? jack : null,
                        TryGet(p, PropertyKeys.PKEY_AudioEndpoint_FormFactor) as uint?,
                        TryGet(p, EnumeratorNameKey) as string);
                    var id = device.ID;
                    list.Add(new CaptureDevice(id, TryGet(p, StableIdKey) as string, t.Name, Score(t), id == defaultId) { Traits = t });
                }
                catch (COMException e)
                {
                    Log.Warn($"Capture endpoint skipped: {e.Message}"); // removed while we enumerate
                }
            }
        }
        return list;
    }

    private static object? TryGet(PropertyStore store, PropertyKey key)
    {
        try
        {
            return store.TryGetValue<object>(key, out var value) ? value : null;
        }
        catch (Exception e) when (e is NotImplementedException or NotSupportedException or COMException)
        {
            return null; // a variant type NAudio does not project
        }
    }

    [GeneratedRegex("Microphone Array|Internal|Integrated|Built-?in|Digital Mic|wewn|Tablica mikrofon", RegexOptions.IgnoreCase)]
    private static partial Regex BuiltInName();

    [GeneratedRegex("Stereo Mix|Loopback|Virtual|CABLE|VoiceMeeter|Broadcast|Steam|Iriun|Camo|DroidCam|Krisp|OBS|Teams|Remote", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualName();
}

using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Petryk.Infrastructure;

namespace Petryk.Audio;

/// <summary>Reads the capture endpoints and their properties from Windows; <see cref="CaptureDevices"/> gives them a score.</summary>
public static class CaptureDeviceList
{
    private static readonly PropertyKey ContainerIdKey = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    private static readonly PropertyKey EnumeratorNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);
    /// <summary>PKEY_AudioEndpoint_StableId (Windows 11 24H2): survives driver reinstalls; opaque, compared as is.</summary>
    private static readonly PropertyKey StableIdKey = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 12);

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
                    list.Add(new CaptureDevice(id, TryGet(p, StableIdKey) as string, t.Name, CaptureDevices.Score(t), id == defaultId) { Traits = t });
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
}

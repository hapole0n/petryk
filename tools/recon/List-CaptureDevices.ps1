<#
.SYNOPSIS
  Lists every audio capture endpoint (all states) with the MMDevice properties needed to pick the
  built-in laptop microphone, and the Windows microphone privacy consent values.

.DESCRIPTION
  Read-only by design: property stores are opened with STGM_READ, no audio stream is created
  (nothing is captured or recorded), IAudioEndpointVolume is only queried, and the registry is
  only read. Core Audio COM interop via Add-Type; Windows PowerShell 5.1, no extra modules.

.PARAMETER AllProps
  Also print every property of each endpoint's property store (raw dump).

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\recon\List-CaptureDevices.ps1 -AllProps
#>
[CmdletBinding()]
param([switch]$AllProps)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace CpRecon
{
    [StructLayout(LayoutKind.Sequential)]
    public struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
        public override string ToString() { return "{" + fmtid + "}," + pid; }
    }

    // Only the leading vtable slots that are used are declared.
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, IntPtr pv);
    }

    // Setters are declared only to keep the vtable order; they are never called.
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float db, IntPtr ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, IntPtr ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, IntPtr ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, IntPtr ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
        [PreserveSig] int SetMute(int mute, IntPtr ctx);
        [PreserveSig] int GetMute(out int mute);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCoClass { }

    public class Endpoint
    {
        public string Id;
        public uint State;
        public List<KeyValuePair<string, string>> Props = new List<KeyValuePair<string, string>>();
        public string Format;     // decoded PKEY_AudioEngine_DeviceFormat (shared-mode mix format)
        public string OemFormat;  // decoded PKEY_AudioEngine_OEMFormat
        public string Muted;      // active endpoints only
        public string VolumePct;

        public string Get(string key)
        {
            foreach (var p in Props) if (string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) return p.Value;
            return null;
        }
    }

    public static class Audio
    {
        const string DeviceFormatKey = "{f19f064d-082c-4e27-bc73-6882a1bb8e4c},0";
        const string OemFormatKey = "{e4870e26-3cc5-4cd2-ba46-ca0a9a70ed04},3";

        [DllImport("ole32.dll")] static extern int PropVariantClear(IntPtr pv);
        [DllImport("propsys.dll")] static extern int PropVariantToStringAlloc(IntPtr pv, out IntPtr psz);

        static IMMDeviceEnumerator NewEnumerator() { return (IMMDeviceEnumerator)new MMDeviceEnumeratorCoClass(); }

        public static string DefaultCaptureId(int role)
        {
            IMMDevice d;
            if (NewEnumerator().GetDefaultAudioEndpoint(1 /*eCapture*/, role, out d) != 0 || d == null) return null; // E_NOTFOUND: no device
            string id;
            return d.GetId(out id) == 0 ? id : null;
        }

        public static List<Endpoint> ListCapture()
        {
            IMMDeviceCollection col;
            Marshal.ThrowExceptionForHR(NewEnumerator().EnumAudioEndpoints(1 /*eCapture*/, 0xF /*DEVICE_STATEMASK_ALL*/, out col));
            uint n;
            Marshal.ThrowExceptionForHR(col.GetCount(out n));
            var list = new List<Endpoint>();
            for (uint i = 0; i < n; i++)
            {
                IMMDevice d;
                Marshal.ThrowExceptionForHR(col.Item(i, out d));
                var e = new Endpoint();
                d.GetId(out e.Id);
                d.GetState(out e.State);
                IPropertyStore ps;
                if (d.OpenPropertyStore(0 /*STGM_READ*/, out ps) == 0 && ps != null)
                {
                    uint c;
                    if (ps.GetCount(out c) != 0) c = 0;
                    for (uint k = 0; k < c; k++)
                    {
                        PROPERTYKEY key;
                        if (ps.GetAt(k, out key) != 0) continue;
                        byte[] blob;
                        string name = key.ToString();
                        e.Props.Add(new KeyValuePair<string, string>(name, ReadValue(ps, key, out blob)));
                        if (blob != null && name == DeviceFormatKey) e.Format = DescribeWaveFormat(blob);
                        if (blob != null && name == OemFormatKey) e.OemFormat = DescribeWaveFormat(blob);
                    }
                }
                if (e.State == 1) ReadVolume(d, e);
                list.Add(e);
            }
            return list;
        }

        static string ReadValue(IPropertyStore ps, PROPERTYKEY key, out byte[] blob)
        {
            blob = null;
            IntPtr pv = Marshal.AllocCoTaskMem(32); // PROPVARIANT: 24 bytes on x64, 16 on x86
            try
            {
                for (int i = 0; i < 32; i++) Marshal.WriteByte(pv, i, 0);
                int hr = ps.GetValue(ref key, pv);
                if (hr != 0) return "<GetValue hr=0x" + hr.ToString("X8") + ">";
                try
                {
                    ushort vt = (ushort)Marshal.ReadInt16(pv);
                    if (vt == 0) return "<empty>";
                    if (vt == 0x41) // VT_BLOB { ULONG cbSize; BYTE* pBlobData; }
                    {
                        int size = Marshal.ReadInt32(pv, 8);
                        IntPtr data = Marshal.ReadIntPtr(pv, 8 + IntPtr.Size);
                        blob = new byte[size];
                        if (size > 0) Marshal.Copy(data, blob, 0, size);
                        return "blob[" + size + "] " + BitConverter.ToString(blob).Replace("-", "");
                    }
                    IntPtr psz;
                    if (PropVariantToStringAlloc(pv, out psz) == 0)
                    {
                        string s = Marshal.PtrToStringUni(psz);
                        Marshal.FreeCoTaskMem(psz);
                        return s;
                    }
                    return "<vt=0x" + vt.ToString("X") + ">";
                }
                finally { PropVariantClear(pv); }
            }
            finally { Marshal.FreeCoTaskMem(pv); }
        }

        // WAVEFORMATEX / WAVEFORMATEXTENSIBLE -> "48000 Hz, 2 ch, 32 bit IEEE_FLOAT ..."
        public static string DescribeWaveFormat(byte[] b)
        {
            if (b.Length < 16) return "<short WAVEFORMATEX>";
            int tag = BitConverter.ToUInt16(b, 0), ch = BitConverter.ToUInt16(b, 2), bits = BitConverter.ToUInt16(b, 14);
            uint rate = BitConverter.ToUInt32(b, 4);
            string fmt = tag == 1 ? "PCM" : tag == 3 ? "IEEE_FLOAT" : "tag 0x" + tag.ToString("X4");
            if (tag == 0xFFFE && b.Length >= 40)
            {
                var sub = new byte[16];
                Array.Copy(b, 24, sub, 0, 16);
                var g = new Guid(sub);
                fmt = g == new Guid("00000001-0000-0010-8000-00aa00389b71") ? "PCM"
                    : g == new Guid("00000003-0000-0010-8000-00aa00389b71") ? "IEEE_FLOAT" : g.ToString();
                fmt += " (EXTENSIBLE, valid " + BitConverter.ToUInt16(b, 18) + " bit, mask 0x" + BitConverter.ToUInt32(b, 20).ToString("X") + ")";
            }
            return rate + " Hz, " + ch + " ch, " + bits + " bit " + fmt;
        }

        static void ReadVolume(IMMDevice d, Endpoint e)
        {
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            object o;
            if (d.Activate(ref iid, 0x17 /*CLSCTX_ALL*/, IntPtr.Zero, out o) != 0 || o == null) return;
            var v = (IAudioEndpointVolume)o;
            int m; float s;
            if (v.GetMute(out m) == 0) e.Muted = (m != 0).ToString();
            if (v.GetMasterVolumeLevelScalar(out s) == 0) e.VolumePct = Math.Round(s * 100).ToString();
            Marshal.ReleaseComObject(v);
        }
    }
}
'@

# Property keys verified against Windows SDK 10.0.26100 headers (mmdeviceapi.h, functiondiscoverykeys_devpkey.h).
$K = @{
    DeviceDesc     = '{a45c254e-df1c-4efd-8020-67d146a850e0},2'
    FriendlyName   = '{a45c254e-df1c-4efd-8020-67d146a850e0},14'
    EnumeratorName = '{a45c254e-df1c-4efd-8020-67d146a850e0},24'
    InterfaceName  = '{026e516e-b814-414b-83cd-856d6fef4822},2'
    ContainerId    = '{8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c},2'
    FormFactor     = '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},0'
    JackSubType    = '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},8'
    StableId       = '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},12'
}
$KeyNames = @{
    '{a45c254e-df1c-4efd-8020-67d146a850e0},2'   = 'PKEY_Device_DeviceDesc'
    '{a45c254e-df1c-4efd-8020-67d146a850e0},3'   = 'PKEY_Device_HardwareIds'
    '{a45c254e-df1c-4efd-8020-67d146a850e0},13'  = 'PKEY_Device_Manufacturer'
    '{a45c254e-df1c-4efd-8020-67d146a850e0},14'  = 'PKEY_Device_FriendlyName'
    '{a45c254e-df1c-4efd-8020-67d146a850e0},15'  = 'PKEY_Device_LocationInfo'
    '{a45c254e-df1c-4efd-8020-67d146a850e0},24'  = 'PKEY_Device_EnumeratorName'
    '{026e516e-b814-414b-83cd-856d6fef4822},2'   = 'PKEY_DeviceInterface_FriendlyName'
    '{8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c},2'   = 'PKEY_Device_ContainerId'
    '{78c34fc8-104a-4aca-9ea4-524d52996e57},256' = 'PKEY_Device_InstanceId'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},0'   = 'PKEY_AudioEndpoint_FormFactor'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},1'   = 'PKEY_AudioEndpoint_ControlPanelPageProvider'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},2'   = 'PKEY_AudioEndpoint_Association'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},3'   = 'PKEY_AudioEndpoint_PhysicalSpeakers'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},4'   = 'PKEY_AudioEndpoint_GUID'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5'   = 'PKEY_AudioEndpoint_Disable_SysFx'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},6'   = 'PKEY_AudioEndpoint_FullRangeSpeakers'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},7'   = 'PKEY_AudioEndpoint_Supports_EventDriven_Mode'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},8'   = 'PKEY_AudioEndpoint_JackSubType'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},9'   = 'PKEY_AudioEndpoint_Default_VolumeInDb'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},10'  = 'PKEY_AudioEndpoint_Max_VolumeInDb'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},11'  = 'PKEY_AudioEndpoint_Min_VolumeInDb'
    '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},12'  = 'PKEY_AudioEndpoint_StableId'
    '{f19f064d-082c-4e27-bc73-6882a1bb8e4c},0'   = 'PKEY_AudioEngine_DeviceFormat'
    '{e4870e26-3cc5-4cd2-ba46-ca0a9a70ed04},3'   = 'PKEY_AudioEngine_OEMFormat'
}
$FormFactors = 'RemoteNetworkDevice', 'Speakers', 'LineLevel', 'Headphones', 'Microphone', 'Headset', 'Handset',
               'UnknownDigitalPassthrough', 'SPDIF', 'DigitalAudioDisplayDevice', 'UnknownFormFactor'
$StateNames = @{ 1 = 'ACTIVE'; 2 = 'DISABLED'; 4 = 'NOTPRESENT'; 8 = 'UNPLUGGED' }
# KSNODETYPE GUIDs from ksmedia.h (USB terminal types are {DFF219E0+id-F70F-11D0-B917-00A0C9223196}).
$JackSubTypes = @{
    '{DFF21BE0-F70F-11D0-B917-00A0C9223196}' = 'INPUT_UNDEFINED'
    '{DFF21BE1-F70F-11D0-B917-00A0C9223196}' = 'MICROPHONE'
    '{DFF21BE2-F70F-11D0-B917-00A0C9223196}' = 'DESKTOP_MICROPHONE'
    '{DFF21BE3-F70F-11D0-B917-00A0C9223196}' = 'PERSONAL_MICROPHONE'
    '{DFF21BE4-F70F-11D0-B917-00A0C9223196}' = 'OMNI_DIRECTIONAL_MICROPHONE'
    '{DFF21BE5-F70F-11D0-B917-00A0C9223196}' = 'MICROPHONE_ARRAY'
    '{DFF21BE6-F70F-11D0-B917-00A0C9223196}' = 'PROCESSING_MICROPHONE_ARRAY'
    '{DFF21DE1-F70F-11D0-B917-00A0C9223196}' = 'HANDSET'
    '{DFF21DE2-F70F-11D0-B917-00A0C9223196}' = 'HEADSET'
    '{DFF21DE3-F70F-11D0-B917-00A0C9223196}' = 'SPEAKERPHONE_NO_ECHO_REDUCTION'
    '{DFF21DE4-F70F-11D0-B917-00A0C9223196}' = 'ECHO_SUPPRESSING_SPEAKERPHONE'
    '{DFF21DE5-F70F-11D0-B917-00A0C9223196}' = 'ECHO_CANCELING_SPEAKERPHONE'
    '{DFF21EE1-F70F-11D0-B917-00A0C9223196}' = 'PHONE_LINE'
    '{DFF21EE2-F70F-11D0-B917-00A0C9223196}' = 'TELEPHONE'
    '{DFF21FE1-F70F-11D0-B917-00A0C9223196}' = 'ANALOG_CONNECTOR'
    '{DFF21FE2-F70F-11D0-B917-00A0C9223196}' = 'DIGITAL_AUDIO_INTERFACE'
    '{DFF21FE3-F70F-11D0-B917-00A0C9223196}' = 'LINE_CONNECTOR'
    '{DFF21FE4-F70F-11D0-B917-00A0C9223196}' = 'LEGACY_AUDIO_CONNECTOR'
    '{DFF21FE5-F70F-11D0-B917-00A0C9223196}' = 'SPDIF_INTERFACE'
    '{DFF220F3-F70F-11D0-B917-00A0C9223196}' = 'SYNTHESIZER'
    '{8F42C0B2-91CE-4BCF-9CCD-0E599037AB35}' = 'AUDIO_LOOPBACK'
    '{3817E0B8-DF58-4375-B669-C49634331F9D}' = 'AUDIO_KEYWORDDETECTOR'
    '{D1B9CC2A-F519-417F-91C9-55FA65481001}' = 'HDMI_INTERFACE'
    '{E47E4031-3EA6-418D-8F9B-B73843CCBA97}' = 'DISPLAYPORT_INTERFACE'
}
$LocalMachineContainer = '{00000000-0000-0000-ffff-ffffffffffff}' # container of devices built into the PC
$Roles = 'eConsole', 'eMultimedia', 'eCommunications'

# Prototype of the app's built-in-mic heuristic (src/Petryk.Core/Audio/CaptureDevices.cs): the ACTIVE endpoint with the
# highest score >= 50 is the built-in microphone. Uses documented endpoint properties only.
function Get-BuiltInScore([CpRecon.Endpoint]$e) {
    $s = 0
    $local = $e.Get($K.ContainerId) -eq $LocalMachineContainer
    if ($local) { $s += 40 }
    $jack = [string]$JackSubTypes[[string]$e.Get($K.JackSubType)]
    if ($jack -like '*MICROPHONE_ARRAY') { $s += 30 }
    elseif ($jack -match 'HEADSET|HANDSET|CONNECTOR|LOOPBACK|SYNTHESIZER') { $s -= 40 }
    $ff = $e.Get($K.FormFactor)
    if ($ff -eq '4') { $s += 20 } elseif ($ff -eq '5' -or $ff -eq '6') { $s -= 50 } elseif ($ff) { $s -= 40 }
    switch ($e.Get($K.EnumeratorName)) {
        { $_ -in 'HDAUDIO', 'INTELAUDIO' } { $s += 15 }
        { $_ -in 'ROOT', 'SWD' } { $s -= 60 }
        { $_ -like 'BTH*' } { $s -= 60 }
        'USB' { if (-not $local) { $s -= 20 } } # internal USB webcam mics sit in the local machine container
    }
    $name = [string]$e.Get($K.FriendlyName)
    if ($name -match 'Microphone Array|Internal|Integrated|Built-?in|Digital Mic|wewn|Tablica mikrofon') { $s += 10 } # weak hint: names are localized
    if ($name -match 'Stereo Mix|Loopback|Virtual|CABLE|VoiceMeeter|Broadcast|Steam|Iriun|Camo|DroidCam|Krisp|OBS|Teams|Remote') { $s -= 30 }
    $s
}

$defaults = @{}
for ($r = 0; $r -lt 3; $r++) { $defaults[$Roles[$r]] = [CpRecon.Audio]::DefaultCaptureId($r) }

$endpoints = [CpRecon.Audio]::ListCapture()
$rows = foreach ($e in $endpoints) {
    $ff = $e.Get($K.FormFactor)
    $ffText = if ($ff -match '^\d+$' -and [int]$ff -lt $FormFactors.Count) { "$ff $($FormFactors[[int]$ff])" } else { $ff }
    $jack = $e.Get($K.JackSubType)
    $jackText = if ($jack -and $JackSubTypes.ContainsKey($jack)) { "KSNODETYPE_$($JackSubTypes[$jack])" } else { $jack }
    $container = $e.Get($K.ContainerId)
    [pscustomobject]@{
        FriendlyName  = $e.Get($K.FriendlyName)
        Id            = $e.Id
        State         = $StateNames[[int]$e.State]
        DefaultFor    = (@($Roles | Where-Object { $defaults[$_] -eq $e.Id }) -join ', ')
        DeviceDesc    = $e.Get($K.DeviceDesc)
        InterfaceName = $e.Get($K.InterfaceName)
        FormFactor    = $ffText
        Enumerator    = $e.Get($K.EnumeratorName)
        JackSubType   = $jackText
        ContainerId   = if ($container -and $container -eq $LocalMachineContainer) { "$container (local machine)" } else { $container }
        StableId      = $e.Get($K.StableId)
        DeviceFormat  = $e.Format
        OemFormat     = $e.OemFormat
        Muted         = $e.Muted
        VolumePct     = $e.VolumePct
        BuiltInScore  = Get-BuiltInScore $e
        Raw           = $e
    }
}

"Capture endpoints: $(@($rows).Count)   (generated $(Get-Date -Format 's'), $([Environment]::OSVersion.VersionString))"
"Default capture: " + (($Roles | ForEach-Object { "$_=$(if ($defaults[$_]) { $defaults[$_] } else { '<none>' })" }) -join '  ')
foreach ($row in $rows) {
    ""
    "=== $($row.FriendlyName)"
    $row | Select-Object * -ExcludeProperty FriendlyName, Raw | Format-List | Out-String -Width 400 | ForEach-Object { $_.Trim() }
    if ($AllProps) {
        "--- all properties ($($row.Raw.Props.Count))"
        foreach ($p in $row.Raw.Props) {
            $label = if ($KeyNames.ContainsKey($p.Key)) { $KeyNames[$p.Key] } else { '' }
            "  {0,-48} {1,-44} {2}" -f $p.Key, $label, $p.Value
        }
    }
}

""
"=== Summary"
$rows | Format-Table FriendlyName, State, DefaultFor, FormFactor, Enumerator, JackSubType, DeviceFormat, Muted, VolumePct, BuiltInScore -AutoSize -Wrap |
    Out-String -Width 400 | ForEach-Object { $_.TrimEnd() }
$pick = $rows | Where-Object { $_.State -eq 'ACTIVE' -and $_.BuiltInScore -ge 50 } | Sort-Object BuiltInScore -Descending | Select-Object -First 1
"Built-in microphone (heuristic, ACTIVE and score >= 50): " + $(if ($pick) { "$($pick.FriendlyName)  score=$($pick.BuiltInScore)  id=$($pick.Id)" } else { 'NOT FOUND' })

# Microphone privacy consent: read only. A missing value means the Windows default (Allow).
function Read-RegValue([string]$Path, [string]$Name) {
    try { return [string](Get-ItemProperty -LiteralPath $Path -Name $Name -ErrorAction Stop).$Name }
    catch [System.Management.Automation.ItemNotFoundException] { return '<key missing>' }
    catch [System.Management.Automation.PSArgumentException] { return '<value missing>' }
    catch { return "<not readable: $($_.Exception.GetType().Name)>" }
}
$cs = 'Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone'
$consent = [ordered]@{
    'HKLM microphone (device-wide "Microphone access")'           = Read-RegValue "HKLM:\$cs" 'Value'
    'HKLM microphone\NonPackaged'                                 = Read-RegValue "HKLM:\$cs\NonPackaged" 'Value'
    'HKCU microphone ("Let apps access your microphone")'         = Read-RegValue "HKCU:\$cs" 'Value'
    'HKCU microphone\NonPackaged ("Let desktop apps access ...")' = Read-RegValue "HKCU:\$cs\NonPackaged" 'Value'
    'Policy HKLM AppPrivacy\LetAppsAccessMicrophone (0/1/2)'      = Read-RegValue 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppPrivacy' 'LetAppsAccessMicrophone'
    'Policy HKCU AppPrivacy\LetAppsAccessMicrophone (0/1/2)'      = Read-RegValue 'HKCU:\SOFTWARE\Policies\Microsoft\Windows\AppPrivacy' 'LetAppsAccessMicrophone'
}
""
"=== Microphone privacy consent (read-only)"
$consent.GetEnumerator() | ForEach-Object { "  {0,-62} {1}" -f $_.Key, $_.Value }
$gates = @($consent.Values)[0, 2, 3] # HKLM device-wide, HKCU apps, HKCU desktop apps
$verdict = if ($gates -contains 'Deny') { 'DENIED' } else { 'ALLOWED' }
"  Desktop (non-packaged) apps microphone access: $verdict"

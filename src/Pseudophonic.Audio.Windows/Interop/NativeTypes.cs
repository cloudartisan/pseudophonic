using System.Runtime.InteropServices;

namespace Pseudophonic.Audio.Windows.Interop;

/// <summary>PROPERTYKEY: a format id and a property id.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey
{
    public Guid FormatId;
    public uint PropertyId;

    public PropertyKey(string formatId, uint propertyId)
    {
        FormatId = new Guid(formatId);
        PropertyId = propertyId;
    }
}

/// <summary>
/// PROPVARIANT, laid out so that it is 24 bytes on x64 and 16 bytes on x86 as in the SDK.
/// Only the type tag and the first pointer-sized slot of the union are interpreted.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant
{
    public ushort Vt;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public nint Value1;
    public nint Value2;
}

/// <summary>WAVEFORMATEXTENSIBLE (WAVEFORMATEX followed by the extension), byte packed, 40 bytes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatExtensible
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort CbSize;
    public ushort ValidBitsPerSample;
    public uint ChannelMask;
    public Guid SubFormat;
}

internal static class Native
{
    public const uint ClsCtxAll = 0x17;

    public const int DataFlowRender = 0;
    public const int DataFlowCapture = 1;
    public const int DataFlowAll = 2;

    public const int RoleConsole = 0;
    public const int RoleMultimedia = 1;
    public const int RoleCommunications = 2;

    public const uint DeviceStateActive = 0x1;
    public const uint DeviceStateDisabled = 0x2;
    public const uint DeviceStateNotPresent = 0x4;
    public const uint DeviceStateUnplugged = 0x8;

    public const uint StgmRead = 0;

    public const int ShareModeShared = 0;

    public const uint StreamFlagsLoopback = 0x00020000;
    public const uint StreamFlagsEventCallback = 0x00040000;
    public const uint StreamFlagsSrcDefaultQuality = 0x08000000;
    public const uint StreamFlagsAutoConvertPcm = 0x80000000;

    public const uint BufferFlagsDataDiscontinuity = 0x1;
    public const uint BufferFlagsSilent = 0x2;
    public const uint BufferFlagsTimestampError = 0x4;

    public const uint EndpointHardwareSupportVolume = 0x1;

    public const ushort VtUi4 = 19;
    public const ushort VtLpwstr = 31;

    public const ushort WaveFormatPcm = 1;
    public const ushort WaveFormatIeeeFloat = 3;
    public const ushort WaveFormatExtensibleTag = 0xFFFE;

    public static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    public static readonly Guid IidIAudioClock = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    public static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    /// <summary>PKEY_Device_FriendlyName, for example "CABLE Input (VB-Audio Virtual Cable)".</summary>
    public static readonly PropertyKey KeyDeviceFriendlyName = new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);

    /// <summary>PKEY_Device_DeviceDesc, for example "CABLE Input".</summary>
    public static readonly PropertyKey KeyDeviceDescription = new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 2);

    /// <summary>PKEY_DeviceInterface_FriendlyName, the adapter name, for example "NVIDIA High Definition Audio".</summary>
    public static readonly PropertyKey KeyDeviceInterfaceFriendlyName = new("026E516E-B814-414B-83CD-856D6FEF4822", 2);

    /// <summary>PKEY_AudioEndpoint_FormFactor.</summary>
    public static readonly PropertyKey KeyAudioEndpointFormFactor = new("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E", 0);

    /// <summary>Format id of PKEY_AudioEngine_DeviceFormat, used to spot format changes.</summary>
    public static readonly Guid FormatIdAudioEngine = new("F19F064D-082C-4E27-BC73-6882A1BB8E4C");
}

internal static class HResults
{
    public const int Ok = 0;
    public const int False = 1;
    public const int Fail = unchecked((int)0x80004005);
    public const int NotFound = unchecked((int)0x80070490);
    public const int AudclntSBufferEmpty = 0x08890001;
    public const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    public const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);
    public const int AudclntEServiceNotRunning = unchecked((int)0x88890010);
    public const int AudclntEResourcesInvalidated = unchecked((int)0x88890026);

    /// <summary>Internal marker: the stream stopped delivering events although no call failed.</summary>
    public const int PseudophonicStreamStalled = unchecked((int)0xA0000001);

    /// <summary>
    /// True when Initialize refused the buffer size or period it was asked for, which a retry with
    /// the device's own default buffer can fix.
    /// </summary>
    public static bool IsBufferRequestRejected(int hr) => unchecked((uint)hr) is
        0x80070057 or 0x88890013 or 0x88890016 or 0x88890019 or 0x88890020;

    public static string Describe(int hr) => unchecked((uint)hr) switch
    {
        0x80004005 => "E_FAIL",
        0x80004002 => "E_NOINTERFACE",
        0x80004003 => "E_POINTER",
        0x80070005 => "E_ACCESSDENIED",
        0x8007000E => "E_OUTOFMEMORY",
        0x80070057 => "E_INVALIDARG",
        0x80070490 => "E_NOTFOUND (no such device)",
        0x80040154 => "REGDB_E_CLASSNOTREG",
        0x800401F0 => "CO_E_NOTINITIALIZED",
        0x88890001 => "AUDCLNT_E_NOT_INITIALIZED",
        0x88890002 => "AUDCLNT_E_ALREADY_INITIALIZED",
        0x88890003 => "AUDCLNT_E_WRONG_ENDPOINT_TYPE",
        0x88890004 => "AUDCLNT_E_DEVICE_INVALIDATED (device removed, asleep or reconfigured)",
        0x88890005 => "AUDCLNT_E_NOT_STOPPED",
        0x88890006 => "AUDCLNT_E_BUFFER_TOO_LARGE",
        0x88890007 => "AUDCLNT_E_OUT_OF_ORDER",
        0x88890008 => "AUDCLNT_E_UNSUPPORTED_FORMAT",
        0x88890009 => "AUDCLNT_E_INVALID_SIZE",
        0x8889000A => "AUDCLNT_E_DEVICE_IN_USE (another program has exclusive use)",
        0x8889000B => "AUDCLNT_E_BUFFER_OPERATION_PENDING",
        0x8889000C => "AUDCLNT_E_THREAD_NOT_REGISTERED",
        0x8889000E => "AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED",
        0x8889000F => "AUDCLNT_E_ENDPOINT_CREATE_FAILED",
        0x88890010 => "AUDCLNT_E_SERVICE_NOT_RUNNING (Windows Audio service stopped)",
        0x88890011 => "AUDCLNT_E_EVENTHANDLE_NOT_EXPECTED",
        0x88890012 => "AUDCLNT_E_EXCLUSIVE_MODE_ONLY",
        0x88890013 => "AUDCLNT_E_BUFDURATION_PERIOD_NOT_EQUAL",
        0x88890014 => "AUDCLNT_E_EVENTHANDLE_NOT_SET",
        0x88890015 => "AUDCLNT_E_INCORRECT_BUFFER_SIZE",
        0x88890016 => "AUDCLNT_E_BUFFER_SIZE_ERROR",
        0x88890017 => "AUDCLNT_E_CPUUSAGE_EXCEEDED",
        0x88890018 => "AUDCLNT_E_BUFFER_ERROR",
        0x88890019 => "AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED",
        0x88890020 => "AUDCLNT_E_INVALID_DEVICE_PERIOD",
        0x88890021 => "AUDCLNT_E_INVALID_STREAM_FLAG",
        0x88890026 => "AUDCLNT_E_RESOURCES_INVALIDATED",
        0xA0000001 => "stream stalled (no buffer events from the device)",
        0x00000000 => "ok",
        0x00000001 => "S_FALSE",
        _ => "unrecognised error",
    };

    public static string Format(int hr) => $"0x{unchecked((uint)hr):X8} {Describe(hr)}";

    /// <summary>Throws an <see cref="AudioDeviceException"/> naming the failed operation when the HRESULT is a failure.</summary>
    public static void Check(int hr, string operation)
    {
        if (hr < 0)
        {
            throw new AudioDeviceException(hr, $"{operation} failed: {Format(hr)}");
        }
    }
}

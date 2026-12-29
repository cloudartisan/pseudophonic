using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Pseudophonic.Audio.Windows.Interop;

// Every interface below lists ALL methods of the native interface in vtable order
// (after IUnknown), including the ones Pseudophonic never calls. Do not reorder or remove.
// All methods are PreserveSig so HRESULTs can be checked without exceptions in audio loops.
// Interface-typed out parameters are surfaced as raw pointers and wrapped by Com.Wrap
// so every wrapper is a unique instance that can be released deterministically.

/// <summary>mmdeviceapi.h IMMDeviceEnumerator.</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal partial interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(int dataFlow, uint stateMask, out nint devices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(int dataFlow, int role, out nint device);

    [PreserveSig]
    int GetDevice(string id, out nint device);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(IMMNotificationClient client);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
}

/// <summary>mmdeviceapi.h IMMDeviceCollection.</summary>
[GeneratedComInterface]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
internal partial interface IMMDeviceCollection
{
    [PreserveSig]
    int GetCount(out uint count);

    [PreserveSig]
    int Item(uint index, out nint device);
}

/// <summary>mmdeviceapi.h IMMDevice.</summary>
[GeneratedComInterface]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal partial interface IMMDevice
{
    [PreserveSig]
    int Activate(in Guid iid, uint clsCtx, nint activationParams, out nint instance);

    [PreserveSig]
    int OpenPropertyStore(uint access, out nint properties);

    /// <summary>Returns a CoTaskMem-allocated wide string the caller frees.</summary>
    [PreserveSig]
    int GetId(out nint id);

    [PreserveSig]
    int GetState(out uint state);
}

/// <summary>mmdeviceapi.h IMMNotificationClient. Implemented by Pseudophonic, called by Windows.</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
internal partial interface IMMNotificationClient
{
    [PreserveSig]
    int OnDeviceStateChanged(string deviceId, uint newState);

    [PreserveSig]
    int OnDeviceAdded(string deviceId);

    [PreserveSig]
    int OnDeviceRemoved(string deviceId);

    [PreserveSig]
    int OnDefaultDeviceChanged(int dataFlow, int role, string? defaultDeviceId);

    [PreserveSig]
    int OnPropertyValueChanged(string deviceId, PropertyKey key);
}

/// <summary>propsys.h IPropertyStore.</summary>
[GeneratedComInterface]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
internal partial interface IPropertyStore
{
    [PreserveSig]
    int GetCount(out uint count);

    [PreserveSig]
    int GetAt(uint index, out PropertyKey key);

    [PreserveSig]
    int GetValue(in PropertyKey key, out PropVariant value);

    [PreserveSig]
    int SetValue(in PropertyKey key, in PropVariant value);

    [PreserveSig]
    int Commit();
}

/// <summary>audioclient.h IAudioClient.</summary>
[GeneratedComInterface]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
internal partial interface IAudioClient
{
    /// <param name="format">const WAVEFORMATEX*.</param>
    /// <param name="audioSessionGuid">LPCGUID, may be null.</param>
    [PreserveSig]
    int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, nint format, nint audioSessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint bufferFrames);

    [PreserveSig]
    int GetStreamLatency(out long latency);

    [PreserveSig]
    int GetCurrentPadding(out uint paddingFrames);

    /// <param name="closestMatch">WAVEFORMATEX**, CoTaskMem-allocated when set.</param>
    [PreserveSig]
    int IsFormatSupported(int shareMode, nint format, out nint closestMatch);

    /// <param name="format">WAVEFORMATEX**, CoTaskMem-allocated, caller frees.</param>
    [PreserveSig]
    int GetMixFormat(out nint format);

    [PreserveSig]
    int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

    [PreserveSig]
    int Start();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int SetEventHandle(nint eventHandle);

    [PreserveSig]
    int GetService(in Guid iid, out nint service);
}

/// <summary>audioclient.h IAudioRenderClient.</summary>
[GeneratedComInterface]
[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
internal partial interface IAudioRenderClient
{
    [PreserveSig]
    int GetBuffer(uint framesRequested, out nint data);

    [PreserveSig]
    int ReleaseBuffer(uint framesWritten, uint flags);
}

/// <summary>audioclient.h IAudioCaptureClient.</summary>
[GeneratedComInterface]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
internal partial interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(out nint data, out uint framesToRead, out uint flags, out ulong devicePosition, out ulong qpcPosition);

    [PreserveSig]
    int ReleaseBuffer(uint framesRead);

    [PreserveSig]
    int GetNextPacketSize(out uint framesInNextPacket);
}

/// <summary>audioclient.h IAudioClock.</summary>
[GeneratedComInterface]
[Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7")]
internal partial interface IAudioClock
{
    [PreserveSig]
    int GetFrequency(out ulong frequency);

    /// <param name="qpcPosition">Performance counter time of the reading, in 100 ns units.</param>
    [PreserveSig]
    int GetPosition(out ulong position, out ulong qpcPosition);

    [PreserveSig]
    int GetCharacteristics(out uint characteristics);
}

/// <summary>endpointvolume.h IAudioEndpointVolume. Event context parameters are LPCGUID and may be null.</summary>
[GeneratedComInterface]
[Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
internal partial interface IAudioEndpointVolume
{
    [PreserveSig]
    int RegisterControlChangeNotify(IAudioEndpointVolumeCallback callback);

    [PreserveSig]
    int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback callback);

    [PreserveSig]
    int GetChannelCount(out uint channelCount);

    [PreserveSig]
    int SetMasterVolumeLevel(float levelDb, nint eventContext);

    [PreserveSig]
    int SetMasterVolumeLevelScalar(float level, nint eventContext);

    [PreserveSig]
    int GetMasterVolumeLevel(out float levelDb);

    [PreserveSig]
    int GetMasterVolumeLevelScalar(out float level);

    [PreserveSig]
    int SetChannelVolumeLevel(uint channel, float levelDb, nint eventContext);

    [PreserveSig]
    int SetChannelVolumeLevelScalar(uint channel, float level, nint eventContext);

    [PreserveSig]
    int GetChannelVolumeLevel(uint channel, out float levelDb);

    [PreserveSig]
    int GetChannelVolumeLevelScalar(uint channel, out float level);

    /// <param name="mute">Win32 BOOL.</param>
    [PreserveSig]
    int SetMute(int mute, nint eventContext);

    /// <param name="mute">Win32 BOOL.</param>
    [PreserveSig]
    int GetMute(out int mute);

    [PreserveSig]
    int GetVolumeStepInfo(out uint step, out uint stepCount);

    [PreserveSig]
    int VolumeStepUp(nint eventContext);

    [PreserveSig]
    int VolumeStepDown(nint eventContext);

    [PreserveSig]
    int QueryHardwareSupport(out uint hardwareSupportMask);

    [PreserveSig]
    int GetVolumeRange(out float minDb, out float maxDb, out float incrementDb);
}

/// <summary>endpointvolume.h IAudioEndpointVolumeCallback. Implemented by Pseudophonic, called by Windows.</summary>
[GeneratedComInterface]
[Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
internal partial interface IAudioEndpointVolumeCallback
{
    /// <param name="notificationData">AUDIO_VOLUME_NOTIFICATION_DATA*, valid only during the call.</param>
    [PreserveSig]
    int OnNotify(nint notificationData);
}

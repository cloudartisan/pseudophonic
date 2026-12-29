using System.Runtime.InteropServices.Marshalling;
using Pseudophonic.Audio.Windows.Interop;

namespace Pseudophonic.Audio.Windows;

/// <summary>
/// Receives device notifications from Windows on a system thread. The handler must return quickly and
/// must not call back into the device enumerator, so users hand the work to another thread.
/// </summary>
[GeneratedComClass]
internal sealed partial class DeviceNotificationClient : IMMNotificationClient
{
    private readonly Action<DeviceChangeKind, string?> _handler;

    public DeviceNotificationClient(Action<DeviceChangeKind, string?> handler)
    {
        _handler = handler;
    }

    public int OnDeviceStateChanged(string deviceId, uint newState) => Notify(DeviceChangeKind.StateChanged, deviceId);

    public int OnDeviceAdded(string deviceId) => Notify(DeviceChangeKind.Added, deviceId);

    public int OnDeviceRemoved(string deviceId) => Notify(DeviceChangeKind.Removed, deviceId);

    public int OnDefaultDeviceChanged(int dataFlow, int role, string? defaultDeviceId)
    {
        return dataFlow == Native.DataFlowRender ? Notify(DeviceChangeKind.DefaultChanged, defaultDeviceId) : HResults.Ok;
    }

    public int OnPropertyValueChanged(string deviceId, PropertyKey key)
    {
        // Property changes are frequent and mostly irrelevant. Only a format change matters.
        return key.FormatId == Native.FormatIdAudioEngine ? Notify(DeviceChangeKind.FormatChanged, deviceId) : HResults.Ok;
    }

    private int Notify(DeviceChangeKind kind, string? deviceId)
    {
        try
        {
            _handler(kind, deviceId);
        }
        catch (Exception)
        {
            // Never let a managed exception travel back into Windows.
        }
        return HResults.Ok;
    }
}

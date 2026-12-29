using System.Runtime.InteropServices.Marshalling;
using Pseudophonic.Audio.Windows.Interop;

namespace Pseudophonic.Audio.Windows;

/// <summary>Receives volume and mute changes of the source endpoint from Windows on a system thread.</summary>
[GeneratedComClass]
internal sealed partial class VolumeChangeCallback : IAudioEndpointVolumeCallback
{
    private readonly Action _changed;

    public VolumeChangeCallback(Action changed)
    {
        _changed = changed;
    }

    public int OnNotify(nint notificationData)
    {
        // Only raise a flag here. The capture thread reads the new values itself, because this
        // callback must return quickly and must not call back into the volume interface.
        try
        {
            _changed();
        }
        catch (Exception)
        {
            // Never let a managed exception travel back into Windows.
        }
        return HResults.Ok;
    }
}

/// <summary>The endpoint volume of the source device and its change notifications.</summary>
internal sealed class SourceVolume : IDisposable
{
    private IAudioEndpointVolume? _volume;
    private VolumeChangeCallback? _callback;

    private SourceVolume()
    {
    }

    /// <summary>True when the driver implements the volume control in hardware.</summary>
    public bool HardwareVolume { get; private set; }

    public float Scalar { get; private set; } = 1;

    public float Decibels { get; private set; }

    public bool Muted { get; private set; }

    public static SourceVolume Open(IMMDevice device, Action changed)
    {
        SourceVolume result = new();
        try
        {
            result._volume = Com.ActivateEndpointVolume(device);
            if (result._volume.QueryHardwareSupport(out uint mask) >= 0)
            {
                result.HardwareVolume = (mask & Native.EndpointHardwareSupportVolume) != 0;
            }
            VolumeChangeCallback callback = new(changed);
            if (result._volume.RegisterControlChangeNotify(callback) >= 0)
            {
                result._callback = callback;
            }
            result.Refresh();
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>Re-reads volume and mute. Values that cannot be read keep their previous state.</summary>
    public void Refresh()
    {
        if (_volume == null)
        {
            return;
        }
        if (_volume.GetMasterVolumeLevelScalar(out float scalar) >= 0)
        {
            Scalar = scalar;
        }
        if (_volume.GetMasterVolumeLevel(out float db) >= 0)
        {
            Decibels = db;
        }
        if (_volume.GetMute(out int mute) >= 0)
        {
            Muted = mute != 0;
        }
    }

    /// <summary>The linear gain equivalent to the current endpoint volume, 0 to 1.</summary>
    public float LinearGain
    {
        get
        {
            if (Scalar <= 0.0005f)
            {
                return 0;
            }
            float gain = MathF.Pow(10, Decibels / 20);
            return float.IsFinite(gain) ? Math.Clamp(gain, 0f, 1f) : Scalar;
        }
    }

    public void Dispose()
    {
        if (_volume != null && _callback != null)
        {
            try
            {
                _ = _volume.UnregisterControlChangeNotify(_callback);
            }
            catch (Exception)
            {
                // The device may already have gone.
            }
        }
        _callback = null;
        Com.Release(ref _volume);
    }
}

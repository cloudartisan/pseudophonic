namespace Pseudophonic.Audio.Windows;

/// <summary>Where the Windows volume of the source device is applied.</summary>
public enum VolumeMode
{
    /// <summary>
    /// Decide from the driver: endpoints with hardware volume are assumed to deliver loopback audio
    /// before the volume control (so Pseudophonic applies it), all others after it.
    /// Use <see cref="VolumeCalibration"/> to find out for certain.
    /// </summary>
    Auto,

    /// <summary>Captured audio is at full level: Pseudophonic applies the source device's volume and mute itself.</summary>
    ApplyInApp,

    /// <summary>Captured audio already reflects the volume control: Pseudophonic only follows mute.</summary>
    AlreadyApplied,
}

public enum SessionState
{
    Stopped,
    Starting,

    /// <summary>The source device is missing or failed. The session retries by itself.</summary>
    WaitingForSource,
    Running,
    Stopping,
}

public enum OutputState
{
    Stopped,

    /// <summary>The output device is missing, asleep or failed. Its stream restarts when the device returns.</summary>
    WaitingForDevice,
    Running,
}

/// <summary>Settings of the Windows audio layer that are not part of the engine.</summary>
public sealed record AudioSessionOptions
{
    public VolumeMode VolumeMode { get; init; } = VolumeMode.Auto;

    /// <summary>
    /// Size of each output's Windows buffer. The same value is requested on every output so that they
    /// add the same delay. Windows may round it up; the diagnostics show what was granted.
    /// </summary>
    public double RenderBufferMs { get; init; } = 20;

    /// <summary>How often a missing device is retried when no device notification arrives.</summary>
    public int RetryIntervalMs { get; init; } = 2000;

    /// <summary>Register audio threads with the Multimedia Class Scheduler ("Pro Audio").</summary>
    public bool UseMmcss { get; init; } = true;
}

public sealed class SessionStateChangedEventArgs : EventArgs
{
    public SessionStateChangedEventArgs(SessionState state)
    {
        State = state;
    }

    public SessionState State { get; }
}

public sealed class OutputStateChangedEventArgs : EventArgs
{
    public OutputStateChangedEventArgs(string deviceId, string name, OutputState state)
    {
        DeviceId = deviceId;
        Name = name;
        State = state;
    }

    public string DeviceId { get; }

    public string Name { get; }

    public OutputState State { get; }
}

public sealed class SessionErrorEventArgs : EventArgs
{
    public SessionErrorEventArgs(string? outputDeviceId, string message, int hresult, bool willRetry)
    {
        OutputDeviceId = outputDeviceId;
        Message = message;
        HResult = hresult;
        WillRetry = willRetry;
    }

    /// <summary>The output concerned, or null when the problem is with the source or the session as a whole.</summary>
    public string? OutputDeviceId { get; }

    public string Message { get; }

    /// <summary>The Windows error code, or zero when there is none.</summary>
    public int HResult { get; }

    /// <summary>True when the session carries on and retries by itself. False when the session has stopped.</summary>
    public bool WillRetry { get; }
}

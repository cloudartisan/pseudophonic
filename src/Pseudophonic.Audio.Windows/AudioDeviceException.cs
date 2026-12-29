namespace Pseudophonic.Audio.Windows;

/// <summary>A Windows audio call failed. <see cref="Exception.HResult"/> holds the Windows error code.</summary>
public sealed class AudioDeviceException : Exception
{
    public AudioDeviceException(int hresult, string message)
        : base(message)
    {
        HResult = hresult;
    }

    public AudioDeviceException(int hresult, string message, Exception inner)
        : base(message, inner)
    {
        HResult = hresult;
    }

    /// <summary>True when the device went away or was reconfigured, which Pseudophonic recovers from by itself.</summary>
    public bool IsDeviceInvalidated => HResult == Interop.HResults.AudclntEDeviceInvalidated;
}

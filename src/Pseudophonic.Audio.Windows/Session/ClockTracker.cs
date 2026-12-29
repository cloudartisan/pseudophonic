namespace Pseudophonic.Audio.Windows;

/// <summary>
/// Measures a device clock against the system performance counter from (position, time) pairs.
/// Written by one audio thread and read by diagnostics; a torn read only skews one snapshot slightly.
/// </summary>
internal sealed class ClockTracker
{
    private const long SettleHns = 20_000_000;   // Ignore the first 2 s after a stream starts.
    private const long MinimumSpanHns = 50_000_000;   // Report after 5 s of observation.

    private long _firstQpc;
    private long _basePosition;
    private long _baseQpc;
    private long _lastPosition;
    private long _lastQpc;

    public void Reset()
    {
        Volatile.Write(ref _firstQpc, 0);
        Volatile.Write(ref _baseQpc, 0);
        Volatile.Write(ref _lastQpc, 0);
    }

    /// <param name="position">Device position in units of the clock frequency.</param>
    /// <param name="qpcHns">Performance counter time of the reading in 100 ns units.</param>
    public void Add(long position, long qpcHns)
    {
        if (qpcHns <= 0)
        {
            return;
        }
        if (_firstQpc == 0)
        {
            Volatile.Write(ref _firstQpc, qpcHns);
            return;
        }
        if (_baseQpc == 0)
        {
            if (qpcHns - _firstQpc >= SettleHns)
            {
                Volatile.Write(ref _basePosition, position);
                Volatile.Write(ref _baseQpc, qpcHns);
            }
            return;
        }
        Volatile.Write(ref _lastPosition, position);
        Volatile.Write(ref _lastQpc, qpcHns);
    }

    /// <summary>Returns the measured ratio of device time to system time, or false when not enough has been seen.</summary>
    public bool TryGetRatio(double unitsPerSecond, out double ratio, out double observedSeconds)
    {
        long baseQpc = Volatile.Read(ref _baseQpc);
        long lastQpc = Volatile.Read(ref _lastQpc);
        long basePosition = Volatile.Read(ref _basePosition);
        long lastPosition = Volatile.Read(ref _lastPosition);
        ratio = 0;
        observedSeconds = 0;
        if (baseQpc == 0 || lastQpc == 0 || unitsPerSecond <= 0)
        {
            return false;
        }
        long span = lastQpc - baseQpc;
        observedSeconds = span / 1e7;
        if (span < MinimumSpanHns || lastPosition <= basePosition)
        {
            return false;
        }
        ratio = (lastPosition - basePosition) / unitsPerSecond / observedSeconds;
        return true;
    }
}

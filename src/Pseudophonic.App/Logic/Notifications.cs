namespace Pseudophonic.App;

/// <summary>
/// Decides when a problem deserves a balloon tip. Problems that clear up by themselves within a few
/// seconds (devices waking after sleep, a monitor switching input) are never mentioned, the same kind
/// of problem is mentioned once until things have been working again, and tips are spaced well apart.
/// </summary>
public sealed class ProblemNotifier
{
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _persistFor;
    private readonly TimeSpan _minimumGap;
    private (AppStateKind Kind, StatusNotice Notice) _pending = (AppStateKind.Running, StatusNotice.None);
    private DateTime _pendingSince;
    private (AppStateKind Kind, StatusNotice Notice)? _lastNotified;
    private DateTime _lastNotifiedAt = DateTime.MinValue;

    public ProblemNotifier(Func<DateTime>? clock = null, TimeSpan? persistFor = null, TimeSpan? minimumGap = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
        _persistFor = persistFor ?? TimeSpan.FromSeconds(15);
        _minimumGap = minimumGap ?? TimeSpan.FromMinutes(10);
    }

    /// <summary>
    /// Call regularly with the current status. Returns the text for a balloon tip when one is due,
    /// otherwise null.
    /// </summary>
    public string? Observe(AppStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        DateTime now = _clock();
        if (!status.IsProblem)
        {
            if (status.Kind == AppStateKind.Running)
            {
                // Working again, so the next problem of any kind is news.
                _lastNotified = null;
            }

            _pending = (status.Kind, StatusNotice.None);
            return null;
        }

        // The same state with a different notice (Windows playing to another device, say) is a different problem.
        (AppStateKind Kind, StatusNotice Notice) problem = (status.Kind, status.Notice);
        if (problem != _pending)
        {
            _pending = problem;
            _pendingSince = now;
            return null;
        }

        if (now - _pendingSince < _persistFor
            || _lastNotified == problem
            || now - _lastNotifiedAt < _minimumGap)
        {
            return null;
        }

        _lastNotified = problem;
        _lastNotifiedAt = now;
        return status.Detail;
    }
}

/// <summary>
/// Collapses a burst of calls into one: the action runs once, a fixed delay after the last call.
/// The action runs on a thread-pool thread.
/// </summary>
public sealed class Debouncer : IDisposable
{
    private readonly Timer _timer;
    private readonly TimeSpan _delay;
    private readonly object _gate = new();
    private bool _disposed;

    public Debouncer(TimeSpan delay, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _delay = delay;
        _timer = new Timer(
            _ =>
            {
                try
                {
                    action();
                }
                catch (Exception)
                {
                    // A timer callback must not take the process down.
                }
            },
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    public void Trigger()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _timer.Change(_delay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _timer.Dispose();
    }
}

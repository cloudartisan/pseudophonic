namespace Pseudophonic.App;

/// <summary>What became of a request for the alignment click.</summary>
public enum ClickStep
{
    /// <summary>Nothing is waiting.</summary>
    Idle,

    /// <summary>The sound is still starting. The click will play when it is ready.</summary>
    Waiting,
    Played,

    /// <summary>The sound never became ready, so the request was dropped.</summary>
    TimedOut,
}

/// <summary>
/// Holds on to a request for the alignment click that arrives while the session is still starting, and
/// plays it as soon as the sound is ready. Moving a delay slider restarts the session, so without this
/// a click asked for straight afterwards was silently lost.
/// <para>Call <see cref="Request"/> when the user asks, then <see cref="Poll"/> a few times a second while it reports Waiting.</para>
/// </summary>
public sealed class ClickQueue
{
    /// <summary>How long to wait for the sound to start before giving up.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    /// <summary>How long the outputs are given to settle after they report ready, so the click is not clipped.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private readonly Func<AppStatus> _status;
    private readonly Func<bool> _play;
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _timeout;
    private DateTime _deadline;
    private DateTime? _readySince;

    /// <param name="status">Reads the current status.</param>
    /// <param name="play">Plays the click. Returns false when no session is running.</param>
    /// <param name="clock">The time source, for tests.</param>
    /// <param name="timeout">How long to wait. Defaults to <see cref="DefaultTimeout"/>.</param>
    public ClickQueue(Func<AppStatus> status, Func<bool> play, Func<DateTime>? clock = null, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(play);
        _status = status;
        _play = play;
        _clock = clock ?? (() => DateTime.UtcNow);
        _timeout = timeout ?? DefaultTimeout;
    }

    public bool IsWaiting { get; private set; }

    /// <summary>The user asked for a click. Plays it now if the sound is ready, otherwise keeps it for later.</summary>
    public ClickStep Request()
    {
        if (!IsWaiting && _status().ReadyForClick && _play())
        {
            return ClickStep.Played;
        }

        // Asking again while waiting starts the wait afresh, but still plays only one click.
        IsWaiting = true;
        _deadline = _clock() + _timeout;
        _readySince = null;
        return ClickStep.Waiting;
    }

    /// <summary>Plays a waiting click if the sound is ready now, or gives up once the time is over.</summary>
    public ClickStep Poll()
    {
        if (!IsWaiting)
        {
            return ClickStep.Idle;
        }

        DateTime now = _clock();
        if (_status().ReadyForClick)
        {
            _readySince ??= now;
            if (now - _readySince >= Settle && _play())
            {
                IsWaiting = false;
                return ClickStep.Played;
            }
        }
        else
        {
            _readySince = null;
        }

        if (now < _deadline)
        {
            return ClickStep.Waiting;
        }

        // Out of time. A session that is running with an output that never reported can still click.
        IsWaiting = false;
        return _play() ? ClickStep.Played : ClickStep.TimedOut;
    }

    /// <summary>Forgets a waiting click, for when the user moves on.</summary>
    public void Cancel()
    {
        IsWaiting = false;
        _readySince = null;
    }
}

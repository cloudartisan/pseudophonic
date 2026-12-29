namespace Pseudophonic.Audio.Windows;

/// <summary>
/// Holds a session's state and decides which changes are allowed. Several threads report state (the
/// caller of Start and Stop, and the capture thread), so each change is checked and applied in one
/// step, under a lock.
/// <para>
/// The rule that matters: a session that has stopped stays stopped, and one that is stopping can only
/// stop. A late report from another thread is dropped, so it can never replace the final
/// <see cref="SessionState.Stopped"/>. Only <see cref="SessionState.Starting"/> begins a new run.
/// </para>
/// </summary>
internal sealed class SessionStateGate
{
    private readonly object _gate = new();
    private int _state = (int)SessionState.Stopped;

    public SessionState Current => (SessionState)Volatile.Read(ref _state);

    /// <summary>
    /// Moves to <paramref name="next"/> if that is allowed from the current state.
    /// <paramref name="onChanged"/> runs inside the lock, so that notifications are queued in the same
    /// order as the changes. It must not block.
    /// </summary>
    /// <returns>True when the state changed.</returns>
    public bool TryMove(SessionState next, Action<SessionState>? onChanged = null)
    {
        lock (_gate)
        {
            var current = (SessionState)_state;
            if (current == next)
            {
                return false;
            }

            if (next != SessionState.Starting
                && (current == SessionState.Stopped || (current == SessionState.Stopping && next != SessionState.Stopped)))
            {
                return false;
            }

            Volatile.Write(ref _state, (int)next);
            onChanged?.Invoke(next);
            return true;
        }
    }
}

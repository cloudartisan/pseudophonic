namespace Pseudophonic.Audio.Windows;

/// <summary>
/// Runs callbacks one at a time, in order, on the thread pool. Used to raise events without ever
/// blocking an audio thread and without reordering state changes.
/// </summary>
internal sealed class SerialDispatcher
{
    private readonly Queue<Action> _queue = new();
    private bool _draining;

    public void Post(Action action)
    {
        lock (_queue)
        {
            _queue.Enqueue(action);
            if (_draining)
            {
                return;
            }
            _draining = true;
        }
        ThreadPool.QueueUserWorkItem(_ => Drain());
    }

    private void Drain()
    {
        while (true)
        {
            Action action;
            lock (_queue)
            {
                if (_queue.Count == 0)
                {
                    _draining = false;
                    return;
                }
                action = _queue.Dequeue();
            }
            try
            {
                action();
            }
            catch (Exception)
            {
                // A faulty event handler must not take the process down from a pool thread.
            }
        }
    }
}

namespace Pseudophonic.App;

/// <summary>
/// Makes sure only one Pseudophonic runs per signed-in user. A second launch finds the first through a
/// named mutex and can ask it, through a named event, to show its window.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    // "Local\" scopes the names to the Windows session, so each signed-in user gets their own instance.
    private const string MutexName = @"Local\Pseudophonic.Instance.C9070AC4-AE02-4E05-812A-9D5E7C560086";
    private const string ShowEventName = @"Local\Pseudophonic.Show.C9070AC4-AE02-4E05-812A-9D5E7C560086";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _registration;

    private SingleInstance(Mutex mutex, bool isFirst, EventWaitHandle? showEvent)
    {
        _mutex = mutex;
        IsFirst = isFirst;
        _showEvent = showEvent;
    }

    /// <summary>True when this process is the one that should run.</summary>
    public bool IsFirst { get; }

    /// <summary>Raised on a thread-pool thread in the first instance when another launch asks for the window.</summary>
    public event EventHandler? ShowRequested;

    public static SingleInstance Acquire()
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        EventWaitHandle? showEvent = null;
        try
        {
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // Without the event a second launch simply exits quietly.
        }

        var instance = new SingleInstance(mutex, createdNew, showEvent);
        if (createdNew && showEvent != null)
        {
            instance._registration = ThreadPool.RegisterWaitForSingleObject(
                showEvent,
                (_, _) => instance.ShowRequested?.Invoke(instance, EventArgs.Empty),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }

        return instance;
    }

    /// <summary>Called by a second launch to bring up the first one's window.</summary>
    public void SignalFirst()
    {
        try
        {
            _showEvent?.Set();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or UnauthorizedAccessException or IOException)
        {
            // The first instance may be shutting down. Nothing to do.
        }
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _showEvent?.Dispose();
        if (IsFirst)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not owned by this thread. Closing the handle below releases it anyway.
            }
        }

        _mutex.Dispose();
    }
}

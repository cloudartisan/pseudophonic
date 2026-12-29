using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>
/// Owns the audio session: starts it from the saved configuration, replaces it when the configuration
/// changes, and brings it back after problems.
/// <para>
/// The commands (<see cref="Apply"/>, <see cref="Refresh"/>, <see cref="Tick"/>, <see cref="Dispose"/>)
/// must all be called from one thread, in practice the UI thread. <see cref="StatusChanged"/> is raised
/// on whichever thread caused the change, which is often a thread-pool thread, so UI code must marshal.
/// </para>
/// </summary>
public sealed class SessionController : IDisposable
{
    /// <summary>How long to wait before restarting a session that stopped with an error.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>How often to look for the source again when device notifications bring no news.</summary>
    public static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(5);

    private readonly IAudioDeviceCatalogue _catalogue;
    private readonly IAudioSessionFactory _factory;
    private readonly Action<string> _log;
    private readonly Func<DateTime> _clock;
    private readonly Func<LoopbackSwitch> _readLoopback;
    private readonly object _gate = new();

    private PseudophonicConfig _config = new();
    private AppSettings _settings = new();
    private IAudioSessionHandle? _session;
    private SessionPlan? _plan;
    private PlanProblem _problem = PlanProblem.NoOutputs;
    private SessionState _sessionState = SessionState.Stopped;
    private Dictionary<string, OutputState> _outputStates = new(StringComparer.OrdinalIgnoreCase);
    private int _sourceChannels;
    private bool _failed;
    private DateTime _failedAt;
    private DateTime _lastScan;
    private string? _lastError;
    private string _sourceLabel = "VB-CABLE";
    private string? _otherDefaultName;
    private bool _cableSettingMissing;
    private AppStatus _status = new() { Kind = AppStateKind.NeedsSetup };
    private bool _disposed;

    public SessionController(
        IAudioDeviceCatalogue catalogue,
        IAudioSessionFactory factory,
        Action<string>? log = null,
        Func<DateTime>? clock = null,
        Func<LoopbackSwitch>? readLoopback = null)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        ArgumentNullException.ThrowIfNull(factory);
        _catalogue = catalogue;
        _factory = factory;
        _log = log ?? (_ => { });
        _clock = clock ?? (() => DateTime.UtcNow);
        _readLoopback = readLoopback ?? (() => LoopbackSwitch.Unknown);
    }

    /// <summary>Raised when <see cref="Status"/> changes. May arrive on any thread.</summary>
    public event EventHandler? StatusChanged;

    public AppStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>The configuration in force, which during the wizard may be a draft that has not been saved.</summary>
    public PseudophonicConfig Config => _config;

    public AppSettings Settings => _settings;

    /// <summary>
    /// Makes the running session match the given configuration: starts one, restarts it if the devices
    /// or options changed, or stops it. A restart causes a short gap in the sound, so callers should
    /// batch their changes.
    /// </summary>
    public void Apply(PseudophonicConfig config, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _config = config;
        _settings = settings;
        Reconcile(forceRestart: false);
    }

    /// <summary>Call after the set of Windows audio devices has changed (debounced). Starts or retargets the session if that is now possible.</summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        bool retry;
        lock (_gate)
        {
            retry = _failed;
        }

        Reconcile(forceRestart: retry);
    }

    /// <summary>Call a couple of times a second. Retries after failures and keeps the status fresh.</summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        DateTime now = _clock();
        bool retry;
        bool rescan;
        IAudioSessionHandle? session;
        lock (_gate)
        {
            session = _session;
            retry = _failed && now - _failedAt >= RetryDelay;
            rescan = _settings.Enabled && session == null && _problem == PlanProblem.NoSource && now - _lastScan >= RescanInterval;
        }

        if (retry || rescan)
        {
            Reconcile(forceRestart: retry);
            return;
        }

        if (session != null)
        {
            int channels = ReadSourceChannels(session);
            bool changed;
            lock (_gate)
            {
                changed = ReferenceEquals(session, _session) && channels != _sourceChannels;
                if (changed)
                {
                    _sourceChannels = channels;
                }
            }

            if (changed)
            {
                Publish();
            }
        }
    }

    /// <summary>Plays the alignment click on every output. Returns false when no session is running.</summary>
    public bool PlayClick()
    {
        IAudioSessionHandle? session;
        lock (_gate)
        {
            session = _session;
        }

        if (session is not { State: SessionState.Running })
        {
            return false;
        }

        session.PlayAlignmentClick();
        return true;
    }

    /// <summary>A diagnostics snapshot of the running session, or null when there is none.</summary>
    public SessionDiagnostics? GetDiagnostics()
    {
        IAudioSessionHandle? session;
        lock (_gate)
        {
            session = _session;
        }

        try
        {
            return session?.GetDiagnostics();
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopSession();
    }

    private void Reconcile(bool forceRestart)
    {
        if (!_settings.Enabled)
        {
            StopSession();
            lock (_gate)
            {
                _problem = PlanProblem.None;
                _failed = false;
                _otherDefaultName = null;
                _cableSettingMissing = false;
            }

            Publish();
            return;
        }

        IReadOnlyList<AudioEndpointInfo> endpoints = ReadEndpoints();
        PlanResult result = SessionPlanner.Build(_config, _settings, endpoints);
        (string sourceLabel, string? otherDefault, bool settingMissing) = LookOutside(result.Plan, endpoints);
        lock (_gate)
        {
            _lastScan = _clock();
            _sourceLabel = sourceLabel;
            _otherDefaultName = otherDefault;
            _cableSettingMissing = settingMissing;
        }

        if (result.Plan is not { } plan)
        {
            StopSession();
            lock (_gate)
            {
                _problem = result.Problem;
                _failed = false;
            }

            Publish();
            return;
        }

        IAudioSessionHandle? current;
        SessionPlan? currentPlan;
        lock (_gate)
        {
            current = _session;
            currentPlan = _plan;
        }

        if (current != null && !forceRestart && plan.SameSignalPath(currentPlan))
        {
            // Nothing that needs new streams has changed. The volume mode can be switched live.
            if (current.VolumeMode != plan.Options.VolumeMode)
            {
                current.VolumeMode = plan.Options.VolumeMode;
                _log($"Volume mode set to {plan.Options.VolumeMode}.");
            }

            lock (_gate)
            {
                _plan = plan;
            }

            Publish();
            return;
        }

        StopSession();
        StartSession(plan);
    }

    private void StartSession(SessionPlan plan)
    {
        IAudioSessionHandle session;
        try
        {
            session = _factory.Create(plan);
        }
        catch (Exception ex) when (ex is ArgumentException or AudioDeviceException or InvalidOperationException)
        {
            _log($"Could not create the audio session: {ex.Message}");
            lock (_gate)
            {
                _plan = plan;
                _problem = PlanProblem.None;
                _failed = true;
                _failedAt = _clock();
                _lastError = ex.Message;
            }

            Publish();
            return;
        }

        lock (_gate)
        {
            _session = session;
            _plan = plan;
            _problem = PlanProblem.None;
            _failed = false;
            _lastError = null;
            _sourceChannels = 0;
            _sessionState = SessionState.Starting;
            _outputStates = new Dictionary<string, OutputState>(StringComparer.OrdinalIgnoreCase);
        }

        session.StateChanged += (_, e) => OnSessionState(session, e.State);
        session.OutputStateChanged += (_, e) => OnOutputState(session, e);
        session.ErrorOccurred += (_, e) => OnSessionError(session, e);

        _log($"Starting: source '{(plan.SourceName.Length > 0 ? plan.SourceName : plan.SourceId)}', outputs {string.Join(", ", plan.Outputs.Select(o => $"'{o.Name}' at {o.AzimuthDegrees:0.#} degrees"))}.");
        try
        {
            session.Start();
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException)
        {
            _log($"Could not start the audio session: {ex.Message}");
            lock (_gate)
            {
                _failed = true;
                _failedAt = _clock();
                _lastError = ex.Message;
            }
        }

        Publish();
    }

    private void StopSession()
    {
        IAudioSessionHandle? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
            _plan = null;
            _sessionState = SessionState.Stopped;
            _sourceChannels = 0;
            _outputStates = new Dictionary<string, OutputState>(StringComparer.OrdinalIgnoreCase);
        }

        if (session == null)
        {
            return;
        }

        // Outside the lock: stopping waits for the audio threads, and their last events may be queued behind it.
        try
        {
            session.Dispose();
            _log("Audio session stopped.");
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException)
        {
            _log($"Stopping the audio session failed: {ex.Message}");
        }
    }

    private void OnSessionState(IAudioSessionHandle session, SessionState state)
    {
        int channels = state == SessionState.Running ? ReadSourceChannels(session) : 0;
        lock (_gate)
        {
            if (!ReferenceEquals(session, _session))
            {
                return;
            }

            _sessionState = state;
            if (state == SessionState.Running)
            {
                _sourceChannels = channels;
                _lastError = null;
            }
        }

        _log($"Session state: {state}.");
        Publish();
    }

    private void OnOutputState(IAudioSessionHandle session, OutputStateChangedEventArgs e)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(session, _session))
            {
                return;
            }

            _outputStates[e.DeviceId] = e.State;
        }

        _log($"Output '{e.Name}': {e.State}.");
        Publish();
    }

    private void OnSessionError(IAudioSessionHandle session, SessionErrorEventArgs e)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(session, _session))
            {
                return;
            }

            _lastError = e.Message;
            if (!e.WillRetry)
            {
                _failed = true;
                _failedAt = _clock();
            }
        }

        _log($"Audio problem ({(e.WillRetry ? "retrying" : "session stopped")}): {e.Message}");
        Publish();
    }

    /// <summary>
    /// Looks at the two things outside the session that can leave it with nothing to play: Windows
    /// sending its sound to a device other than the source, and the VB-CABLE capture setting.
    /// </summary>
    private (string SourceLabel, string? OtherDefaultName, bool CableSettingMissing) LookOutside(
        SessionPlan? plan,
        IReadOnlyList<AudioEndpointInfo> endpoints)
    {
        if (plan == null)
        {
            return ("VB-CABLE", null, false);
        }

        AudioEndpointInfo? source = endpoints.FirstOrDefault(e => DeviceClassifier.SameId(e.Id, plan.SourceId));
        if (source == null)
        {
            // The source is not there at all. The session says so itself.
            return ("VB-CABLE", null, false);
        }

        string label = source.IsVirtualCable ? "VB-CABLE" : source.FriendlyName;
        AudioEndpointInfo? defaultDevice = endpoints.FirstOrDefault(e => e.IsDefault);
        string? other = defaultDevice != null && !DeviceClassifier.SameId(defaultDevice.Id, source.Id)
            ? defaultDevice.FriendlyName
            : null;
        bool missing = source.IsVirtualCable && _readLoopback() == LoopbackSwitch.Missing;
        return (label, other, missing);
    }

    private IReadOnlyList<AudioEndpointInfo> ReadEndpoints()
    {
        try
        {
            return _catalogue.GetRenderEndpoints();
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException)
        {
            _log($"Could not list the playback devices: {ex.Message}");
            return [];
        }
    }

    private static int ReadSourceChannels(IAudioSessionHandle session)
    {
        try
        {
            return session.SourceFormat?.Channels.Count ?? 0;
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
    }

    private void Publish()
    {
        bool changed;
        lock (_gate)
        {
            AppStatus status = BuildStatus();
            changed = !Same(status, _status);
            _status = status;
        }

        if (changed)
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private AppStatus BuildStatus()
    {
        var outputs = new List<OutputStatus>();
        if (_plan != null)
        {
            foreach (OutputSpec spec in _plan.Outputs)
            {
                outputs.Add(new OutputStatus(spec.Id, spec.Name, _outputStates.GetValueOrDefault(spec.Id, OutputState.Stopped)));
            }
        }

        AppStateKind kind;
        if (!_settings.Enabled)
        {
            kind = AppStateKind.Disabled;
        }
        else if (_failed)
        {
            kind = AppStateKind.Failed;
        }
        else if (_session == null)
        {
            kind = _problem == PlanProblem.NoSource ? AppStateKind.NoSource : AppStateKind.NeedsSetup;
        }
        else
        {
            kind = _sessionState switch
            {
                SessionState.WaitingForSource => AppStateKind.WaitingForSource,

                // An output that has not reported yet is still starting. Only one that is waiting for
                // its device counts as missing.
                SessionState.Running => outputs.Any(o => o.State == OutputState.WaitingForDevice) ? AppStateKind.Degraded : AppStateKind.Running,
                _ => AppStateKind.Starting,
            };
        }

        return new AppStatus
        {
            Kind = kind,
            Outputs = outputs,
            SourceChannels = _sourceChannels,
            SourceName = _plan?.SourceName ?? "",
            LastError = _lastError,
            SourceLabel = _sourceLabel,
            OtherDefaultName = _otherDefaultName,
            CableSettingMissing = _cableSettingMissing,
        };
    }

    private static bool Same(AppStatus a, AppStatus b) =>
        a.Kind == b.Kind
        && a.SourceChannels == b.SourceChannels
        && a.SourceName == b.SourceName
        && a.LastError == b.LastError
        && a.SourceLabel == b.SourceLabel
        && a.OtherDefaultName == b.OtherDefaultName
        && a.CableSettingMissing == b.CableSettingMissing
        && a.Outputs.SequenceEqual(b.Outputs);
}

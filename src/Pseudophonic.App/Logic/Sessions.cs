using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>Everything needed to start one audio session.</summary>
public sealed record SessionPlan(
    string SourceId,
    string SourceName,
    IReadOnlyList<OutputSpec> Outputs,
    EngineOptions Engine,
    AudioSessionOptions Options)
{
    /// <summary>
    /// True when the other plan would produce the same streams, so a running session need not be restarted.
    /// The volume mode is left out because it can be changed on a running session.
    /// </summary>
    public bool SameSignalPath(SessionPlan? other)
    {
        if (other is null
            || !DeviceClassifier.SameId(SourceId, other.SourceId)
            || Engine != other.Engine
            || Options with { VolumeMode = VolumeMode.Auto } != other.Options with { VolumeMode = VolumeMode.Auto }
            || Outputs.Count != other.Outputs.Count)
        {
            return false;
        }

        for (int i = 0; i < Outputs.Count; i++)
        {
            // Names are only labels, so a renamed device does not force a restart.
            if (Outputs[i] with { Name = "" } != other.Outputs[i] with { Name = "" })
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Why no session can be started.</summary>
public enum PlanProblem
{
    None,

    /// <summary>No output devices have been chosen yet.</summary>
    NoOutputs,

    /// <summary>No source is configured and no virtual cable is installed.</summary>
    NoSource,
}

public sealed record PlanResult(SessionPlan? Plan, PlanProblem Problem);

public static class SessionPlanner
{
    /// <summary>
    /// Turns the saved configuration into a plan. The source is the configured device, or the virtual
    /// cable found among <paramref name="endpoints"/> when none is configured or the configured one is
    /// absent. With a configured source and no cable present there is still a plan: the session waits.
    /// </summary>
    public static PlanResult Build(PseudophonicConfig config, AppSettings settings, IReadOnlyList<AudioEndpointInfo> endpoints)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(endpoints);

        // A configured source that has gone (VB-CABLE gets a new id when it is reinstalled) gives way to
        // whichever cable is present. With no cable present at all, the configured id is kept and waited for.
        AudioEndpointInfo? present = DeviceClassifier.ResolveSource(endpoints, config.SourceDeviceId);
        string? sourceId = present?.Id ?? config.SourceDeviceId;
        string sourceName = present?.FriendlyName ?? "";

        var outputs = new List<OutputSpec>();
        foreach (OutputConfig output in config.Outputs)
        {
            if (!output.Enabled || DeviceClassifier.SameId(output.Id, sourceId))
            {
                continue;
            }

            AudioEndpointInfo? endpoint = endpoints.FirstOrDefault(e => DeviceClassifier.SameId(e.Id, output.Id));

            // Never play back into a virtual cable: if it were the source, the sound would loop.
            if (endpoint != null && !DeviceClassifier.IsOutputCandidate(endpoint))
            {
                continue;
            }

            // Always ask for stereo at the default rate. The session swaps in each device's real rate, and
            // Windows converts the channel count for the rare mono device. Keeping the plan free of device
            // details means a format change in Windows does not look like a change of plan.
            string name = string.IsNullOrWhiteSpace(output.Name) ? endpoint?.FriendlyName ?? output.Id : output.Name;
            outputs.Add(output.ToSpec() with { Name = name });
        }

        if (outputs.Count == 0)
        {
            return new PlanResult(null, PlanProblem.NoOutputs);
        }

        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return new PlanResult(null, PlanProblem.NoSource);
        }

        var plan = new SessionPlan(
            sourceId,
            sourceName,
            outputs,
            config.ResolveOptions(),
            new AudioSessionOptions { VolumeMode = settings.VolumeMode });
        return new PlanResult(plan, PlanProblem.None);
    }
}

/// <summary>A running (or startable) audio session, as the application sees it. Events arrive on thread-pool threads.</summary>
public interface IAudioSessionHandle : IDisposable
{
    event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    event EventHandler<OutputStateChangedEventArgs>? OutputStateChanged;

    event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    SessionState State { get; }

    /// <summary>The captured format, or null while the source is not open.</summary>
    SourceFormat? SourceFormat { get; }

    VolumeMode VolumeMode { get; set; }

    void Start();

    void Stop();

    void PlayAlignmentClick(double levelDb = -12);

    SessionDiagnostics GetDiagnostics();
}

public interface IAudioSessionFactory
{
    /// <summary>Creates a session that has not been started. Throws <see cref="ArgumentException"/> for a plan the audio layer rejects.</summary>
    IAudioSessionHandle Create(SessionPlan plan);
}

/// <summary>Test sounds and measurements that talk to a device directly, outside any session.</summary>
public interface IAudioTools
{
    /// <summary>Plays a short tone on one device so the user can tell which it is.</summary>
    Task PlayToneAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>Runs the volume check. Blocks for about two seconds, so call it from a worker thread.</summary>
    VolumeCalibrationResult RunVolumeCheck(string sourceDeviceId, CancellationToken cancellationToken = default);
}

/// <summary>The real session, backed by WASAPI.</summary>
public sealed class WasapiSessionFactory : IAudioSessionFactory
{
    public IAudioSessionHandle Create(SessionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new Handle(new AudioSession(plan.SourceId, plan.Outputs, plan.Engine, new SyncEngineFactory(), plan.Options));
    }

    private sealed class Handle : IAudioSessionHandle
    {
        private readonly AudioSession _session;

        public Handle(AudioSession session)
        {
            _session = session;
        }

        public event EventHandler<SessionStateChangedEventArgs>? StateChanged
        {
            add => _session.StateChanged += value;
            remove => _session.StateChanged -= value;
        }

        public event EventHandler<OutputStateChangedEventArgs>? OutputStateChanged
        {
            add => _session.OutputStateChanged += value;
            remove => _session.OutputStateChanged -= value;
        }

        public event EventHandler<SessionErrorEventArgs>? ErrorOccurred
        {
            add => _session.ErrorOccurred += value;
            remove => _session.ErrorOccurred -= value;
        }

        public SessionState State => _session.State;

        public SourceFormat? SourceFormat => _session.SourceFormat;

        public VolumeMode VolumeMode
        {
            get => _session.VolumeMode;
            set => _session.VolumeMode = value;
        }

        public void Start() => _session.Start();

        public void Stop() => _session.Stop();

        public void PlayAlignmentClick(double levelDb = -12) => _session.PlayAlignmentClick(levelDb);

        public SessionDiagnostics GetDiagnostics() => _session.GetDiagnostics();

        public void Dispose() => _session.Dispose();
    }
}

/// <summary>The real test sounds.</summary>
public sealed class WasapiAudioTools : IAudioTools
{
    public Task PlayToneAsync(string deviceId, CancellationToken cancellationToken = default) =>
        TestTonePlayer.PlayAsync(deviceId, TestSignal.DefaultTone with { Repeat = 2, GapMs = 250, DurationMs = 400 }, null, cancellationToken);

    public VolumeCalibrationResult RunVolumeCheck(string sourceDeviceId, CancellationToken cancellationToken = default) =>
        VolumeCalibration.Run(sourceDeviceId, cancellationToken);
}

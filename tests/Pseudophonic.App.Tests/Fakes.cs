using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App.Tests;

internal static class Devices
{
    public const string CableId = "{cable}";
    public const string Cable16Id = "{cable16}";

    public static AudioEndpointInfo Cable(int channels = 6, bool isDefault = true, string name = "Speakers (VB-Audio Virtual Cable)") => new()
    {
        Id = CableId,
        FriendlyName = name,
        Description = name.Split(" (")[0],
        InterfaceName = "VB-Audio Virtual Cable",
        FormFactor = EndpointFormFactor.Speakers,
        Channels = channels,
        SampleRate = 48000,
        IsDefault = isDefault,
        IsVirtualCable = true,
    };

    public static AudioEndpointInfo Cable16() => new()
    {
        Id = Cable16Id,
        FriendlyName = "CABLE In 16 Ch (VB-Audio Virtual Cable)",
        Description = "CABLE In 16 Ch",
        InterfaceName = "VB-Audio Virtual Cable",
        FormFactor = EndpointFormFactor.Speakers,
        Channels = 16,
        SampleRate = 48000,
        IsVirtualCable = true,
    };

    public static AudioEndpointInfo Monitor(string id, string model = "AOC I2757") => new()
    {
        Id = id,
        FriendlyName = $"{model} (NVIDIA High Definition Audio)",
        Description = model,
        InterfaceName = "NVIDIA High Definition Audio",
        FormFactor = EndpointFormFactor.DigitalAudioDisplayDevice,
        Channels = 2,
        SampleRate = 48000,
    };

    public static AudioEndpointInfo Headphones(string id = "{phones}", bool isDefault = false) => new()
    {
        Id = id,
        FriendlyName = "Headphones (Realtek(R) Audio)",
        Description = "Headphones",
        InterfaceName = "Realtek(R) Audio",
        FormFactor = EndpointFormFactor.Headphones,
        Channels = 2,
        SampleRate = 48000,
        IsDefault = isDefault,
    };

    /// <summary>The primary user's PC: VB-CABLE (both devices), three identical monitors and a headset.</summary>
    public static List<AudioEndpointInfo> ThreeMonitorRig() =>
        [Cable(), Cable16(), Monitor("{m1}"), Monitor("{m2}"), Monitor("{m3}"), Headphones()];

    public static PseudophonicConfig ThreeMonitorConfig() => new()
    {
        Outputs = new LayoutEditor(
        [
            new LayoutItem { Id = "{m1}", Name = "Left" },
            new LayoutItem { Id = "{m2}", Name = "Middle" },
            new LayoutItem { Id = "{m3}", Name = "Right" },
        ]).ToOutputs(),
    };
}

internal sealed class FakeCatalogue : IAudioDeviceCatalogue
{
    public List<AudioEndpointInfo> Endpoints { get; set; } = [];

    public Exception? Failure { get; set; }

    public bool Disposed { get; private set; }

    public event EventHandler<DeviceChangedEventArgs>? DevicesChanged;

    public IReadOnlyList<AudioEndpointInfo> GetRenderEndpoints() => Failure != null ? throw Failure : [.. Endpoints];

    public AudioEndpointInfo? FindVirtualCable() => Endpoints.FirstOrDefault(e => e.IsVirtualCable);

    public void RaiseChanged() => DevicesChanged?.Invoke(this, new DeviceChangedEventArgs(DeviceChangeKind.StateChanged, null));

    public void Dispose() => Disposed = true;
}

internal sealed class FakeSession : IAudioSessionHandle
{
    public FakeSession(SessionPlan plan)
    {
        Plan = plan;
        VolumeMode = plan.Options.VolumeMode;
    }

    public SessionPlan Plan { get; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public event EventHandler<OutputStateChangedEventArgs>? OutputStateChanged;

    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public SessionState State { get; private set; } = SessionState.Stopped;

    public SourceFormat? SourceFormat { get; set; }

    public VolumeMode VolumeMode { get; set; }

    public bool Started { get; private set; }

    public bool Disposed { get; private set; }

    public int Clicks { get; private set; }

    public void Start()
    {
        Started = true;
        Raise(SessionState.Starting);
    }

    public void Stop() => State = SessionState.Stopped;

    public void PlayAlignmentClick(double levelDb = -12) => Clicks++;

    public SessionDiagnostics GetDiagnostics() => new()
    {
        State = State,
        Source = new SourceDiagnostics { DeviceId = Plan.SourceId, Name = Plan.SourceName, Channels = SourceFormat?.Channels.Count ?? 0, SampleRate = SourceFormat?.SampleRate ?? 0 },
        Outputs = [.. Plan.Outputs.Select(o => new OutputDiagnostics { DeviceId = o.Id, Name = o.Name, State = OutputState.Running })],
    };

    public void Dispose()
    {
        Disposed = true;
        State = SessionState.Stopped;
    }

    public void Raise(SessionState state)
    {
        State = state;
        StateChanged?.Invoke(this, new SessionStateChangedEventArgs(state));
    }

    public void RaiseOutput(string id, OutputState state) =>
        OutputStateChanged?.Invoke(this, new OutputStateChangedEventArgs(id, Plan.Outputs.First(o => o.Id == id).Name, state));

    public void RaiseError(string message, bool willRetry)
    {
        if (!willRetry)
        {
            State = SessionState.Stopped;
        }

        ErrorOccurred?.Invoke(this, new SessionErrorEventArgs(null, message, 0, willRetry));
    }

    /// <summary>Everything comes up: 5.1 source (or the given channel count) and every output playing.</summary>
    public void RunAll(int sourceChannels = 6)
    {
        SourceFormat = new SourceFormat(48000, [.. Enumerable.Repeat(Speaker.FrontLeft, sourceChannels)]);
        Raise(SessionState.Running);
        foreach (OutputSpec output in Plan.Outputs)
        {
            RaiseOutput(output.Id, OutputState.Running);
        }
    }
}

internal sealed class FakeSessionFactory : IAudioSessionFactory
{
    public List<FakeSession> Created { get; } = [];

    public Exception? Failure { get; set; }

    public FakeSession Last => Created[^1];

    public IAudioSessionHandle Create(SessionPlan plan)
    {
        if (Failure != null)
        {
            throw Failure;
        }

        var session = new FakeSession(plan);
        Created.Add(session);
        return session;
    }
}

internal sealed class FakeRunKeys : IRunKeyStore
{
    public string? Machine { get; set; }

    public string? User { get; set; }

    public bool Locked { get; set; }

    public string? GetMachineValue(string name) => Machine;

    public string? GetUserValue(string name) => User;

    public void SetUserValue(string name, string value)
    {
        if (Locked)
        {
            throw new UnauthorizedAccessException();
        }

        User = value;
    }

    public void DeleteUserValue(string name)
    {
        if (Locked)
        {
            throw new UnauthorizedAccessException();
        }

        User = null;
    }
}

internal sealed class FakeClock
{
    public DateTime Now { get; set; } = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public DateTime Read() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pseudophonic-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

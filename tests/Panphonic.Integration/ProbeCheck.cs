using Panphonic.Audio.Windows;
using Panphonic.Core;

namespace Panphonic.Integration;

/// <summary>
/// Small, separately selectable experiments for finding out which combination of devices and streams
/// a machine cannot cope with. The variant comes from the PANPHONIC_INTEGRATION_VARIANT variable.
/// Not part of the normal run.
/// </summary>
internal static class ProbeCheck
{
    public static void Run(Ctx c)
    {
        string variant = Environment.GetEnvironmentVariable("PANPHONIC_INTEGRATION_VARIANT") ?? "";
        TestDevices? d = TestDevices.Resolve(c, 3);
        if (d == null)
        {
            return;
        }
        AudioEndpointInfo? cable16 = d.All.FirstOrDefault(e => e.FriendlyName.Contains("16 Ch", StringComparison.OrdinalIgnoreCase));
        c.Log($"  variant '{variant}'");
        switch (variant)
        {
            case "tones2":
                Tones(c, d.Screams.Take(2).ToList());
                break;
            case "tones3":
                Tones(c, d.Screams.Take(3).ToList());
                break;
            case "tone3only":
                Tones(c, [d.Screams[2]]);
                break;
            case "tones13":
                Tones(c, [d.Screams[0], d.Screams[2]]);
                break;
            case "tones23":
                Tones(c, [d.Screams[1], d.Screams[2]]);
                break;
            case "tones3-staggered":
                Tones(c, d.Screams.Take(3).ToList(), staggerMs: 1500);
                break;
            case "keepalive3":
                KeepAlive(c, d.Screams.Take(3).ToList());
                break;
            case "session1":
                Session(c, d, [d.Screams[0]]);
                break;
            case "session2":
                Session(c, d, [d.Screams[0], d.Screams[1]]);
                break;
            case "session3":
                Session(c, d, d.Screams.Take(3).ToList());
                break;
            case "session-cable16":
                if (cable16 == null)
                {
                    c.Skip("probe", "no 16-channel cable endpoint");
                    return;
                }
                Session(c, d, [cable16]);
                break;
            case "session-mixed":
                if (cable16 == null)
                {
                    c.Skip("probe", "no 16-channel cable endpoint");
                    return;
                }
                Session(c, d, [d.Screams[0], cable16]);
                break;
            default:
                c.Skip("probe", $"unknown variant '{variant}'");
                break;
        }
    }

    private static void Tones(Ctx c, List<AudioEndpointInfo> targets, int staggerMs = 0)
    {
        List<Task> tasks = new();
        foreach (AudioEndpointInfo target in targets)
        {
            tasks.Add(TestTonePlayer.PlayAsync(target.Id, new TestSignal { FrequencyHz = 440, DurationMs = 6000, LevelDb = -20 }));
            Thread.Sleep(staggerMs);
        }
        Task.WaitAll(tasks.ToArray());
        c.Pass("probe", $"played a 6 s tone on {targets.Count} devices at once (starts {staggerMs} ms apart): {string.Join(", ", targets.Select(t => t.FriendlyName))}");
    }

    private static void KeepAlive(Ctx c, List<AudioEndpointInfo> targets)
    {
        List<LoopbackRecorder> recorders = targets.Select(t => LoopbackRecorder.Start(t.Id, t.FriendlyName)).ToList();
        Thread.Sleep(5000);
        foreach (LoopbackRecorder recorder in recorders)
        {
            recorder.Stop();
            c.Log("  " + recorder.Describe());
        }
        c.Pass("probe", $"silent keep-alive streams and loopback capture on {targets.Count} devices at once for 5 s");
    }

    private static void Session(Ctx c, TestDevices d, IReadOnlyList<AudioEndpointInfo> outputs)
    {
        IReadOnlyList<(double AzimuthDegrees, double WidthDegrees)> places = OutputLayout.Arrange(outputs.Count);
        OutputSpec[] specs = outputs.Select((e, i) => new OutputSpec
        {
            Id = e.Id,
            Name = $"out{i} ({e.FriendlyName})",
            AzimuthDegrees = places[i].AzimuthDegrees,
            WidthDegrees = places[i].WidthDegrees,
            SampleRate = e.SampleRate > 0 ? e.SampleRate : 48000,
            Channels = 2,
        }).ToArray();
        using SessionRun run = new(c, d.Cable.Id, specs, new EngineOptions());
        c.Log("  starting");
        run.Session.Start();
        for (int i = 0; i < 16; i++)
        {
            Thread.Sleep(500);
            SessionDiagnostics s = run.Session.GetDiagnostics();
            c.Log($"  t+{(i + 1) * 500} ms: session {s.State}, outputs {string.Join("/", s.Outputs.Select(o => $"{o.State} written {o.FramesWritten} wakeups {o.Wakeups}"))}, capture packets {s.Source.Packets}");
        }
        SessionDiagnostics end = run.Session.GetDiagnostics();
        c.Log(DiagnosticsFormatter.Format(end));
        c.Log("  stopping");
        run.Session.Stop();
        c.Require("probe", end.State == SessionState.Running && end.Outputs.All(o => o.State == OutputState.Running),
            $"session on {string.Join(", ", outputs.Select(o => o.FriendlyName))} for 8 s: {end.State}, outputs {string.Join("/", end.Outputs.Select(o => o.State))}, errors: {run.ErrorText}");
    }
}

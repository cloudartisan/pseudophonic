using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.Integration;

/// <summary>
/// Small, separately selectable experiments for finding out which combination of devices and streams
/// a machine cannot cope with. The variant comes from the AUDIO_INTEGRATION_VARIANT variable.
/// Not part of the normal run: name it with "--only probe". These probes are what showed that several
/// Scream devices cannot play at once unless the driver's network sending is switched off.
/// </summary>
internal static class ProbeCheck
{
    public static void Run(Ctx c)
    {
        string variant = Environment.GetEnvironmentVariable("AUDIO_INTEGRATION_VARIANT") ?? "";
        TestDevices? d = TestDevices.Resolve(c, 1);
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
                Session(c, d.Cable, [d.Screams[0]]);
                break;
            case "session2":
                Session(c, d.Cable, [d.Screams[0], d.Screams[1]]);
                break;
            case "session3":
                Session(c, d.Cable, d.Screams.Take(3).ToList());
                break;
            case "scream3-long":
                Session(c, d.Cable, d.Screams.Take(3).ToList(), seconds: 25, record: true);
                break;
            case "scream2-long":
                Session(c, d.Cable, [d.Screams[0], d.Screams[1]], seconds: 25, record: true);
                break;
            case "vb-mixed":
            case "vb-pure":
            {
                List<AudioEndpointInfo> cables = d.All
                    .Where(e => e.IsVirtualCable && !e.FriendlyName.Contains("16 Ch", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e => TestDevices.InstanceNumber(e.FriendlyName))
                    .ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                c.Log("  cables: " + string.Join(", ", cables.Select(e => e.FriendlyName)));
                int needed = variant == "vb-mixed" ? 3 : 4;
                if (cables.Count < needed)
                {
                    c.Fail("probe", $"needs {needed} cable instances, found {cables.Count}: {string.Join(", ", d.All.Select(e => e.FriendlyName))}");
                    return;
                }
                List<AudioEndpointInfo> outputs = variant == "vb-mixed"
                    ? [d.Screams[0], cables[1], cables[2]]
                    : [cables[1], cables[2], cables[3]];
                Session(c, cables[0], outputs, seconds: 25, record: true);
                break;
            }
            case "session-cable16":
                if (cable16 == null)
                {
                    c.Skip("probe", "no 16-channel cable endpoint");
                    return;
                }
                Session(c, d.Cable, [cable16]);
                break;
            case "session-mixed":
                if (cable16 == null)
                {
                    c.Skip("probe", "no 16-channel cable endpoint");
                    return;
                }
                Session(c, d.Cable, [d.Screams[0], cable16]);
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

    private static void Session(Ctx c, AudioEndpointInfo sourceDevice, IReadOnlyList<AudioEndpointInfo> outputs, int seconds = 8, bool record = false)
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
        c.Log($"  source {sourceDevice.FriendlyName}; outputs {string.Join(", ", outputs.Select(o => o.FriendlyName))}");
        List<LoopbackRecorder> recorders = new();
        try
        {
            if (record)
            {
                recorders.AddRange(outputs.Select((o, i) => LoopbackRecorder.Start(o.Id, $"out{i}")));
            }
            using SessionRun run = new(c, sourceDevice.Id, specs, new EngineOptions());
            c.Log("  starting");
            run.Session.Start();
            List<string> levels = new();
            for (int i = 0; i < seconds * 2; i++)
            {
                Thread.Sleep(500);
                SessionDiagnostics s = run.Session.GetDiagnostics();
                c.Log($"  t+{(i + 1) * 500} ms: session {s.State}, outputs {string.Join("/", s.Outputs.Select(o => $"{o.State} written {o.FramesWritten} wakeups {o.Wakeups}"))}, capture packets {s.Source.Packets}");
                if (record && i % 6 == 5)
                {
                    long from = Clock.NowHns();
                    TestTonePlayer.Play(sourceDevice.Id, new TestSignal { FrequencyHz = 440, DurationMs = 400, LevelDb = -12 });
                    Thread.Sleep(300);
                    long to = Clock.NowHns();
                    string line = string.Join(" / ", recorders.Select(r => Fmt.Db(r.TotalDb(from, to))));
                    levels.Add(line);
                    c.Log($"  tone into the source, level on the outputs: {line}");
                }
            }
            SessionDiagnostics end = run.Session.GetDiagnostics();
            c.Log(DiagnosticsFormatter.Format(end));
            c.Log("  stopping");
            run.Session.Stop();
            c.Require("probe", end.State == SessionState.Running && end.Outputs.All(o => o.State == OutputState.Running),
                $"session on {string.Join(", ", outputs.Select(o => o.FriendlyName))} for {seconds} s: {end.State}, outputs {string.Join("/", end.Outputs.Select(o => o.State))}, underruns {string.Join("/", end.Outputs.Select(o => o.Engine?.Underruns ?? 0))}, tone levels {string.Join("; ", levels)}, errors: {run.ErrorText}");
        }
        finally
        {
            foreach (LoopbackRecorder recorder in recorders)
            {
                recorder.Stop();
                c.Log("  " + recorder.Describe());
            }
        }
    }
}

using System.Collections.Concurrent;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.Integration;

/// <summary>A running session with its events logged and its errors collected.</summary>
internal sealed class SessionRun : IDisposable
{
    private readonly Ctx _c;

    public SessionRun(Ctx c, string sourceId, IReadOnlyList<OutputSpec> outputs, EngineOptions engineOptions, AudioSessionOptions? options = null)
    {
        _c = c;
        if (options == null && Environment.GetEnvironmentVariable("AUDIO_INTEGRATION_MMCSS") == "0")
        {
            // Diagnostic switch: run the audio threads at normal priority.
            options = new AudioSessionOptions { UseMmcss = false };
            c.Log("  MMCSS registration is switched off for this run");
        }
        Session = new AudioSession(sourceId, outputs, engineOptions, new SyncEngineFactory(), options);
        Session.StateChanged += (_, e) => c.Log($"  session: {e.State}");
        Session.OutputStateChanged += (_, e) => c.Log($"  output '{e.Name}': {e.State}");
        Session.ErrorOccurred += (_, e) =>
        {
            c.Log($"  session error{(e.WillRetry ? " (will retry)" : " (fatal)")}: {e.Message} [0x{unchecked((uint)e.HResult):X8}]");
            Errors.Enqueue(e);
            if (CriticalErrors.IsCritical(e.HResult))
            {
                CriticalErrors.Record($"session error 0x{unchecked((uint)e.HResult):X8}: {e.Message}");
            }
        };
    }

    public AudioSession Session { get; }

    public ConcurrentQueue<SessionErrorEventArgs> Errors { get; } = new();

    public string ErrorText => Errors.IsEmpty ? "none" : string.Join("; ", Errors.Select(e => e.Message).Distinct().Take(4));

    /// <summary>Starts the session and requires it and every output to reach Running.</summary>
    public bool StartAndWait(string prefix, int timeoutMs = 15_000)
    {
        long begin = Clock.NowHns();
        Session.Start();
        bool running = _c.WaitUntil(() => Session.State == SessionState.Running, timeoutMs);
        double sessionMs = Clock.Ms(Clock.NowHns() - begin);
        if (!_c.Require(prefix + "session reaches Running", running, running ? $"after {Fmt.N(sessionMs, "F0")} ms" : $"state {Session.State} after {timeoutMs} ms; errors: {ErrorText}"))
        {
            return false;
        }
        bool outputs = _c.WaitUntil(() => Session.GetDiagnostics().Outputs.All(o => o.State == OutputState.Running), timeoutMs);
        SessionDiagnostics d = Session.GetDiagnostics();
        return _c.Require(prefix + "every output Running", outputs,
            string.Join("; ", d.Outputs.Select(o => $"{Short(o.Name)}: {o.State}{(o.LastError != null ? " (" + o.LastError + ")" : "")}")) + $"; after {Fmt.N(Clock.Ms(Clock.NowHns() - begin), "F0")} ms");
    }

    public static string Short(string name)
    {
        int space = name.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? name[..space] : name;
    }

    public void Dispose() => Session.Dispose();
}

internal static class SessionChecks
{
    private static string[] Positions => TestConfig.Positions;

    public static OutputSpec[] BuildOutputs(TestDevices d)
    {
        IReadOnlyList<(double AzimuthDegrees, double WidthDegrees)> places = OutputLayout.Arrange(TestConfig.Outputs);
        return d.Screams.Take(TestConfig.Outputs).Select((e, i) => new OutputSpec
        {
            Id = e.Id,
            Name = $"{Positions[i]} ({e.FriendlyName})",
            AzimuthDegrees = places[i].AzimuthDegrees,
            WidthDegrees = places[i].WidthDegrees,
            SampleRate = e.SampleRate > 0 ? e.SampleRate : 48000,
            Channels = 2,
        }).ToArray();
    }

    private sealed record ToneTest(string Label, int? Channel, int[] SourceChannels, double Frequency, int ExpectedOutput);

    /// <summary>
    /// Checks 4 to 6 (and their 5.1 repeat): a full session from the cable to the three Scream outputs,
    /// with directional tones, silence, alignment clicks and half a minute of statistics.
    /// </summary>
    public static void Scenario(Ctx c, bool surround)
    {
        string p = surround ? "5.1: " : "";
        string tag = surround ? "surround" : "stereo";
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        int expectedChannels = surround ? 6 : 2;
        if (d.Cable.Channels != expectedChannels)
        {
            c.Fail(p + "source format", $"'{d.Cable.FriendlyName}' mixes {d.Cable.Channels} channels (mask 0x{d.Cable.ChannelMask:X}), this scenario needs {expectedChannels}");
            return;
        }

        OutputSpec[] specs = BuildOutputs(d);
        EngineOptions engineOptions = new();
        List<LoopbackRecorder> recorders = new();
        LoopbackRecorder? source = null;
        SessionDiagnostics? last = null;
        try
        {
            for (int i = 0; i < specs.Length; i++)
            {
                recorders.Add(LoopbackRecorder.Start(specs[i].Id, Positions[i]));
            }
            source = LoopbackRecorder.Start(d.Cable.Id, "source");

            using SessionRun run = new(c, d.Cable.Id, specs, engineOptions);
            if (!run.StartAndWait(p))
            {
                c.WriteArtefact($"{tag}-diagnostics.txt", DiagnosticsFormatter.Format(run.Session.GetDiagnostics()));
                return;
            }
            Thread.Sleep(2500);

            SessionDiagnostics begin = run.Session.GetDiagnostics();
            SourceFormat? format = run.Session.SourceFormat;
            bool maskOk = !surround || begin.Source.ChannelMask is 0x3F or 0x60F;
            c.Require(p + "source format", format != null && format.Channels.Count == expectedChannels && maskOk,
                $"{begin.Source.MixFormat}; layout {string.Join(",", begin.Source.Layout)}; capture {(begin.Source.EventDriven ? "event-driven" : "polled")}; outputs at {string.Join("/", run.Session.EffectiveOutputs.Select(o => o.SampleRate))} Hz");
            if (format == null)
            {
                return;
            }
            MixMatrix matrix = MixMatrixBuilder.Build(format, run.Session.EffectiveOutputs, engineOptions);

            // ---- Check 4: direction ----
            // With two outputs there is no middle one: centred sound is only compared with the mix matrix.
            int right = specs.Length - 1;
            int middle = specs.Length == 3 ? 1 : -1;
            ToneTest[] tests = surround
                ?
                [
                    new("front left", 0, [0], 440, 0),
                    new("front right", 1, [1], 550, right),
                    new("front centre", 2, [2], 660, middle),
                    new("LFE", 3, [3], 110, -1),
                    new("surround left", 4, [4], 770, -1),
                    new("surround right", 5, [5], 880, -1),
                ]
                :
                [
                    new("left channel", 0, [0], 440, 0),
                    new("right channel", 1, [1], 550, right),
                    new("both channels (centre-panned)", null, [0, 1], 660, middle),
                ];
            foreach (ToneTest test in tests)
            {
                DirectionTest(c, p, test, d.Cable.Id, recorders, matrix);
            }

            // ---- Check 4: nothing playing ----
            SessionDiagnostics quietStart = run.Session.GetDiagnostics();
            long quietFrom = Clock.NowHns();
            Thread.Sleep(4000);
            SessionDiagnostics quietEnd = run.Session.GetDiagnostics();
            long quietTo = Clock.NowHns();
            double wallSeconds = (quietTo - quietFrom) / 1e7;
            double capturedSeconds = (quietEnd.Source.Frames - quietStart.Source.Frames) / (double)Math.Max(1, quietEnd.Source.SampleRate);
            long quietPackets = quietEnd.Source.Packets - quietStart.Source.Packets;
            long quietSilent = quietEnd.Source.SilentPackets - quietStart.Source.SilentPackets;
            c.Require(p + "capture keeps flowing with nothing playing", capturedSeconds > wallSeconds * 0.9 && capturedSeconds < wallSeconds * 1.1,
                $"{Fmt.N(capturedSeconds, "F2")} s of audio captured in {Fmt.N(wallSeconds, "F2")} s: {quietPackets} packets, {quietSilent} flagged silent; longest gap so far {Fmt.N(quietEnd.Source.LongestGapMs)} ms");
            long[] quietUnderruns = Deltas(quietStart, quietEnd, o => o.Engine?.Underruns ?? 0);
            double[] quietLevels = recorders.Select(r => r.TotalDb(quietFrom + 5_000_000, quietTo)).ToArray();
            c.Soft(p + "no underruns with nothing playing", quietUnderruns.All(u => u == 0),
                $"new underruns {TestConfig.Label}: {string.Join("/", quietUnderruns)}; output level {string.Join("/", quietLevels.Select(Fmt.Db))}");

            // ---- Check 5: alignment ----
            Alignment(c, p, run, d.Cable.Id, recorders, source);

            // ---- Check 6: statistics after half a minute ----
            SessionDiagnostics mid = run.Session.GetDiagnostics();
            Thread.Sleep(10_000);
            c.WaitUntil(() => run.Session.GetDiagnostics().Uptime.TotalSeconds >= 34, 40_000, 250);
            SessionDiagnostics end = run.Session.GetDiagnostics();
            last = end;
            LongRunStats(c, p, engineOptions, mid, end, run);

            run.Session.Stop();
            c.Require(p + "session stops", run.Session.State == SessionState.Stopped, $"state {run.Session.State}");
        }
        finally
        {
            foreach (LoopbackRecorder recorder in recorders.Append(source!).Where(r => r != null))
            {
                recorder.Stop();
                c.Log("  " + recorder.Describe());
                if (recorder.Failure != null)
                {
                    c.Fail(p + $"recorder '{recorder.Name}'", recorder.Failure.Message);
                }
                try
                {
                    recorder.WriteWav(c.ArtefactPath($"{tag}-{recorder.Name}.wav"));
                }
                catch (Exception ex)
                {
                    c.Log($"  could not save the recording of {recorder.Name}: {ex.Message}");
                }
            }
            if (last != null)
            {
                c.WriteArtefact($"{tag}-diagnostics.txt", DiagnosticsFormatter.Format(last));
            }
        }
    }

    private static void DirectionTest(Ctx c, string p, ToneTest test, string sourceId, List<LoopbackRecorder> recorders, MixMatrix matrix)
    {
        const double ToneMs = 700;
        const double LevelDb = -12;
        long from = Clock.NowHns();
        TestTonePlayer.Play(sourceId, new TestSignal { FrequencyHz = test.Frequency, DurationMs = ToneMs, LevelDb = LevelDb }, test.Channel);
        Thread.Sleep(350);
        long to = Clock.NowHns();

        double[] measured = recorders.Select(r => r.TotalDb(from, to)).ToArray();
        // What the mix matrix says each device should receive. The same tone on several source channels
        // adds in amplitude on each loudspeaker before the loudspeakers' powers are summed.
        double[] predicted = new double[recorders.Count];
        double windowDb = 10 * Math.Log10(ToneMs / Clock.Ms(to - from));
        for (int output = 0; output < predicted.Length; output++)
        {
            double power = 0;
            for (int channel = 0; channel < 2; channel++)
            {
                double amplitude = 0;
                foreach (int sourceChannel in test.SourceChannels)
                {
                    amplitude += matrix[matrix.SpeakerIndex(output, channel), sourceChannel];
                }
                power += amplitude * amplitude;
            }
            predicted[output] = power <= 1e-12 ? -200 : (10 * Math.Log10(power)) + LevelDb - 3.01 + windowDb;
        }

        int loudest = Array.IndexOf(measured, measured.Max());
        string detail = $"measured {TestConfig.Label} {string.Join(" / ", measured.Select(Fmt.Db))}; mix matrix predicts {string.Join(" / ", predicted.Select(Fmt.Db))}";
        if (test.ExpectedOutput >= 0)
        {
            double margin = measured[test.ExpectedOutput] - measured.Where((_, i) => i != test.ExpectedOutput).Max();
            c.Require(p + $"{test.Label} is loudest on the {Positions[test.ExpectedOutput]} output",
                loudest == test.ExpectedOutput && measured[test.ExpectedOutput] > -60 && margin > 0.5,
                $"{detail}; margin {Fmt.N(margin)} dB");
        }

        double worst = 0;
        bool leak = false;
        for (int i = 0; i < measured.Length; i++)
        {
            if (predicted[i] > -100)
            {
                worst = Math.Max(worst, Math.Abs(measured[i] - predicted[i]));
            }
            else if (measured[i] > -80)
            {
                leak = true;
            }
        }
        c.Soft(p + $"{test.Label}: levels match the mix matrix", worst <= 2.5 && !leak,
            $"{detail}; largest deviation {Fmt.N(worst)} dB{(leak ? "; sound on an output that should be silent" : "")}");
    }

    private static void Alignment(Ctx c, string p, SessionRun run, string sourceId, List<LoopbackRecorder> recorders, LoopbackRecorder source)
    {
        // Every recording has to be read on the same time base, or the difference between the two
        // bases (some tens of milliseconds) shows up as a difference between the outputs.
        bool stamps = recorders.Append(source).All(r => r.UsesDeviceTimestamps);
        List<double> spreads = new();
        List<string> lines = new();
        int missed = 0;
        for (int k = 0; k < 6; k++)
        {
            long at = Clock.NowHns();
            run.Session.PlayAlignmentClick(-6);
            Thread.Sleep(700);
            long?[] arrivals = recorders.Select(r => r.FirstArrival(at, at + 6_000_000, deviceStamps: stamps)).ToArray();
            if (arrivals.Any(a => a == null))
            {
                missed++;
                lines.Add("missed on " + string.Join(",", arrivals.Select((a, i) => a == null ? Positions[i] : null).Where(s => s != null)));
                continue;
            }
            long first = arrivals.Min()!.Value;
            long lastArrival = arrivals.Max()!.Value;
            spreads.Add(Clock.Ms(lastArrival - first));
            lines.Add(string.Join("/", arrivals.Select(a => "+" + Fmt.N(Clock.Ms(a!.Value - first), "F2"))) + $" (first {Fmt.N(Clock.Ms(first - at), "F0")} ms after the request)");
        }
        string timeBase = stamps ? "device packet stamps" : "packet arrival times (coarser)";
        if (spreads.Count == 0)
        {
            c.Warn(p + "inter-output alignment", $"no click was seen on all three outputs: {string.Join("; ", lines)}");
        }
        else
        {
            spreads.Sort();
            c.Soft(p + "inter-output alignment", missed == 0 && spreads[^1] <= 30,
                $"spread of first arrival over {spreads.Count} clicks: median {Fmt.N(spreads[spreads.Count / 2], "F2")} ms, max {Fmt.N(spreads[^1], "F2")} ms (soft bound 30 ms); left/middle/right offsets per click: {string.Join("; ", lines)}; measured from {timeBase} of loopback captures, so it covers Pseudophonic and the Windows mixer but not the devices themselves");
        }

        // Latency through the whole path: a click played into the source, seen at the source and at each output.
        List<string> latencies = new();
        for (int k = 0; k < 3; k++)
        {
            long at = Clock.NowHns();
            TestTonePlayer.Play(sourceId, new TestSignal { Kind = TestSignalKind.Click, LevelDb = -6, Repeat = 1 });
            Thread.Sleep(400);
            long to = Clock.NowHns();
            long? atSource = source.FirstArrival(at, to, deviceStamps: stamps);
            long?[] arrivals = recorders.Select(r => r.FirstArrival(at, to, deviceStamps: stamps)).ToArray();
            if (atSource == null || arrivals.Any(a => a == null))
            {
                latencies.Add("not seen everywhere");
                continue;
            }
            latencies.Add(string.Join("/", arrivals.Select(a => Fmt.N(Clock.Ms(a!.Value - atSource.Value), "F1"))));
        }
        c.Info(p + "latency source to outputs", $"{TestConfig.Label} in ms, three clicks, by {timeBase}: {string.Join("; ", latencies)} (engine target buffer {Fmt.N(new EngineOptions().TargetBufferMs, "F0")} ms plus a {Fmt.N(new AudioSessionOptions().RenderBufferMs, "F0")} ms device buffer)");
    }

    private static void LongRunStats(Ctx c, string p, EngineOptions options, SessionDiagnostics mid, SessionDiagnostics end, SessionRun run)
    {
        double window = (end.Uptime - mid.Uptime).TotalSeconds;
        List<string> clocks = new();
        List<double> ppms = new();
        bool allMeasured = end.Source.MeasuredRateHz != null;
        clocks.Add($"source {(end.Source.MeasuredRateHz is { } sr ? Fmt.N(sr, "F2") + " Hz (" + Fmt.N(end.Source.ClockOffsetPpm ?? 0, "F0") + " ppm)" : "not measured")}");
        foreach (OutputDiagnostics o in end.Outputs)
        {
            if (o.MeasuredRateHz is { } rate && o.ClockOffsetPpm is { } ppm)
            {
                ppms.Add(ppm);
                clocks.Add($"{SessionRun.Short(o.Name)} {Fmt.N(rate, "F2")} Hz ({Fmt.N(ppm, "F0")} ppm over {Fmt.N(o.ClockObservedSeconds, "F0")} s; engine drift estimate {Fmt.N(o.Engine?.EstimatedDriftPpm ?? 0, "F0")} ppm, rate ratio {Fmt.N(o.Engine?.RateRatio ?? 0, "F6")})");
            }
            else
            {
                allMeasured = false;
                clocks.Add($"{SessionRun.Short(o.Name)} not measured (clock frequency {o.ClockFrequency}, observed {Fmt.N(o.ClockObservedSeconds, "F0")} s)");
            }
        }
        double spread = ppms.Count > 1 ? ppms.Max() - ppms.Min() : 0;
        c.Soft(p + "clock measurement", allMeasured && ppms.All(v => Math.Abs(v) < 2000),
            $"after {Fmt.N(end.Uptime.TotalSeconds, "F0")} s: {string.Join("; ", clocks)}; spread between outputs {Fmt.N(spread, "F0")} ppm");

        double target = options.TargetBufferMs;
        double[] buffered = end.Outputs.Select(o => o.Engine?.BufferedMs ?? double.NaN).ToArray();
        c.Soft(p + "buffer near target", buffered.All(b => b >= target * 0.5 && b <= target * 1.5),
            $"engine buffered {TestConfig.Label} {string.Join(" / ", buffered.Select(b => Fmt.N(b)))} ms, target {Fmt.N(target, "F0")} ms; device buffers {string.Join("/", end.Outputs.Select(o => Fmt.N(o.BufferMs)))} ms, stream latency {string.Join("/", end.Outputs.Select(o => Fmt.N(o.StreamLatencyMs)))} ms");

        long[] underruns = Deltas(mid, end, o => o.Engine?.Underruns ?? 0);
        long[] overruns = Deltas(mid, end, o => o.Engine?.Overruns ?? 0);
        c.Soft(p + "underruns and overruns", underruns.All(u => u == 0) && overruns.All(o => o == 0),
            $"in the last {Fmt.N(window, "F0")} s: underruns {string.Join("/", underruns)}, overruns {string.Join("/", overruns)}; totals since start: underruns {string.Join("/", end.Outputs.Select(o => o.Engine?.Underruns ?? 0))}, overruns {string.Join("/", end.Outputs.Select(o => o.Engine?.Overruns ?? 0))}");

        bool healthy = end.State == SessionState.Running
            && end.SourceRestarts == 0
            && end.Outputs.All(o => o.State == OutputState.Running && o.StreamRestarts == 0)
            && run.Errors.IsEmpty;
        c.Require(p + "no stalls, restarts or errors", healthy,
            $"session {end.State}; source restarts {end.SourceRestarts}; output restarts {string.Join("/", end.Outputs.Select(o => o.StreamRestarts))}; render event time-outs {string.Join("/", end.Outputs.Select(o => o.EventTimeouts))} of {string.Join("/", end.Outputs.Select(o => o.Wakeups))} wake-ups; capture: {end.Source.Packets} packets, {end.Source.Discontinuities} discontinuities, {end.Source.TimestampErrors} timestamp errors, longest gap {Fmt.N(end.Source.LongestGapMs)} ms; errors: {run.ErrorText}");
        c.Soft(p + "capture gaps", end.Source.LongestGapMs < 100, $"longest time between capture packets {Fmt.N(end.Source.LongestGapMs)} ms");
    }

    private static long[] Deltas(SessionDiagnostics from, SessionDiagnostics to, Func<OutputDiagnostics, long> value)
    {
        return to.Outputs.Select((o, i) => value(o) - (i < from.Outputs.Count ? value(from.Outputs[i]) : 0)).ToArray();
    }

    /// <summary>Check 7: the session follows the source endpoint's volume and mute, and the calibration tool works.</summary>
    public static void Volume(Ctx c)
    {
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        OutputSpec[] specs = BuildOutputs(d);
        List<LoopbackRecorder> recorders = new();
        using EndpointVolume volume = new(d.Cable.Id);
        bool? loopbackFollows = null;
        try
        {
            for (int i = 0; i < specs.Length; i++)
            {
                recorders.Add(LoopbackRecorder.Start(specs[i].Id, Positions[i]));
            }
            LoopbackRecorder source = LoopbackRecorder.Start(d.Cable.Id, "source");
            recorders.Add(source);

            volume.Scalar = 1;
            volume.Muted = false;
            using (SessionRun run = new(c, d.Cable.Id, specs, new EngineOptions()))
            {
                if (!run.StartAndWait(""))
                {
                    return;
                }
                Thread.Sleep(2000);

                (double Source, double Outputs, SessionDiagnostics Diagnostics, float SettingDb) Phase(string label, float scalar, bool mute)
                {
                    volume.Scalar = scalar;
                    volume.Muted = mute;
                    Thread.Sleep(500);
                    float settingDb = volume.Decibels;
                    long from = Clock.NowHns();
                    TestTonePlayer.Play(d.Cable.Id, new TestSignal { FrequencyHz = 1000, DurationMs = 600, LevelDb = -12 });
                    Thread.Sleep(350);
                    long to = Clock.NowHns();
                    SessionDiagnostics diagnostics = run.Session.GetDiagnostics();
                    double sourceDb = source.TotalDb(from, to);
                    double power = recorders.Take(specs.Length).Select(r => r.TotalDb(from, to)).Where(v => v > -199).Sum(v => Math.Pow(10, v / 10));
                    double outputsDb = power <= 0 ? -200 : 10 * Math.Log10(power);
                    c.Log($"  phase {label}: endpoint {Fmt.N(scalar * 100, "F0")}% ({Fmt.N(settingDb)} dB){(mute ? " muted" : "")}; source loopback {Fmt.Db(sourceDb)}; outputs {Fmt.Db(outputsDb)}; session gain {Fmt.N(diagnostics.MasterGain, "F3")}, muted {diagnostics.Muted}, mode {diagnostics.EffectiveVolumeMode}");
                    return (sourceDb, outputsDb, diagnostics, settingDb);
                }

                var full = Phase("100%", 1f, false);
                var low = Phase("30%", 0.3f, false);
                var muted = Phase("muted", 1f, true);
                var restored = Phase("unmuted", 1f, false);

                double expected = full.SettingDb - low.SettingDb;
                double sourceDelta = full.Source - low.Source;
                double outputDelta = full.Outputs - low.Outputs;
                c.Info("volume control of the cable", $"range {volume.Range}; hardware volume flag {volume.HardwareVolume}; session mode configured {full.Diagnostics.ConfiguredVolumeMode}, effective {full.Diagnostics.EffectiveVolumeMode}");
                if (expected < 3)
                {
                    c.Skip("session follows volume", $"the volume control only moved {Fmt.N(expected)} dB between 100% and 30%");
                }
                else
                {
                    loopbackFollows = sourceDelta > expected / 2;
                    c.Info("does VB-CABLE loopback follow the Windows volume?",
                        $"{(loopbackFollows.Value ? "YES" : "NO")}: volume 100% to 30% is {Fmt.N(expected)} dB; the loopback capture of the cable moved {Fmt.N(sourceDelta)} dB ({Fmt.Db(full.Source)} to {Fmt.Db(low.Source)})");
                    c.Require("session follows volume", Math.Abs(outputDelta - expected) <= 3,
                        $"outputs moved {Fmt.N(outputDelta)} dB ({Fmt.Db(full.Outputs)} to {Fmt.Db(low.Outputs)}), expected {Fmt.N(expected)} dB; session gain {Fmt.N(full.Diagnostics.MasterGain, "F3")} then {Fmt.N(low.Diagnostics.MasterGain, "F3")}; mode {low.Diagnostics.EffectiveVolumeMode}");
                }
                c.Require("session follows mute", muted.Outputs < full.Outputs - 40 && muted.Diagnostics.Muted,
                    $"outputs {Fmt.Db(full.Outputs)} unmuted, {Fmt.Db(muted.Outputs)} muted; session reports muted: {muted.Diagnostics.Muted}; loopback capture of the cable while muted: {Fmt.Db(muted.Source)}");
                c.Require("unmute restores the level", Math.Abs(restored.Outputs - full.Outputs) <= 1.5 && !restored.Diagnostics.Muted,
                    $"outputs {Fmt.Db(restored.Outputs)} after unmuting, {Fmt.Db(full.Outputs)} before");
                c.Require("no session errors", run.Errors.IsEmpty, run.ErrorText);
            }

            // The calibration tool, with nothing else running. It must put volume and mute back.
            foreach ((float scalar, bool mute) in new[] { (0.8f, false), (0.45f, true) })
            {
                volume.Scalar = scalar;
                volume.Muted = mute;
                Thread.Sleep(200);
                VolumeMode guess = VolumeCalibration.GuessFromDriver(d.Cable.Id);
                VolumeCalibrationResult result = VolumeCalibration.Run(d.Cable.Id);
                Thread.Sleep(200);
                float after = volume.Scalar;
                bool muteAfter = volume.Muted;
                string state = $"volume {Fmt.N(scalar * 100, "F0")}%{(mute ? " muted" : "")}";
                c.Require($"calibration restores {state}", Math.Abs(after - scalar) < 0.011 && muteAfter == mute,
                    $"afterwards {Fmt.N(after * 100, "F0")}%{(muteAfter ? " muted" : "")}");
                if (!mute)
                {
                    c.Info("calibration verdict for VB-CABLE", $"{result.Summary} Conclusive: {result.Conclusive}. Driver-based guess (what Auto uses): {guess}.");
                    c.Soft("calibration is conclusive", result.Conclusive, result.Summary);
                    if (result.Conclusive && loopbackFollows != null)
                    {
                        VolumeMode direct = loopbackFollows.Value ? VolumeMode.AlreadyApplied : VolumeMode.ApplyInApp;
                        c.Require("calibration agrees with direct measurement", result.Recommended == direct, $"calibration {result.Recommended}, direct measurement {direct}");
                        c.Soft("Auto mode guesses right for VB-CABLE", guess == direct, $"driver-based guess {guess}, measured {direct}");
                    }
                }
            }
        }
        finally
        {
            try
            {
                volume.Scalar = 1;
                volume.Muted = false;
            }
            catch (Exception ex)
            {
                c.Log($"  could not reset the cable volume: {ex.Message}");
            }
            foreach (LoopbackRecorder recorder in recorders)
            {
                recorder.Stop();
                c.Log("  " + recorder.Describe());
            }
        }
    }
}

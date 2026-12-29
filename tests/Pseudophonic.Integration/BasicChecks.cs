using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Audio.Windows.Interop;
using Pseudophonic.Audio.Windows.Streams;

namespace Pseudophonic.Integration;

internal static class BasicChecks
{
    /// <summary>Check 1: the hand-written native structs have the sizes the Windows SDK gives them.</summary>
    public static void StructSizes(Ctx c)
    {
        c.Info("process", $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.OSDescription}; main thread apartment {Thread.CurrentThread.GetApartmentState()}");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            c.Skip("sizes", "the expected sizes are for x64");
            return;
        }
        Size<WaveFormatExtensible>(c, "WAVEFORMATEXTENSIBLE", 40);
        Size<PropVariant>(c, "PROPVARIANT", 24);
        Size<PropertyKey>(c, "PROPERTYKEY", 20);
    }

    private static void Size<T>(Ctx c, string name, int expected) where T : unmanaged
    {
        int size = Unsafe.SizeOf<T>();
        int marshalled = Marshal.SizeOf<T>();
        c.Require(name, size == expected && marshalled == expected, $"sizeof {size}, marshalled {marshalled}, expected {expected}");
    }

    /// <summary>Check 2: enumeration works from any kind of thread and finds the right virtual cable.</summary>
    public static void Enumeration(Ctx c)
    {
        Dictionary<string, (string Apartment, IReadOnlyList<AudioEndpointInfo>? Endpoints, AudioEndpointInfo? Cable, Exception? Error)> results = new();

        void Probe(string label)
        {
            string apartment = Thread.CurrentThread.GetApartmentState().ToString();
            try
            {
                using WasapiDeviceCatalogue catalogue = new();
                IReadOnlyList<AudioEndpointInfo> endpoints = catalogue.GetRenderEndpoints();
                AudioEndpointInfo? cable = catalogue.FindVirtualCable();
                lock (results)
                {
                    results[label] = (apartment, endpoints, cable, null);
                }
            }
            catch (Exception ex)
            {
                lock (results)
                {
                    results[label] = (apartment, null, null, ex);
                }
            }
        }

        Probe("main thread");

        Thread sta = new(() => Probe("STA thread"));
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        Thread plain = new(() => Probe("new thread, apartment not set"));
        plain.Start();
        plain.Join();

        Task.Run(() => Probe("thread-pool thread")).Wait();

        IReadOnlyList<AudioEndpointInfo>? reference = null;
        foreach ((string label, (string apartment, IReadOnlyList<AudioEndpointInfo>? endpoints, AudioEndpointInfo? cable, Exception? error)) in results)
        {
            if (error != null || endpoints == null)
            {
                c.Fail($"enumerate on {label}", $"apartment {apartment}: {error?.GetType().Name} 0x{unchecked((uint)(error?.HResult ?? 0)):X8} {error?.Message}");
                continue;
            }
            reference ??= endpoints;
            bool same = endpoints.Select(e => e.Id).SequenceEqual(reference.Select(e => e.Id));
            bool sane = endpoints.Count > 0 && endpoints.All(e => e.Id.Length > 0 && e.FriendlyName.Length > 0 && e.Channels is > 0 and <= 32 && e.SampleRate is >= 8000 and <= 768000);
            c.Require($"enumerate on {label}", same && sane, $"apartment {apartment}: {endpoints.Count} endpoints, same list as main thread: {same}, ids/names/mix formats sane: {sane}, cable: {cable?.FriendlyName ?? "none"}");
        }
        if (reference == null)
        {
            return;
        }

        foreach (AudioEndpointInfo e in reference)
        {
            c.Log($"  {e.FriendlyName} | description '{e.Description}' | adapter '{e.InterfaceName}' | {e.FormFactor} | {e.SampleRate} Hz {e.Channels} ch mask 0x{e.ChannelMask:X} {e.BitsPerSample}-bit | default {e.IsDefault} | cable {e.IsVirtualCable} | {e.Id}");
        }
        c.WriteArtefact("endpoints.txt", AudioHarness.DescribeEndpoints());

        int screams = reference.Count(e => e.FriendlyName.Contains("Scream", StringComparison.OrdinalIgnoreCase));
        c.Require("Scream endpoints", screams >= TestConfig.Outputs, $"{screams} found, {TestConfig.Outputs} needed");
        c.Soft("form factors", reference.All(e => e.FormFactor != EndpointFormFactor.Unknown), string.Join(", ", reference.Select(e => $"{e.Description}: {e.FormFactor}")));

        AudioEndpointInfo? found = results["main thread"].Cable;
        List<AudioEndpointInfo> cables = reference.Where(e => e.IsVirtualCable).ToList();
        string candidates = string.Join(", ", cables.Select(e => $"'{e.FriendlyName}' ({e.Channels} ch, rank {WasapiDeviceCatalogue.VirtualCableRank(e.FriendlyName, e.Description)})"));
        bool right = found != null
            && !found.FriendlyName.Contains("16 Ch", StringComparison.OrdinalIgnoreCase)
            && (found.Description.Equals("Speakers", StringComparison.OrdinalIgnoreCase) || found.Description.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
            && found.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
        c.Require("virtual cable detection", right, $"FindVirtualCable returned '{found?.FriendlyName ?? "nothing"}'; candidates: {candidates}");
    }

    /// <summary>Puts every test endpoint at full volume, unmuted, so that levels can be compared between them.</summary>
    public static void PrepareVolumes(Ctx c)
    {
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        foreach (AudioEndpointInfo e in d.Screams.Take(TestConfig.Outputs).Prepend(d.Cable))
        {
            using EndpointVolume volume = new(e.Id);
            float before = volume.Scalar;
            bool mutedBefore = volume.Muted;
            volume.Scalar = 1;
            volume.Muted = false;
            c.Require(e.FriendlyName, Math.Abs(volume.Scalar - 1) < 0.01 && !volume.Muted,
                $"was {Fmt.N(before * 100, "F0")}%{(mutedBefore ? " muted" : "")}, now {Fmt.N(volume.Scalar * 100, "F0")}% ({Fmt.N(volume.Decibels)} dB); range {volume.Range}; hardware volume: {volume.HardwareVolume}");
        }
    }

    /// <summary>Check 3: a test tone played on one output is seen by the loopback probe on that output.</summary>
    public static void ToneAndProbe(Ctx c)
    {
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        AudioEndpointInfo target = d.Screams[0];

        Task<LoopbackMeasurement> quiet = Task.Run(() => LoopbackProbe.Measure(target.Id, TimeSpan.FromSeconds(1)));
        LoopbackMeasurement silence = quiet.GetAwaiter().GetResult();
        c.Soft("probe with nothing playing", silence.Packets > 0 && silence.PeakDb.All(p => p < -80),
            $"{silence.Packets} packets, {silence.Frames} frames in 1 s, peak {string.Join("/", silence.PeakDb.Select(Fmt.Db))}");

        Task<LoopbackMeasurement> measuring = Task.Run(() => LoopbackProbe.Measure(target.Id, TimeSpan.FromSeconds(2.5)));
        Thread.Sleep(500);
        TestTonePlayer.Play(target.Id, new TestSignal { FrequencyHz = 440, DurationMs = 800, LevelDb = -20 });
        LoopbackMeasurement m = measuring.GetAwaiter().GetResult();
        double peak = m.PeakDb.Max();
        string detail = $"'{target.FriendlyName}': {m.Packets} packets, {m.Frames} frames, {m.SampleRate} Hz {m.Channels} ch; peak {string.Join("/", m.PeakDb.Select(Fmt.Db))} (played at -20 dB), rms {string.Join("/", m.RmsDb.Select(Fmt.Db))}, first sound at {(m.FirstSoundMs is { } f ? Fmt.N(f, "F0") + " ms" : "never")}";
        c.Require("tone arrives", m.Packets > 0 && m.FirstSoundMs != null, detail);
        c.Require("level plausible", peak is > -23 and < -17, $"peak {Fmt.Db(peak)}, expected -20 dB +/- 3");

        // One channel only: the other must stay silent.
        Task<LoopbackMeasurement> measuringLeft = Task.Run(() => LoopbackProbe.Measure(target.Id, TimeSpan.FromSeconds(2)));
        Thread.Sleep(400);
        TestTonePlayer.PlayAsync(target.Id, new TestSignal { FrequencyHz = 660, DurationMs = 500, LevelDb = -20 }, channel: 0).GetAwaiter().GetResult();
        LoopbackMeasurement left = measuringLeft.GetAwaiter().GetResult();
        c.Require("single channel", left.Channels >= 2 && left.PeakDb[0] > -23 && left.PeakDb[1] < -80,
            $"left-only tone (PlayAsync): peak {string.Join("/", left.PeakDb.Select(Fmt.Db))}");

        Task<LoopbackMeasurement> measuringClick = Task.Run(() => LoopbackProbe.Measure(target.Id, TimeSpan.FromSeconds(2.5)));
        Thread.Sleep(400);
        TestTonePlayer.Play(target.Id, TestSignal.DefaultClick);
        LoopbackMeasurement click = measuringClick.GetAwaiter().GetResult();
        c.Soft("click", click.PeakDb.Max() is > -20 and < -9, $"three clicks at -12 dB: peak {string.Join("/", click.PeakDb.Select(Fmt.Db))}");
    }

    /// <summary>
    /// A tone played into VB-CABLE is seen by a loopback capture of VB-CABLE. This is the path the
    /// application depends on, and the one the driver's loopback registry value is said to control.
    /// </summary>
    public static void CableLoopback(Ctx c)
    {
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        AudioEndpointInfo target = d.Cable;
        Task<LoopbackMeasurement> measuring = Task.Run(() => LoopbackProbe.Measure(target.Id, TimeSpan.FromSeconds(2.5)));
        Thread.Sleep(500);
        TestTonePlayer.Play(target.Id, new TestSignal { FrequencyHz = 440, DurationMs = 800, LevelDb = -20 });
        LoopbackMeasurement m = measuring.GetAwaiter().GetResult();
        string detail = $"'{target.FriendlyName}': {m.Packets} packets, {m.Frames} frames, {m.SampleRate} Hz {m.Channels} ch; peak {string.Join("/", m.PeakDb.Select(Fmt.Db))} (played at -20 dB), first sound at {(m.FirstSoundMs is { } f ? Fmt.N(f, "F0") + " ms" : "never")}";
        c.Require("tone arrives through VB-CABLE loopback", m.Packets > 0 && m.FirstSoundMs != null, detail);
    }

    /// <summary>
    /// Answers open questions by experiment: is the silent keep-alive needed for loopback packets to flow,
    /// and which Initialize parameter combinations does Windows accept.
    /// </summary>
    public static void Experiments(Ctx c)
    {
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }

        foreach ((string label, AudioEndpointInfo endpoint) in new[] { ("VB-CABLE", d.Cable), ("Scream", d.Screams[1]) })
        {
            // Let any stream from an earlier check drain away first.
            Thread.Sleep(1500);
            (int packets, long frames, int silent, int rate) without = CountPackets(endpoint.Id, keepAlive: false, 2000);
            Thread.Sleep(300);
            (int packets, long frames, int silent, int rate) with = CountPackets(endpoint.Id, keepAlive: true, 2000);
            double withoutMs = without.frames * 1000.0 / without.rate;
            double withMs = with.frames * 1000.0 / with.rate;
            bool needed = withoutMs < 1700;
            bool works = withMs is > 1700 and < 2400;
            c.Info($"keep-alive on {label}: needed?", needed
                ? $"YES: with nothing playing, loopback delivered only {without.packets} packets ({Fmt.N(withoutMs, "F0")} ms of audio) in 2000 ms"
                : $"NO on this system: with nothing playing, loopback still delivered {without.packets} packets ({Fmt.N(withoutMs, "F0")} ms of audio, {without.silent} flagged silent) in 2000 ms");
            c.Require($"keep-alive on {label}: works", works, $"with the keep-alive stream: {with.packets} packets, {Fmt.N(withMs, "F0")} ms of audio in 2000 ms ({with.silent} flagged silent)");
        }

        InitializeExperiments(c, d);
    }

    private static unsafe (int Packets, long Frames, int Silent, int Rate) CountPackets(string deviceId, bool keepAlive, int durationMs)
    {
        IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
        IMMDevice? device = null;
        LoopbackStream? loopback = null;
        try
        {
            device = Com.GetDevice(enumerator, deviceId);
            loopback = LoopbackStream.Open(device, keepAlive);
            int packets = 0;
            int silent = 0;
            long frames = 0;
            long end = Clock.NowHns() + (durationMs * 10_000L);
            while (Clock.NowHns() < end)
            {
                loopback.Wait(20);
                HResults.Check(loopback.FeedKeepAlive(), "Feeding the keep-alive stream");
                while (true)
                {
                    HResults.Check(loopback.Capture.GetNextPacketSize(out uint next), "Reading the capture packet size");
                    if (next == 0)
                    {
                        break;
                    }
                    int hr = loopback.Capture.GetBuffer(out _, out uint count, out uint flags, out _, out _);
                    HResults.Check(hr, "Reading a capture packet");
                    if (hr == HResults.AudclntSBufferEmpty || count == 0)
                    {
                        break;
                    }
                    packets++;
                    frames += count;
                    silent += (flags & Native.BufferFlagsSilent) != 0 ? 1 : 0;
                    HResults.Check(loopback.Capture.ReleaseBuffer(count), "Releasing a capture packet");
                }
            }
            return (packets, frames, silent, loopback.Format.SampleRate);
        }
        finally
        {
            loopback?.Dispose();
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }

    private static unsafe void InitializeExperiments(Ctx c, TestDevices d)
    {
        IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
        try
        {
            // (a) Shared, event-driven render with different buffer durations.
            List<string> render = new();
            bool requestedWorks = false;
            foreach (long duration in new long[] { 0, 200_000, 1_000_000 })
            {
                string outcome = TryInitialize(enumerator, d.Screams[0].Id, loopback: false, duration, convert: true, rate: 48000, channels: 2, out int hr);
                render.Add($"{duration / 10_000} ms: {outcome}");
                if (duration == 200_000)
                {
                    requestedWorks = hr >= 0;
                }
            }
            c.Require("event-driven shared render, non-zero buffer duration", requestedWorks, string.Join("; ", render));

            // The same for event-driven loopback capture, which the session uses with 200 ms.
            List<string> capture = new();
            bool captureWorks = false;
            foreach (long duration in new long[] { 0, 2_000_000 })
            {
                string outcome = TryInitialize(enumerator, d.Cable.Id, loopback: true, duration, convert: false, rate: 0, channels: 0, out int hr);
                capture.Add($"{duration / 10_000} ms: {outcome}");
                if (duration == 2_000_000)
                {
                    captureWorks = hr >= 0;
                }
            }
            c.Require("event-driven loopback, non-zero buffer duration", captureWorks, string.Join("; ", capture));

            // (b) AUTOCONVERTPCM together with LOOPBACK. The mix format is float on every system seen, so
            // the session never takes this path; this only shows whether Windows accepts the combination.
            string sameFormat = TryInitialize(enumerator, d.Cable.Id, loopback: true, 2_000_000, convert: true, rate: 0, channels: 0, out int hrSame);
            string otherRate = TryInitialize(enumerator, d.Cable.Id, loopback: true, 2_000_000, convert: true, rate: 44100, channels: 0, out _);
            c.Info("AUTOCONVERTPCM with LOOPBACK", $"explicit float format equal to the mix format: {sameFormat}; float at 44100 Hz: {otherRate}");
            _ = hrSame;

            // Render at a rate and channel count the device does not mix at, as the session does for odd outputs.
            string mono = TryInitialize(enumerator, d.Screams[0].Id, loopback: false, 200_000, convert: true, rate: 44100, channels: 1, out int hrMono);
            c.Soft("render with rate and channel conversion", hrMono >= 0, $"44100 Hz mono float into '{d.Screams[0].FriendlyName}': {mono}");
        }
        finally
        {
            Com.Release(ref enumerator);
        }
    }

    private static unsafe string TryInitialize(IMMDeviceEnumerator enumerator, string deviceId, bool loopback, long duration, bool convert, int rate, int channels, out int hr)
    {
        IMMDevice? device = null;
        IAudioClient? client = null;
        try
        {
            device = Com.GetDevice(enumerator, deviceId);
            client = Com.ActivateAudioClient(device);
            hr = client.GetMixFormat(out nint mixPointer);
            if (hr < 0)
            {
                return $"GetMixFormat {Fmt.Hr(hr)}";
            }
            try
            {
                AudioFormat mix = AudioFormat.Parse(mixPointer);
                uint flags = Native.StreamFlagsEventCallback;
                if (loopback)
                {
                    flags |= Native.StreamFlagsLoopback;
                }
                nint formatPointer = mixPointer;
                WaveFormatExtensible format = AudioFormat.BuildFloat(rate > 0 ? rate : mix.SampleRate, channels > 0 ? channels : mix.Channels, channels > 0 ? AudioFormat.DefaultMask(channels) : mix.ChannelMask);
                if (convert)
                {
                    flags |= Native.StreamFlagsAutoConvertPcm | Native.StreamFlagsSrcDefaultQuality;
                    formatPointer = (nint)(&format);
                }
                hr = client.Initialize(Native.ShareModeShared, flags, duration, 0, formatPointer, 0);
                if (hr < 0)
                {
                    return Fmt.Hr(hr);
                }
                _ = client.GetBufferSize(out uint frames);
                _ = client.GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
                _ = client.GetStreamLatency(out long latency);
                return $"ok, buffer {frames} frames, period {Fmt.N(defaultPeriod / 10_000.0)}/{Fmt.N(minimumPeriod / 10_000.0)} ms, latency {Fmt.N(latency / 10_000.0)} ms";
            }
            finally
            {
                Marshal.FreeCoTaskMem(mixPointer);
            }
        }
        catch (Exception ex)
        {
            hr = ex.HResult;
            return $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            Com.Release(ref client);
            Com.Release(ref device);
        }
    }
}

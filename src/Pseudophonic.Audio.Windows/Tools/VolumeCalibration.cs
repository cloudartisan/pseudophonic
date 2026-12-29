using System.Globalization;
using Pseudophonic.Audio.Windows.Interop;
using Pseudophonic.Audio.Windows.Streams;

namespace Pseudophonic.Audio.Windows;

/// <summary>Outcome of <see cref="VolumeCalibration.Run"/>.</summary>
/// <param name="Recommended">The mode to store in the settings. Never <see cref="VolumeMode.Auto"/>.</param>
/// <param name="Conclusive">False when the tone could not be heard in the loopback; <paramref name="Recommended"/> is then only the driver-based guess.</param>
/// <param name="HighLevelDb">Captured tone level at the higher volume setting.</param>
/// <param name="LowLevelDb">Captured tone level at the lower volume setting.</param>
/// <param name="ExpectedDeltaDb">Difference between the two volume settings according to Windows.</param>
/// <param name="MeasuredDeltaDb">Difference actually seen in the captured tone.</param>
/// <param name="Summary">One line for the log.</param>
public sealed record VolumeCalibrationResult(
    VolumeMode Recommended,
    bool Conclusive,
    double HighLevelDb,
    double LowLevelDb,
    double ExpectedDeltaDb,
    double MeasuredDeltaDb,
    string Summary);

/// <summary>
/// Finds out whether loopback audio from the source device is captured before or after its Windows
/// volume control, which decides the right <see cref="VolumeMode"/>.
/// </summary>
public static class VolumeCalibration
{
    private const double ToneHz = 1000;
    private const double ToneLevelDb = -26;
    private const float HighScalar = 0.60f;
    private const float LowScalar = 0.20f;
    private const int SettleMs = 250;
    private const int MeasureMs = 300;

    /// <summary>
    /// Plays a quiet 1 kHz tone into the source device at two settings of its volume control and compares
    /// the level captured by loopback. Takes about 1.5 seconds and blocks for that long.
    /// <para>
    /// This briefly changes the source device's volume (to 60% then 20%, unmuted) and puts it back
    /// afterwards. Run it from the set-up wizard when nothing else is playing. If a session is running,
    /// the tone is also heard on the outputs.
    /// </para>
    /// </summary>
    /// <exception cref="AudioDeviceException">The device could not be opened or failed during the test.</exception>
    public static VolumeCalibrationResult Run(string sourceDeviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDeviceId);
        return Mta.Run(() => RunCore(sourceDeviceId, cancellationToken));
    }

    /// <summary>The mode <see cref="VolumeMode.Auto"/> resolves to for this device, from the driver's hardware volume support alone.</summary>
    /// <exception cref="AudioDeviceException">The device could not be opened.</exception>
    public static VolumeMode GuessFromDriver(string sourceDeviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDeviceId);
        return Mta.Run(() =>
        {
            IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
            IMMDevice? device = null;
            IAudioEndpointVolume? volume = null;
            try
            {
                device = Com.GetDevice(enumerator, sourceDeviceId);
                volume = Com.ActivateEndpointVolume(device);
                return Guess(volume);
            }
            finally
            {
                Com.Release(ref volume);
                Com.Release(ref device);
                Com.Release(ref enumerator);
            }
        });
    }

    private static VolumeMode Guess(IAudioEndpointVolume volume)
    {
        bool hardware = volume.QueryHardwareSupport(out uint mask) >= 0 && (mask & Native.EndpointHardwareSupportVolume) != 0;
        return hardware ? VolumeMode.ApplyInApp : VolumeMode.AlreadyApplied;
    }

    private static VolumeCalibrationResult RunCore(string deviceId, CancellationToken cancellationToken)
    {
        IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
        IMMDevice? device = null;
        IAudioEndpointVolume? volume = null;
        LoopbackStream? loopback = null;
        RenderStream? render = null;
        bool restore = false;
        float originalScalar = 1;
        int originalMute = 0;
        try
        {
            device = Com.GetDevice(enumerator, deviceId);
            Com.RequireActive(device, "the source device");
            volume = Com.ActivateEndpointVolume(device);
            VolumeMode guess = Guess(volume);
            HResults.Check(volume.GetMasterVolumeLevelScalar(out originalScalar), "Reading the source volume");
            HResults.Check(volume.GetMute(out originalMute), "Reading the source mute state");

            loopback = LoopbackStream.Open(device, keepAlive: false);
            AudioFormat format = loopback.Format;
            render = RenderStream.Open(device, format.SampleRate, format.Channels, format.ChannelMask, 100, eventDriven: false);
            HResults.Check(render.FillWithSilence(), "Priming the calibration stream");
            HResults.Check(render.Start(), "Starting the calibration stream");

            restore = true;
            HResults.Check(volume.SetMute(0, 0), "Unmuting the source device");
            Tone tone = new(format.SampleRate, Signals.DbToLinear(ToneLevelDb));

            HResults.Check(volume.SetMasterVolumeLevelScalar(HighScalar, 0), "Setting the source volume");
            _ = volume.GetMasterVolumeLevel(out float highSettingDb);
            double high = MeasurePhase(loopback, render, tone, cancellationToken);

            HResults.Check(volume.SetMasterVolumeLevelScalar(LowScalar, 0), "Setting the source volume");
            _ = volume.GetMasterVolumeLevel(out float lowSettingDb);
            double low = MeasurePhase(loopback, render, tone, cancellationToken);

            double highDb = Signals.LinearToDb(high);
            double lowDb = Signals.LinearToDb(low);
            double expected = highSettingDb - lowSettingDb;
            double measured = highDb - lowDb;
            CultureInfo inv = CultureInfo.InvariantCulture;

            if (cancellationToken.IsCancellationRequested || highDb < -80 || expected < 3)
            {
                string reason = cancellationToken.IsCancellationRequested
                    ? "the test was cancelled"
                    : highDb < -80
                        ? "the test tone was not seen in the loopback capture"
                        : "the volume control did not report a usable range";
                return new VolumeCalibrationResult(guess, false, highDb, lowDb, expected, measured,
                    string.Create(inv, $"Inconclusive: {reason}. Using the driver-based guess {guess}."));
            }

            // Post-volume loopback follows the volume setting; pre-volume loopback does not move at all.
            VolumeMode mode = measured > expected / 2 ? VolumeMode.AlreadyApplied : VolumeMode.ApplyInApp;
            string summary = string.Create(inv, $"Volume moved {expected:F1} dB, captured tone moved {measured:F1} dB ({highDb:F1} dB to {lowDb:F1} dB): {mode}.");
            return new VolumeCalibrationResult(mode, true, highDb, lowDb, expected, measured, summary);
        }
        finally
        {
            render?.Dispose();
            loopback?.Dispose();
            if (restore && volume != null)
            {
                try
                {
                    _ = volume.SetMasterVolumeLevelScalar(originalScalar, 0);
                    _ = volume.SetMute(originalMute, 0);
                }
                catch (Exception)
                {
                    // Best effort: the device may have gone.
                }
            }
            Com.Release(ref volume);
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }

    /// <summary>Plays the tone for the settle and measure windows and returns its amplitude in the capture during the measure window.</summary>
    private static unsafe double MeasurePhase(LoopbackStream loopback, RenderStream render, Tone tone, CancellationToken cancellationToken)
    {
        int rate = loopback.Format.SampleRate;
        int captureChannels = loopback.Format.Channels;
        int renderChannels = render.Channels;
        long settleFrames = (long)rate * SettleMs / 1000;
        long measureFrames = (long)rate * MeasureMs / 1000;
        long captured = 0;
        long measured = 0;
        double real = 0;
        double imaginary = 0;
        double step = 2 * Math.PI * ToneHz / rate;
        long deadline = Environment.TickCount64 + SettleMs + MeasureMs + 2000;

        while (measured < measureFrames && Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            HResults.Check(render.GetFreeFrames(out int free, out _), "Reading the calibration buffer level");
            if (free > 0)
            {
                HResults.Check(render.GetBuffer(free, out nint output), "Getting the calibration buffer");
                Span<float> buffer = new((void*)output, free * renderChannels);
                for (int i = 0; i < free; i++)
                {
                    buffer.Slice(i * renderChannels, renderChannels).Fill(tone.Next());
                }
                HResults.Check(render.ReleaseBuffer(free, silent: false), "Releasing the calibration buffer");
            }

            while (true)
            {
                HResults.Check(loopback.Capture.GetNextPacketSize(out uint next), "Reading the capture packet size");
                if (next == 0)
                {
                    break;
                }
                int hr = loopback.Capture.GetBuffer(out nint data, out uint count, out uint flags, out _, out _);
                HResults.Check(hr, "Reading a capture packet");
                if (hr == HResults.AudclntSBufferEmpty || count == 0)
                {
                    break;
                }
                bool silent = (flags & Native.BufferFlagsSilent) != 0;
                float* samples = (float*)data;
                for (int i = 0; i < (int)count; i++, captured++)
                {
                    if (captured < settleFrames || measured >= measureFrames)
                    {
                        continue;
                    }
                    // Correlate the first channel against the tone frequency, which ignores other sounds.
                    double value = silent ? 0 : samples[i * captureChannels];
                    double angle = step * measured;
                    real += value * Math.Cos(angle);
                    imaginary += value * Math.Sin(angle);
                    measured++;
                }
                HResults.Check(loopback.Capture.ReleaseBuffer(count), "Releasing a capture packet");
            }
            Thread.Sleep(5);
        }
        return measured > 0 ? 2 * Math.Sqrt((real * real) + (imaginary * imaginary)) / measured : 0;
    }

    /// <summary>A phase-continuous sine generator.</summary>
    private sealed class Tone
    {
        private readonly double _step;
        private readonly float _amplitude;
        private double _phase;

        public Tone(int sampleRate, float amplitude)
        {
            _step = 2 * Math.PI * ToneHz / sampleRate;
            _amplitude = amplitude;
        }

        public float Next()
        {
            float value = (float)Math.Sin(_phase) * _amplitude;
            _phase += _step;
            if (_phase > 2 * Math.PI)
            {
                _phase -= 2 * Math.PI;
            }
            return value;
        }
    }
}

using Pseudophonic.Core;
using Xunit.Abstractions;

namespace Pseudophonic.Core.Tests;

public class SincResamplerTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(48000, 48000, 1.0002, 1000, 90)]
    [InlineData(48000, 48000, 0.9998, 1000, 90)]
    [InlineData(48000, 48000, 1.005, 1000, 90)]
    [InlineData(48000, 48000, 0.995, 10000, 85)]
    [InlineData(48000, 48000, 1.0002, 18000, 80)]
    [InlineData(44100, 48000, 1.0001, 1000, 90)]
    [InlineData(44100, 48000, 1.0, 15000, 80)]
    [InlineData(48000, 44100, 0.9999, 1000, 90)]
    [InlineData(48000, 44100, 1.0, 15000, 80)]
    [InlineData(96000, 48000, 1.0001, 5000, 85)]
    public void SineComesOutAtTheRightFrequencyAndClean(int sourceRate, int outputRate, double ratio, double frequency, double minimumSnrDb)
    {
        var resampler = new SincResampler(sourceRate, outputRate);
        double step = resampler.NominalStep * ratio;
        var input = new float[sourceRate];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = 0.5f * (float)Math.Sin(2 * Math.PI * frequency * i / sourceRate);
        }

        float[] result = Resample(resampler, input, step);

        // Output frame j is the input at (CentreOffset + j * step) source frames, so the expected output is
        // known exactly. Fit amplitude and phase at that frequency and call everything else noise.
        double cyclesPerFrame = frequency / sourceRate * step;
        (double amplitude, double snr) = FitSine(result, cyclesPerFrame);
        output.WriteLine($"{sourceRate}->{outputRate} x{ratio} {frequency} Hz: amplitude {amplitude:F5}, SNR {snr:F1} dB, taps {resampler.Taps}");
        Assert.InRange(amplitude, 0.5 * 0.97, 0.5 * 1.01);
        Assert.True(snr >= minimumSnrDb, $"SNR {snr:F1} dB is below {minimumSnrDb} dB");
    }

    [Fact]
    public void SteadyLevelStaysSteadyAtEveryPhase()
    {
        var resampler = new SincResampler(48000, 48000);
        var input = new float[4000];
        Array.Fill(input, 0.25f);
        foreach (float sample in Resample(resampler, input, 1.00037))
        {
            Assert.Equal(0.25f, sample, 5);
        }
    }

    [Theory]
    [InlineData(48000, 48000)]
    [InlineData(44100, 48000)]
    [InlineData(48000, 44100)]
    public void TimingIsExact(int sourceRate, int outputRate)
    {
        // A smooth pulse centred on source frame 500 must come out centred on the output frame that
        // represents the same instant: no hidden delay beyond the documented centre offset.
        var resampler = new SincResampler(sourceRate, outputRate);
        var input = new float[1200];
        for (int i = 0; i < input.Length; i++)
        {
            double d = i - 500;
            input[i] = (float)Math.Exp(-(d * d) / 32);
        }

        double step = resampler.NominalStep;
        float[] result = Resample(resampler, input, step);
        int peak = Array.IndexOf(result, result.Max());
        double a = Math.Log(result[peak - 1]), b = Math.Log(result[peak]), c = Math.Log(result[peak + 1]);
        double position = peak + (0.5 * (a - c) / (a - (2 * b) + c));
        double sourcePosition = resampler.CentreOffset + (position * step);
        Assert.Equal(500, sourcePosition, 2);
    }

    [Fact]
    public void ChannelsAreIndependentAndChunkingDoesNotMatter()
    {
        var resampler = new SincResampler(48000, 48000);
        const int Frames = 2000;
        var planar = new float[2 * Frames];
        var random = new Random(7);
        for (int i = 0; i < Frames; i++)
        {
            planar[i] = (float)Math.Sin(i * 0.05);
            planar[Frames + i] = (float)random.NextDouble();
        }

        // One pass in big chunks, one in small uneven chunks: the results must be identical.
        float[] big = ResampleStereo(resampler, planar, Frames, 1.003, [256]);
        float[] small = ResampleStereo(resampler, planar, Frames, 1.003, [1, 7, 64, 3, 100]);
        Assert.True(small.Length > 3000);
        for (int i = 0; i < Math.Min(big.Length, small.Length); i++)
        {
            Assert.Equal(big[i], small[i], 5);
        }

        // And the left channel must equal a mono pass over the same data.
        float[] mono = Resample(resampler, planar.AsSpan(0, Frames).ToArray(), 1.003);
        for (int i = 0; i < mono.Length && (2 * i) < big.Length; i++)
        {
            Assert.Equal(mono[i], big[2 * i], 5);
        }
    }

    [Fact]
    public void WindowSizingIsConsistent()
    {
        var resampler = new SincResampler(48000, 48000);
        for (int window = 0; window < 400; window += 7)
        {
            foreach (double phase in new[] { 0.0, 0.3, 0.999 })
            {
                int frames = resampler.MaxOutputFrames(window, phase, 1.004, 256);
                Assert.True(resampler.WindowFramesNeeded(frames, phase, 1.004) <= window);
                if (frames < 256)
                {
                    Assert.True(resampler.WindowFramesNeeded(frames + 1, phase, 1.004) > window);
                }
            }
        }
    }

    internal static float[] Resample(SincResampler resampler, float[] input, double step)
    {
        var result = new List<float>();
        var chunk = new float[SincResampler.MaxChunkFrames];
        int offset = 0;
        double phase = 0;
        while (true)
        {
            int frames = resampler.MaxOutputFrames(input.Length - offset, phase, step, SincResampler.MaxChunkFrames);
            if (frames == 0)
            {
                return [.. result];
            }

            int needed = resampler.WindowFramesNeeded(frames, phase, step);
            offset += resampler.Process(input.AsSpan(offset, needed), needed, 1, frames, ref phase, step, chunk);
            result.AddRange(chunk.AsSpan(0, frames));
        }
    }

    private static float[] ResampleStereo(SincResampler resampler, float[] planar, int frames, double step, int[] chunkSizes)
    {
        var result = new List<float>();
        var chunk = new float[2 * SincResampler.MaxChunkFrames];
        var window = new float[2 * 600];
        int offset = 0, turn = 0;
        double phase = 0;
        while (true)
        {
            int want = chunkSizes[turn++ % chunkSizes.Length];
            int count = resampler.MaxOutputFrames(frames - offset, phase, step, want);
            if (count < want)
            {
                return [.. result];
            }

            int needed = resampler.WindowFramesNeeded(count, phase, step);
            planar.AsSpan(offset, needed).CopyTo(window);
            planar.AsSpan(frames + offset, needed).CopyTo(window.AsSpan(needed));
            offset += resampler.Process(window, needed, 2, count, ref phase, step, chunk);
            result.AddRange(chunk.AsSpan(0, count * 2));
        }
    }

    /// <summary>Least-squares fit of a sine of known frequency. Returns its amplitude and the ratio of its power to what is left over.</summary>
    private static (double Amplitude, double SnrDb) FitSine(float[] signal, double cyclesPerFrame)
    {
        // Leave the ends out: the first and last few frames lean on input that was never there.
        int from = 200, to = signal.Length - 200;
        double ss = 0, cc = 0, sc = 0, ys = 0, yc = 0;
        for (int i = from; i < to; i++)
        {
            double s = Math.Sin(2 * Math.PI * cyclesPerFrame * i), c = Math.Cos(2 * Math.PI * cyclesPerFrame * i);
            ss += s * s;
            cc += c * c;
            sc += s * c;
            ys += signal[i] * s;
            yc += signal[i] * c;
        }

        double det = (ss * cc) - (sc * sc);
        double a = ((ys * cc) - (yc * sc)) / det, b = ((yc * ss) - (ys * sc)) / det;
        double noise = 0, power = 0;
        for (int i = from; i < to; i++)
        {
            double fit = (a * Math.Sin(2 * Math.PI * cyclesPerFrame * i)) + (b * Math.Cos(2 * Math.PI * cyclesPerFrame * i));
            noise += (signal[i] - fit) * (signal[i] - fit);
            power += fit * fit;
        }

        return (Math.Sqrt((a * a) + (b * b)), 10 * Math.Log10(power / Math.Max(noise, 1e-30)));
    }
}

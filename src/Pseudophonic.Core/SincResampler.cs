using System.Collections.Concurrent;
using System.Numerics;

namespace Pseudophonic.Core;

/// <summary>
/// Fractional sample-rate converter: a Kaiser-windowed sinc low-pass, stored as a table of 512 sub-sample
/// phases with linear interpolation between neighbouring phases, so the read position can be any real number.
/// </summary>
/// <remarks>
/// <para>
/// One design covers both jobs the engine has. Tracking clock drift needs a ratio that moves continuously
/// within a fraction of a percent of 1, which the interpolated table gives without any pitch stepping. A fixed
/// rate mismatch (44100 to 48000, say) needs real image and alias rejection, which a cubic or Hermite
/// interpolator does not give (its images are only some 40 dB down at high frequencies) but a 32-tap sinc
/// does (about 90 dB). When converting down, the cut-off is lowered to the output's Nyquist frequency and the
/// filter is lengthened to keep the transition band from growing.
/// </para>
/// <para>
/// The converter itself keeps no audio. The caller hands it a window of source frames, one channel after
/// another, and a read position within the window, and gets back how far to move the window on. Output frame
/// <c>j</c> is the source signal at window position <c>phase + j * step + Taps / 2 - 1</c>.
/// </para>
/// </remarks>
public sealed class SincResampler
{
    /// <summary>Largest number of output frames one call to <see cref="Process"/> may produce.</summary>
    public const int MaxChunkFrames = 256;

    private const int PhaseCount = 512;
    private const double KaiserBeta = 9.0;

    private static readonly ConcurrentDictionary<(int Taps, long Cutoff), float[]> Tables = new();

    private readonly float[] _table;
    private readonly float[] _coefficients;
    private readonly int[] _indices;

    /// <param name="sourceRate">Sample rate of the frames going in.</param>
    /// <param name="outputRate">Sample rate of the frames coming out.</param>
    public SincResampler(int sourceRate, int outputRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputRate, 1);
        NominalStep = (double)sourceRate / outputRate;

        // 32 taps when the rates are about equal or the output is faster. Converting down needs a lower
        // cut-off, and so a longer filter for the same sharpness.
        Taps = NominalStep <= 1.25 ? 32 : NominalStep <= 2.5 ? 64 : 96;

        // Cut-off as a fraction of the source Nyquist frequency, a touch below the lower of the two
        // Nyquist frequencies so that the -6 dB point sits just inside the band.
        double cutoff = 0.98 * Math.Min(1.0, 1.0 / NominalStep);
        _table = Tables.GetOrAdd((Taps, (long)Math.Round(cutoff * 1e9)), key => BuildTable(key.Taps, key.Cutoff / 1e9));
        _coefficients = new float[MaxChunkFrames * Taps];
        _indices = new int[MaxChunkFrames];
    }

    /// <summary>Length of the filter in source frames.</summary>
    public int Taps { get; }

    /// <summary>Source frames per output frame when neither clock drifts.</summary>
    public double NominalStep { get; }

    /// <summary>Whole source frames between the start of a window and the instant the first output frame represents, when the phase is zero.</summary>
    public int CentreOffset => (Taps / 2) - 1;

    /// <summary>Number of source frames the window must hold to produce <paramref name="outputFrames"/> frames.</summary>
    public int WindowFramesNeeded(int outputFrames, double phase, double step) =>
        outputFrames <= 0 ? 0 : (int)Math.Floor(phase + ((outputFrames - 1) * step)) + Taps;

    /// <summary>The most output frames a window of <paramref name="windowFrames"/> source frames can produce, up to <paramref name="limit"/>.</summary>
    public int MaxOutputFrames(int windowFrames, double phase, double step, int limit)
    {
        if (windowFrames < Taps || limit <= 0)
        {
            return 0;
        }

        int frames = (int)Math.Min(limit, Math.Ceiling((windowFrames - Taps + 1 - phase) / step));
        while (frames > 0 && WindowFramesNeeded(frames, phase, step) > windowFrames)
        {
            frames--;
        }

        return Math.Max(frames, 0);
    }

    /// <summary>
    /// Produce <paramref name="outputFrames"/> interleaved frames from a window of source frames.
    /// </summary>
    /// <param name="window">Source frames, not interleaved: channel <c>c</c> occupies <c>window[c * stride ..]</c>.</param>
    /// <param name="stride">Distance between the starts of successive channels in <paramref name="window"/>.</param>
    /// <param name="channels">Number of channels in both the window and the output.</param>
    /// <param name="outputFrames">Frames to produce, at most <see cref="MaxChunkFrames"/>.</param>
    /// <param name="phase">Read position within the window, 0 up to 1. Updated for the next call.</param>
    /// <param name="step">Source frames to advance per output frame.</param>
    /// <param name="output">Receives <paramref name="outputFrames"/> interleaved frames.</param>
    /// <returns>The number of whole source frames to drop from the front of the window before the next call.</returns>
    public int Process(ReadOnlySpan<float> window, int stride, int channels, int outputFrames, ref double phase, double step, Span<float> output)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(outputFrames, MaxChunkFrames);
        if (outputFrames <= 0)
        {
            return 0;
        }

        int taps = Taps;
        if (stride < WindowFramesNeeded(outputFrames, phase, step) || window.Length < stride * channels)
        {
            throw new ArgumentException("The window is too short for the requested output.", nameof(window));
        }

        // Work out each output frame's filter once, then run every channel through it.
        ReadOnlySpan<float> table = _table;
        Span<float> coefficients = _coefficients.AsSpan(0, outputFrames * taps);
        for (int j = 0; j < outputFrames; j++)
        {
            double position = phase + (j * step);
            int index = (int)position;
            double scaled = (position - index) * PhaseCount;
            int tablePhase = (int)scaled;
            float blend = (float)(scaled - tablePhase);
            _indices[j] = index;
            ReadOnlySpan<float> lower = table.Slice(tablePhase * taps, taps);
            ReadOnlySpan<float> upper = table.Slice((tablePhase + 1) * taps, taps);
            Span<float> target = coefficients.Slice(j * taps, taps);
            int k = 0;
            if (Vector.IsHardwareAccelerated)
            {
                var blendVector = new Vector<float>(blend);
                for (; k <= taps - Vector<float>.Count; k += Vector<float>.Count)
                {
                    var a = new Vector<float>(lower[k..]);
                    var b = new Vector<float>(upper[k..]);
                    (a + ((b - a) * blendVector)).CopyTo(target[k..]);
                }
            }

            for (; k < taps; k++)
            {
                target[k] = lower[k] + ((upper[k] - lower[k]) * blend);
            }
        }

        for (int c = 0; c < channels; c++)
        {
            ReadOnlySpan<float> source = window.Slice(c * stride, stride);
            for (int j = 0; j < outputFrames; j++)
            {
                output[(j * channels) + c] = Dot(coefficients.Slice(j * taps, taps), source.Slice(_indices[j], taps));
            }
        }

        double end = phase + (outputFrames * step);
        int advance = (int)end;
        phase = end - advance;
        return advance;
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int k = 0;
        float sum = 0;
        if (Vector.IsHardwareAccelerated)
        {
            Vector<float> accumulator = Vector<float>.Zero;
            for (; k <= a.Length - Vector<float>.Count; k += Vector<float>.Count)
            {
                accumulator += new Vector<float>(a[k..]) * new Vector<float>(b[k..]);
            }

            sum = Vector.Sum(accumulator);
        }

        for (; k < a.Length; k++)
        {
            sum += a[k] * b[k];
        }

        return sum;
    }

    /// <summary>
    /// Table of <c>PhaseCount + 1</c> filters of <paramref name="taps"/> coefficients. Filter <c>p</c> is the
    /// windowed sinc sampled for a read position <c>p / PhaseCount</c> of the way from one source frame to the next.
    /// The extra last row equals the first row moved along one tap, which lets interpolation run off the end.
    /// </summary>
    private static float[] BuildTable(int taps, double cutoff)
    {
        var table = new float[(PhaseCount + 1) * taps];
        double halfLength = taps / 2.0;
        double windowScale = 1.0 / BesselI0(KaiserBeta);
        var row = new double[taps];
        for (int p = 0; p <= PhaseCount; p++)
        {
            double fraction = (double)p / PhaseCount;
            double sum = 0;
            for (int k = 0; k < taps; k++)
            {
                // Time of this tap relative to the instant being reconstructed, in source frames.
                double t = k - ((taps / 2) - 1) - fraction;
                double x = t / halfLength;
                double window = Math.Abs(x) >= 1 ? 0 : BesselI0(KaiserBeta * Math.Sqrt(1 - (x * x))) * windowScale;
                double arg = Math.PI * cutoff * t;
                double sinc = Math.Abs(arg) < 1e-12 ? 1 : Math.Sin(arg) / arg;
                row[k] = cutoff * sinc * window;
                sum += row[k];
            }

            // Unit gain at DC for every phase, so a steady level does not ripple as the phase moves.
            for (int k = 0; k < taps; k++)
            {
                table[(p * taps) + k] = (float)(row[k] / sum);
            }
        }

        return table;
    }

    /// <summary>Modified Bessel function of the first kind, order zero, by its power series.</summary>
    private static double BesselI0(double x)
    {
        double sum = 1;
        double term = 1;
        double halfX = x / 2;
        for (int n = 1; n < 64; n++)
        {
            term *= (halfX / n) * (halfX / n);
            sum += term;
            if (term < sum * 1e-16)
            {
                break;
            }
        }

        return sum;
    }
}

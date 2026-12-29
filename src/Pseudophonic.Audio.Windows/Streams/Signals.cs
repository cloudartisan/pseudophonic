namespace Pseudophonic.Audio.Windows.Streams;

/// <summary>Small test-signal helpers shared by the tone player, the calibration and the click test.</summary>
internal static class Signals
{
    public static float DbToLinear(double db) => (float)Math.Pow(10, db / 20);

    public static double LinearToDb(double linear) => linear <= 1e-10 ? -200 : 20 * Math.Log10(linear);

    /// <summary>A short decaying 2 kHz burst with peak 1.0: sharp enough to place by ear, gentle on small speakers.</summary>
    public static float[] BuildClick(int sampleRate)
    {
        int length = Math.Max(8, sampleRate * 4 / 1000);
        float[] click = new float[length];
        double decay = sampleRate * 0.0008;
        for (int i = 0; i < length; i++)
        {
            click[i] = (float)(Math.Sin(2 * Math.PI * 2000 * i / sampleRate) * Math.Exp(-i / decay));
        }
        return click;
    }

    /// <summary>A sine tone with 10 ms fades at each end, peak 1.0.</summary>
    public static float[] BuildTone(int sampleRate, double frequencyHz, double durationMs)
    {
        int length = Math.Max(1, (int)(sampleRate * durationMs / 1000));
        int fade = Math.Max(1, Math.Min(length / 2, sampleRate / 100));
        float[] tone = new float[length];
        for (int i = 0; i < length; i++)
        {
            double envelope = Math.Min(1.0, Math.Min(i, length - 1 - i) / (double)fade);
            tone[i] = (float)(Math.Sin(2 * Math.PI * frequencyHz * i / sampleRate) * envelope);
        }
        return tone;
    }
}

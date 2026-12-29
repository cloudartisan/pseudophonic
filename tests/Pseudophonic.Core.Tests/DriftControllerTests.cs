using Pseudophonic.Core;

namespace Pseudophonic.Core.Tests;

public class DriftControllerTests
{
    /// <summary>
    /// The buffer as the controller sees it: the delay error grows at the clock offset and shrinks at whatever
    /// correction is applied.
    /// </summary>
    private static (double Error, double PeakError, double PeakStepPpm) Simulate(DriftController controller, double driftPpm, double seconds, double startError = 0, double noise = 0)
    {
        const double Dt = 0.01;
        var random = new Random(3);
        double error = startError, peak = 0, peakStep = 0, previous = controller.RateRatio;
        for (double t = 0; t < seconds; t += Dt)
        {
            double measured = error + (noise * ((random.NextDouble() * 2) - 1));
            double ratio = controller.Update(measured, Dt);
            error += ((driftPpm * 1e-6) - (ratio - 1)) * Dt;
            peak = Math.Max(peak, Math.Abs(error));
            peakStep = Math.Max(peakStep, Math.Abs(ratio - previous) * 1e6);
            previous = ratio;
        }

        return (error, peak, peakStep);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(-150)]
    [InlineData(1000)]
    [InlineData(0)]
    public void LearnsTheClockOffsetAndHoldsTheErrorNearZero(double driftPpm)
    {
        var controller = new DriftController(0.005);
        (double error, double peak, _) = Simulate(controller, driftPpm, 60);
        Assert.InRange(controller.EstimatedDriftPpm, driftPpm - 5, driftPpm + 5);
        Assert.InRange(Math.Abs(error), 0, 2 * DriftController.DefaultDeadbandSeconds);

        // Critically damped: the error from a standing start peaks at drift / (e * w), plus a little for the smoothing lag.
        double bound = (Math.Abs(driftPpm) * 1e-6 / (Math.E * DriftController.DefaultNaturalFrequency) * 1.5) + 1e-4;
        Assert.True(peak < bound, $"peak error {peak * 1000:F3} ms exceeds {bound * 1000:F3} ms");
    }

    [Fact]
    public void AnInitialOffsetIsRemovedWithoutOvershootingFar()
    {
        var controller = new DriftController(0.005);
        const double Dt = 0.01;
        double error = 0.002, lowest = error;
        for (double t = 0; t < 60; t += Dt)
        {
            error -= (controller.Update(error, Dt) - 1) * Dt;
            lowest = Math.Min(lowest, error);
        }

        Assert.InRange(error, -1e-4, 1e-4);
        Assert.True(lowest > -0.0005, $"overshoot to {lowest * 1000:F3} ms");
    }

    [Fact]
    public void MeasurementJitterBarelyMovesTheRatio()
    {
        // A millisecond of jitter on every measurement, and a real 200 ppm offset underneath it.
        var controller = new DriftController(0.005);
        Simulate(controller, 200, 60, noise: 0.001);
        (double error, _, double peakStepPpm) = Simulate(controller, 200, 60, noise: 0.001);
        Assert.InRange(controller.EstimatedDriftPpm, 170, 230);
        Assert.InRange(Math.Abs(error), 0, 0.0003);
        Assert.InRange(controller.RateRatio, 1 + 100e-6, 1 + 300e-6);

        // The ratio moves in tiny steps: a few ppm per update is far below anything audible as wobble.
        Assert.True(peakStepPpm < 15, $"ratio jumped {peakStepPpm:F1} ppm in one update");
    }

    [Fact]
    public void NeverLeavesItsLimitsAndRecoversFromSaturation()
    {
        var controller = new DriftController(0.005);
        for (int i = 0; i < 5000; i++)
        {
            Assert.InRange(controller.Update(0.5, 0.01), 0.995, 1.005);
        }

        Assert.Equal(1.005, controller.RateRatio, 9);
        Assert.InRange(controller.EstimatedDriftPpm, -5000, 5000);

        // Once the error has gone the ratio must come back promptly rather than stay wound up.
        (double error, _, _) = Simulate(controller, 100, 60);
        Assert.InRange(Math.Abs(error), 0, 2e-4);
        Assert.InRange(controller.EstimatedDriftPpm, 90, 110);
    }

    [Fact]
    public void ErrorsInsideTheDeadbandAreIgnored()
    {
        var controller = new DriftController(0.005);
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal(1.0, controller.Update(0.8 * DriftController.DefaultDeadbandSeconds, 0.01));
        }
    }

    [Fact]
    public void RealignKeepsWhatWasLearntAndResetForgetsIt()
    {
        var controller = new DriftController(0.005);
        Simulate(controller, 300, 60);
        double learnt = controller.EstimatedDriftPpm;
        controller.Realign();
        Assert.Equal(learnt, controller.EstimatedDriftPpm);
        Assert.Equal(1 + (learnt * 1e-6), controller.RateRatio, 12);
        Assert.Equal(0, controller.SmoothedErrorSeconds);
        controller.Reset();
        Assert.Equal(0, controller.EstimatedDriftPpm);
        Assert.Equal(1, controller.RateRatio);
    }

    [Fact]
    public void BadInputIsIgnored()
    {
        var controller = new DriftController(0.005);
        Assert.Equal(1, controller.Update(double.NaN, 0.01));
        Assert.Equal(1, controller.Update(0.01, 0));
        Assert.Equal(1, controller.Update(double.PositiveInfinity, 0.01));
    }
}

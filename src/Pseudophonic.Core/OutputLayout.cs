namespace Pseudophonic.Core;

/// <summary>Works out directions for a row of devices from nothing more than their left-to-right order.</summary>
public static class OutputLayout
{
    /// <summary>Angle one monitor takes up from a normal seat: about right for 24 to 27 inch screens at arm's length.</summary>
    public const double DefaultDegreesPerDevice = 30;

    /// <summary>A monitor's speakers sit some way in from its edges, so they span this fraction of its angle.</summary>
    public const double SpeakerWidthFraction = 0.6;

    /// <summary>
    /// Azimuth and width for each of <paramref name="count"/> devices placed edge to edge, left to right,
    /// centred on straight ahead.
    /// </summary>
    /// <param name="count">Number of devices.</param>
    /// <param name="totalArcDegrees">
    /// Angle the whole row covers. When null it is 30 degrees per device, reduced if necessary so that the
    /// outermost devices stay within the front arc (<see cref="MixMatrixBuilder.FrontLimitDegrees"/>).
    /// </param>
    public static IReadOnlyList<(double AzimuthDegrees, double WidthDegrees)> Arrange(int count, double? totalArcDegrees = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var result = new (double, double)[count];
        if (count == 0)
        {
            return result;
        }

        double perDevice;
        if (totalArcDegrees is double arc && double.IsFinite(arc) && arc > 0)
        {
            perDevice = Math.Min(arc, 360) / count;
        }
        else
        {
            perDevice = DefaultDegreesPerDevice;
            if (count > 1)
            {
                perDevice = Math.Min(perDevice, 2 * MixMatrixBuilder.FrontLimitDegrees / (count - 1));
            }
        }

        for (int i = 0; i < count; i++)
        {
            double azimuth = (i - ((count - 1) / 2.0)) * perDevice;
            result[i] = (Math.Round(azimuth, 3), Math.Round(perDevice * SpeakerWidthFraction, 3));
        }

        return result;
    }

    /// <summary>
    /// Returns copies of the given outputs, which must be in left-to-right order, with azimuth and width filled in.
    /// Disabled outputs keep their settings and take up no room.
    /// </summary>
    public static IReadOnlyList<OutputConfig> Arrange(IReadOnlyList<OutputConfig> leftToRight, double? totalArcDegrees = null)
    {
        ArgumentNullException.ThrowIfNull(leftToRight);
        int enabled = 0;
        foreach (OutputConfig output in leftToRight)
        {
            enabled += output.Enabled ? 1 : 0;
        }

        IReadOnlyList<(double AzimuthDegrees, double WidthDegrees)> places = Arrange(enabled, totalArcDegrees);
        var result = new OutputConfig[leftToRight.Count];
        int next = 0;
        for (int i = 0; i < result.Length; i++)
        {
            OutputConfig output = leftToRight[i];
            if (output.Enabled)
            {
                (double azimuth, double width) = places[next++];
                output = output with { AzimuthDegrees = azimuth, WidthDegrees = width };
            }

            result[i] = output;
        }

        return result;
    }
}

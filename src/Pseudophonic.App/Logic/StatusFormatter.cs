using System.Globalization;
using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App;

/// <summary>One line of the live status table.</summary>
public sealed record StatusRow(string Id, string Name, string State, string Buffered, string Drift, string Underruns);

/// <summary>Turns diagnostics into the short texts the status page shows.</summary>
public static class StatusFormatter
{
    public static IReadOnlyList<StatusRow> Rows(SessionDiagnostics? diagnostics, AppStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var rows = new List<StatusRow>();
        if (diagnostics == null)
        {
            foreach (OutputStatus output in status.Outputs)
            {
                rows.Add(new StatusRow(output.Id, output.Name, StateText(output.State), "", "", ""));
            }

            return rows;
        }

        CultureInfo culture = CultureInfo.CurrentCulture;
        foreach (OutputDiagnostics output in diagnostics.Outputs)
        {
            bool live = output.State == OutputState.Running && output.Engine != null;
            rows.Add(new StatusRow(
                output.DeviceId,
                output.Name,
                StateText(output.State),
                live ? output.Engine!.BufferedMs.ToString("F0", culture) + " ms" : "",
                live ? output.Engine!.EstimatedDriftPpm.ToString("+0;-0;0", culture) + " ppm" : "",
                output.Engine != null ? output.Engine.Underruns.ToString("N0", culture) : ""));
        }

        return rows;
    }

    public static string StateText(OutputState state) => state switch
    {
        OutputState.Running => "Playing",
        OutputState.WaitingForDevice => "Not connected",
        _ => "Stopped",
    };

    /// <summary>A line describing what is being captured, for example "Speakers (VB-Audio Virtual Cable): 5.1 surround, 48000 Hz".</summary>
    public static string SourceLine(SessionDiagnostics? diagnostics, AppStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (diagnostics?.Source is not { Channels: > 0 } source)
        {
            return status.SourceName.Length > 0 ? $"Source: {status.SourceName}" : "Source: not open";
        }

        string layout = source.Channels switch
        {
            1 => "mono",
            2 => "stereo",
            6 => "5.1 surround",
            8 => "7.1 surround",
            _ => $"{source.Channels} channels",
        };
        string name = source.Name ?? status.SourceName;
        return string.Create(CultureInfo.CurrentCulture, $"Source: {name}: {layout}, {source.SampleRate} Hz");
    }
}

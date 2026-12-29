using System.Globalization;
using System.Text;
using Pseudophonic.Core;

namespace Pseudophonic.Audio.Windows;

/// <summary>
/// Ready-made steps for a command-line tool or an integration test: list the devices, run a session
/// for a while and collect diagnostics. Everything here blocks the calling thread.
/// </summary>
public static class AudioHarness
{
    /// <summary>Lists the active playback devices as readable text, one block per device.</summary>
    /// <param name="catalogue">The catalogue to read. Null to use the real Windows devices.</param>
    public static string DescribeEndpoints(IAudioDeviceCatalogue? catalogue = null)
    {
        bool own = catalogue == null;
        catalogue ??= new WasapiDeviceCatalogue();
        try
        {
            IReadOnlyList<AudioEndpointInfo> endpoints = catalogue.GetRenderEndpoints();
            CultureInfo inv = CultureInfo.InvariantCulture;
            StringBuilder text = new();
            text.AppendLine(inv, $"{endpoints.Count} active playback device(s)");
            foreach (AudioEndpointInfo e in endpoints)
            {
                text.AppendLine();
                text.AppendLine(e.FriendlyName);
                text.AppendLine(inv, $"  id: {e.Id}");
                text.AppendLine(inv, $"  description: {e.Description}; adapter: {e.InterfaceName}; form factor: {e.FormFactor}");
                text.AppendLine(inv, $"  mix format: {e.SampleRate} Hz, {e.Channels} ch, mask 0x{e.ChannelMask:X}, {e.BitsPerSample}-bit");
                List<string> notes = new();
                if (e.IsDefault)
                {
                    notes.Add("default device");
                }
                if (e.IsDefaultCommunications)
                {
                    notes.Add("default communications device");
                }
                if (e.IsVirtualCable)
                {
                    notes.Add(e.IsVirtualCableSurround ? "virtual cable, 5.1" : $"virtual cable, NOT 5.1 ({e.Channels} channels)");
                }
                if (notes.Count > 0)
                {
                    text.AppendLine(inv, $"  {string.Join("; ", notes)}");
                }
            }
            return text.ToString();
        }
        finally
        {
            if (own)
            {
                catalogue.Dispose();
            }
        }
    }

    /// <summary>
    /// Runs a session for the given time and returns the diagnostics taken just before it stops.
    /// State changes, errors and periodic diagnostics are written to <paramref name="log"/> as they happen.
    /// </summary>
    /// <param name="sourceDeviceId">Endpoint id of the device to capture.</param>
    /// <param name="outputs">Devices to play on.</param>
    /// <param name="engineOptions">Passed to the engine.</param>
    /// <param name="engineFactory">Creates the engine.</param>
    /// <param name="duration">How long to run.</param>
    /// <param name="log">Receives progress text. Null for none.</param>
    /// <param name="options">Windows-side settings. Null for the defaults.</param>
    /// <param name="reportInterval">How often to write diagnostics while running. Null for only at the end.</param>
    /// <param name="whileRunning">Called once on another thread when the session first reaches Running, for example to play a test tone into the source.</param>
    /// <param name="cancellationToken">Ends the run early.</param>
    public static SessionDiagnostics RunSession(
        string sourceDeviceId,
        IReadOnlyList<OutputSpec> outputs,
        EngineOptions engineOptions,
        ISyncEngineFactory engineFactory,
        TimeSpan duration,
        TextWriter? log = null,
        AudioSessionOptions? options = null,
        TimeSpan? reportInterval = null,
        Action<AudioSession>? whileRunning = null,
        CancellationToken cancellationToken = default)
    {
        object gate = new();
        void Log(string line)
        {
            if (log == null)
            {
                return;
            }
            lock (gate)
            {
                log.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[{DateTime.Now:HH:mm:ss.fff}] {line}"));
            }
        }

        using AudioSession session = new(sourceDeviceId, outputs, engineOptions, engineFactory, options);
        int callbackStarted = 0;
        session.StateChanged += (_, e) =>
        {
            Log($"session: {e.State}");
            if (e.State == SessionState.Running && whileRunning != null && Interlocked.Exchange(ref callbackStarted, 1) == 0)
            {
                Task.Run(() =>
                {
                    try
                    {
                        whileRunning(session);
                    }
                    catch (Exception ex)
                    {
                        Log($"whileRunning callback failed: {ex.Message}");
                    }
                });
            }
        };
        session.OutputStateChanged += (_, e) => Log($"output '{e.Name}': {e.State}");
        session.ErrorOccurred += (_, e) => Log($"error{(e.WillRetry ? " (will retry)" : " (fatal)")}: {e.Message}");

        session.Start();
        long end = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        long nextReport = reportInterval is { } interval ? Environment.TickCount64 + (long)interval.TotalMilliseconds : long.MaxValue;
        while (Environment.TickCount64 < end && !cancellationToken.IsCancellationRequested)
        {
            Thread.Sleep(50);
            if (Environment.TickCount64 >= nextReport)
            {
                nextReport += (long)reportInterval!.Value.TotalMilliseconds;
                Log("diagnostics:" + Environment.NewLine + DiagnosticsFormatter.Format(session.GetDiagnostics()));
            }
            if (session.State == SessionState.Stopped)
            {
                // The session gave up (a fatal error was logged). There is nothing more to wait for.
                break;
            }
        }

        SessionDiagnostics result = session.GetDiagnostics();
        session.Stop();
        // Give queued event callbacks a moment to reach the log before the caller closes it.
        Thread.Sleep(100);
        Log("final diagnostics:" + Environment.NewLine + DiagnosticsFormatter.Format(result));
        return result;
    }
}

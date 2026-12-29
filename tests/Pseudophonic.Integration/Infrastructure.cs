using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pseudophonic.Integration;

internal enum Status
{
    Pass,
    Fail,
    Warn,
    Skip,
    Info,
}

/// <summary>One line of the result table.</summary>
internal sealed record Row(string Check, string Name, Status Status, bool Required, string Detail);

/// <summary>Time in 100 ns units of the performance counter, the same scale WASAPI stamps packets with.</summary>
internal static class Clock
{
    public static long NowHns()
    {
        long ticks = Stopwatch.GetTimestamp();
        long frequency = Stopwatch.Frequency;
        return ((ticks / frequency) * 10_000_000) + ((ticks % frequency) * 10_000_000 / frequency);
    }

    public static double Ms(long hns) => hns / 10_000.0;
}

/// <summary>
/// Remembers every exception carrying an HRESULT that means the COM plumbing itself is wrong, even when
/// the code under test catches and swallows it.
/// </summary>
internal static class CriticalErrors
{
    public const int NotInitialised = unchecked((int)0x800401F0);
    public const int NoInterface = unchecked((int)0x80004002);

    private static readonly ConcurrentQueue<string> Seen = new();
    private static int _suppressed;

    public static void Install()
    {
        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
    }

    public static bool IsCritical(int hresult) => hresult is NotInitialised or NoInterface;

    public static void Record(string what)
    {
        if (Volatile.Read(ref _suppressed) == 0)
        {
            Seen.Enqueue(what);
        }
    }

    /// <summary>Experiments that poke at undocumented interfaces may see E_NOINTERFACE legitimately.</summary>
    public static IDisposable Suppress()
    {
        Interlocked.Increment(ref _suppressed);
        return new Scope();
    }

    public static string[] Drain()
    {
        List<string> all = new();
        while (Seen.TryDequeue(out string? item))
        {
            all.Add(item);
        }
        return all.ToArray();
    }

    private static void OnFirstChance(object? sender, FirstChanceExceptionEventArgs e)
    {
        try
        {
            if (IsCritical(e.Exception.HResult))
            {
                Record($"{e.Exception.GetType().Name} 0x{unchecked((uint)e.Exception.HResult):X8}: {e.Exception.Message}");
            }
        }
        catch (Exception)
        {
            // Never let the detector itself fail the process.
        }
    }

    private sealed class Scope : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                Interlocked.Decrement(ref _suppressed);
            }
        }
    }
}

/// <summary>What a check uses to report results. Every row is written to disk at once, so a crash loses nothing.</summary>
internal sealed class Ctx
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly List<Row> _rows = new();
    private readonly object _gate = new();
    private readonly string _rowsPath;

    public Ctx(string check, string outDir)
    {
        Check = check;
        OutDir = outDir;
        Directory.CreateDirectory(outDir);
        _rowsPath = RowsPath(outDir, check);
        Save();
    }

    public string Check { get; }

    public string OutDir { get; }

    public bool AnyRequiredFailure
    {
        get
        {
            lock (_gate)
            {
                return _rows.Any(r => r.Status == Status.Fail && r.Required);
            }
        }
    }

    public static string RowsPath(string outDir, string check) => Path.Combine(outDir, $"rows-{check}.json");

    public static List<Row> LoadRows(string outDir, string check)
    {
        string path = RowsPath(outDir, check);
        if (!File.Exists(path))
        {
            return new List<Row>();
        }
        try
        {
            return JsonSerializer.Deserialize<List<Row>>(File.ReadAllText(path), Json) ?? new List<Row>();
        }
        catch (JsonException)
        {
            return new List<Row>();
        }
    }

    public void Log(string line)
    {
        lock (_gate)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[{DateTime.Now:HH:mm:ss.fff}] {line}"));
            Console.Out.Flush();
        }
    }

    public void Pass(string name, string detail) => Add(name, Status.Pass, true, detail);

    public void Fail(string name, string detail) => Add(name, Status.Fail, true, detail);

    public void Warn(string name, string detail) => Add(name, Status.Warn, false, detail);

    public void Skip(string name, string detail) => Add(name, Status.Skip, false, detail);

    public void Info(string name, string detail) => Add(name, Status.Info, false, detail);

    /// <summary>A required check: failing it fails the run.</summary>
    public bool Require(string name, bool ok, string detail)
    {
        Add(name, ok ? Status.Pass : Status.Fail, true, detail);
        return ok;
    }

    /// <summary>A timing-sensitive or informative check: failing it only warns.</summary>
    public bool Soft(string name, bool ok, string detail)
    {
        Add(name, ok ? Status.Pass : Status.Warn, false, detail);
        return ok;
    }

    /// <summary>Turns any critical HRESULT seen since the last call into a required failure.</summary>
    public void ReportCriticalErrors()
    {
        string[] critical = CriticalErrors.Drain();
        if (critical.Length > 0)
        {
            Fail("critical HRESULT", string.Join("; ", critical.Distinct().Take(5)) + (critical.Length > 5 ? $" (and {critical.Length - 5} more)" : ""));
        }
    }

    public bool WaitUntil(Func<bool> condition, int timeoutMs, int pollMs = 50)
    {
        long end = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (condition())
            {
                return true;
            }
            if (Environment.TickCount64 >= end)
            {
                return false;
            }
            Thread.Sleep(pollMs);
        }
    }

    public string ArtefactPath(string fileName) => Path.Combine(OutDir, fileName);

    public void WriteArtefact(string fileName, string text)
    {
        File.WriteAllText(ArtefactPath(fileName), text, new UTF8Encoding(false));
    }

    private void Add(string name, Status status, bool required, string detail)
    {
        Row row = new(Check, name, status, required, detail);
        lock (_gate)
        {
            _rows.Add(row);
            Save();
        }
        string label = status switch
        {
            Status.Pass => "PASS",
            Status.Fail => "FAIL",
            Status.Warn => "WARN",
            Status.Skip => "SKIP",
            _ => "INFO",
        };
        Log($"{label} {Check}/{name}: {detail}");
    }

    private void Save()
    {
        File.WriteAllText(_rowsPath, JsonSerializer.Serialize(_rows, Json));
    }
}

/// <summary>Runs Windows PowerShell commands, used for Plug and Play operations.</summary>
internal static class Shell
{
    public static (int ExitCode, string Output) PowerShell(string command, int timeoutMs = 60_000)
    {
        return Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command], timeoutMs);
    }

    public static (int ExitCode, string Output) Run(string file, IReadOnlyList<string> arguments, int timeoutMs)
    {
        ProcessStartInfo info = new(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using Process process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {file}.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // Already gone.
            }
            return (-1, $"timed out after {timeoutMs} ms");
        }
        process.WaitForExit();
        string text = (stdout.Result + stderr.Result).Trim();
        return (process.ExitCode, text);
    }
}

/// <summary>
/// How many outputs the session checks use. Three is the real arrangement and the default. Setting
/// AUDIO_INTEGRATION_OUTPUTS to 2 runs them on a left and a right output only.
/// </summary>
internal static class TestConfig
{
    public static int Outputs { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("AUDIO_INTEGRATION_OUTPUTS"), out int n) && n is 2 or 3 ? n : 3;

    public static string[] Positions { get; } = Outputs == 2 ? ["left", "right"] : ["left", "middle", "right"];

    public static string Label { get; } = string.Join("/", Positions);
}

internal static class Fmt
{
    public static string Db(double value) => value <= -199 ? "silent" : value.ToString("F1", CultureInfo.InvariantCulture) + " dB";

    public static string N(double value, string format = "F1") => value.ToString(format, CultureInfo.InvariantCulture);

    public static string Hr(int hr) => $"0x{unchecked((uint)hr):X8} {Pseudophonic.Audio.Windows.Interop.HResults.Describe(hr)}";
}

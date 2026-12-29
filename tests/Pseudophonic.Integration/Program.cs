using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Pseudophonic.Integration;

/// <summary>
/// Runs Pseudophonic's audio path against real Windows audio devices and reports what happened.
/// <para>
/// Usage: Pseudophonic.Integration --out FOLDER [--only id,id] [--list]
/// </para>
/// <para>
/// Every check runs in its own child process, so a crash (an access violation in COM interop, say)
/// or a hang in one check is reported as a failure of that check and the others still run.
/// Exit code: 0 when no required check failed, 1 otherwise, 2 for a usage error.
/// </para>
/// </summary>
internal static class Program
{
    private sealed record CheckDefinition(string Id, string Title, int TimeoutSeconds, Action<Ctx> Run);

    private static readonly CheckDefinition[] Checks =
    [
        new("structs", "1. Struct sizes", 60, BasicChecks.StructSizes),
        new("enumeration", "2. Enumeration and cable detection", 90, BasicChecks.Enumeration),
        new("volumes", "Set-up: endpoint volumes", 60, BasicChecks.PrepareVolumes),
        new("tone", "3. Test tone and loopback probe", 90, BasicChecks.ToneAndProbe),
        new("cable-loopback", "3b. VB-CABLE loopback", 60, BasicChecks.CableLoopback),
        new("experiments", "Experiments: keep-alive and Initialize", 120, BasicChecks.Experiments),
        new("session", "4-6. Stereo session", 240, c => SessionChecks.Scenario(c, surround: false)),
        new("volume", "7. Volume and mute", 180, SessionChecks.Volume),
        new("surround", "8. 5.1 surround", 420, SurroundCheck.Run),
        new("device-loss", "9a. Device loss and recovery", 240, DeviceChecks.DeviceLoss),
        new("notification-lifetime", "9b. Notification lifetime", 180, DeviceChecks.NotificationLifetime),
        new("stress", "10. Lifetime stress", 360, DeviceChecks.Stress),
    ];

    // Run only when named with --only.
    private static readonly CheckDefinition[] OptionalChecks =
    [
        new("probe", "Diagnostic probe", 120, ProbeCheck.Run),
    ];

    [MTAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Pseudophonic.Integration only runs on Windows.");
            return 2;
        }

        string? outDir = null;
        string? child = null;
        HashSet<string>? only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length)
            {
                outDir = args[++i];
            }
            else if (args[i] == "--child" && i + 1 < args.Length)
            {
                child = args[++i];
            }
            else if (args[i] == "--only" && i + 1 < args.Length)
            {
                only = new HashSet<string>(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
            }
            else if (args[i] == "--list")
            {
                foreach (CheckDefinition check in Checks)
                {
                    Console.WriteLine($"{check.Id}\t{check.Title}");
                }
                return 0;
            }
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
                return 2;
            }
        }
        if (outDir == null)
        {
            Console.Error.WriteLine("Usage: Pseudophonic.Integration --out FOLDER [--only id,id] [--list]");
            return 2;
        }
        outDir = Path.GetFullPath(outDir);
        Directory.CreateDirectory(outDir);

        return child != null ? RunChild(child, outDir) : RunAll(outDir, only);
    }

    private static int RunChild(string id, string outDir)
    {
        CheckDefinition? check = Checks.Concat(OptionalChecks).FirstOrDefault(c => c.Id == id);
        if (check == null)
        {
            Console.Error.WriteLine($"Unknown check: {id}");
            return 2;
        }
        CriticalErrors.Install();
        Ctx ctx = new(id, outDir);
        try
        {
            check.Run(ctx);
        }
        catch (Exception ex)
        {
            ctx.Fail("unhandled exception", $"{ex.GetType().Name} 0x{unchecked((uint)ex.HResult):X8}: {ex.Message}");
            ctx.Log(ex.ToString());
        }
        ctx.ReportCriticalErrors();
        return ctx.AnyRequiredFailure ? 1 : 0;
    }

    private static int RunAll(string outDir, HashSet<string>? only)
    {
        string logPath = Path.Combine(outDir, "integration.log");
        using StreamWriter log = new(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        object gate = new();
        void Emit(string line)
        {
            lock (gate)
            {
                Console.WriteLine(line);
                log.WriteLine(line);
            }
        }

        List<Row> rows = new();
        string self = Environment.ProcessPath ?? throw new InvalidOperationException("The process path is unknown.");
        Stopwatch total = Stopwatch.StartNew();
        IEnumerable<CheckDefinition> selected = only == null
            ? Checks
            : Checks.Concat(OptionalChecks).Where(c => only.Contains(c.Id));
        foreach (CheckDefinition check in selected)
        {
            // Row files from an earlier run must not be mistaken for this run's results.
            File.Delete(Ctx.RowsPath(outDir, check.Id));
            Emit("");
            Emit($"===== {check.Title} ({check.Id}) =====");
            ProcessStartInfo info = new(self)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("--child");
            info.ArgumentList.Add(check.Id);
            info.ArgumentList.Add("--out");
            info.ArgumentList.Add(outDir);

            Stopwatch watch = Stopwatch.StartNew();
            using Process process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the child process.");
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    Emit(e.Data);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    Emit("[stderr] " + e.Data);
                }
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            bool finished = process.WaitForExit(check.TimeoutSeconds * 1000);
            if (!finished)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Already gone.
                }
            }
            process.WaitForExit();

            List<Row> checkRows = Ctx.LoadRows(outDir, check.Id);
            if (!finished)
            {
                checkRows.Add(new Row(check.Id, "process", Status.Fail, true, $"HUNG: killed after {check.TimeoutSeconds} s"));
            }
            else if (process.ExitCode is not (0 or 1))
            {
                checkRows.Add(new Row(check.Id, "process", Status.Fail, true, $"CRASHED: exit code {DescribeExitCode(process.ExitCode)}"));
            }
            else if (checkRows.Count == 0)
            {
                checkRows.Add(new Row(check.Id, "process", Status.Fail, true, "the check reported nothing"));
            }
            Emit($"----- {check.Id} finished in {watch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} s, exit code {(finished ? DescribeExitCode(process.ExitCode) : "killed")} -----");
            rows.AddRange(checkRows);
        }

        string table = BuildTable(rows, total.Elapsed);
        Emit("");
        Emit(table);
        File.WriteAllText(Path.Combine(outDir, "summary.md"), table, new UTF8Encoding(false));
        string? stepSummary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrEmpty(stepSummary))
        {
            File.AppendAllText(stepSummary, table + Environment.NewLine, new UTF8Encoding(false));
        }

        int failed = rows.Count(r => r.Status == Status.Fail && r.Required);
        int warned = rows.Count(r => r.Status == Status.Warn);
        Emit(failed == 0
            ? $"RESULT: no required check failed ({warned} warning(s))."
            : $"RESULT: {failed} required check(s) FAILED ({warned} warning(s)).");
        return failed == 0 ? 0 : 1;
    }

    private static string DescribeExitCode(int code)
    {
        string hex = $"0x{unchecked((uint)code):X8}";
        return unchecked((uint)code) switch
        {
            0 => "0",
            1 => "1",
            0xC0000005 => $"{hex} (ACCESS VIOLATION)",
            0xC0000409 => $"{hex} (stack buffer overrun or fail-fast)",
            0xC00000FD => $"{hex} (stack overflow)",
            0xE0434352 => $"{hex} (unhandled .NET exception)",
            0x80131506 => $"{hex} (.NET execution engine error)",
            _ => hex,
        };
    }

    private static string BuildTable(List<Row> rows, TimeSpan elapsed)
    {
        StringBuilder text = new();
        int failed = rows.Count(r => r.Status == Status.Fail && r.Required);
        text.AppendLine("### Audio integration checks");
        text.AppendLine();
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"{rows.Count(r => r.Status == Status.Pass)} passed, {failed} failed, {rows.Count(r => r.Status == Status.Warn)} warnings, {rows.Count(r => r.Status == Status.Skip)} skipped, in {elapsed.TotalSeconds:F0} s. Required checks fail the run; soft checks (timing-sensitive) only warn."));
        text.AppendLine();
        text.AppendLine("| Check | Item | Result | Kind | Measurement |");
        text.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (Row row in rows)
        {
            string result = row.Status switch
            {
                Status.Pass => "PASS",
                Status.Fail => "**FAIL**",
                Status.Warn => "WARN",
                Status.Skip => "SKIP",
                _ => "info",
            };
            string kind = row.Status == Status.Info ? "" : row.Required ? "required" : "soft";
            text.AppendLine($"| {row.Check} | {Escape(row.Name)} | {result} | {kind} | {Escape(row.Detail)} |");
        }
        return text.ToString();
    }

    private static string Escape(string text)
    {
        return text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal);
    }
}

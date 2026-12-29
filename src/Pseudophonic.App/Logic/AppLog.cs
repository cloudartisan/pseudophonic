using System.Globalization;
using System.Text;

namespace Pseudophonic.App;

/// <summary>
/// A plain text log with size-based rotation: when pseudophonic.log would grow past the limit it becomes
/// pseudophonic.1.log, the previous .1 becomes .2, and so on up to a fixed number of old files.
/// Writing never throws, because logging must not be the reason the application fails.
/// </summary>
public sealed class AppLog
{
    public const string FileName = "pseudophonic.log";

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly int _keep;
    private readonly Func<DateTime> _clock;

    /// <param name="directory">Folder for the log files. Created when first needed.</param>
    /// <param name="maxBytes">Size at which the current file is rotated.</param>
    /// <param name="keep">How many rotated files to keep.</param>
    /// <param name="clock">Local time source, for tests.</param>
    public AppLog(string directory, long maxBytes = 512 * 1024, int keep = 3, Func<DateTime>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        _maxBytes = Math.Max(1, maxBytes);
        _keep = Math.Max(0, keep);
        _clock = clock ?? (() => DateTime.Now);
    }

    public string Directory => _directory;

    public string CurrentPath => Path.Combine(_directory, FileName);

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    public void Error(string message, Exception exception) => Write("ERROR", $"{message}{Environment.NewLine}{exception}");

    public void Write(string level, string message)
    {
        string line = string.Create(CultureInfo.InvariantCulture, $"{_clock():yyyy-MM-dd HH:mm:ss.fff} {level,-5} {message}{Environment.NewLine}");
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        lock (_gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(_directory);
                string path = CurrentPath;
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 0 && info.Length + bytes.Length > _maxBytes)
                {
                    Rotate();
                }

                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                stream.Write(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                // Nowhere to report it. Carry on without the log.
            }
        }
    }

    /// <summary>The end of the current log file, for the diagnostics report. Empty if it cannot be read.</summary>
    public string ReadTail(int maxBytes = 32 * 1024)
    {
        lock (_gate)
        {
            try
            {
                using var stream = new FileStream(CurrentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long start = Math.Max(0, stream.Length - Math.Max(0, maxBytes));
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string text = reader.ReadToEnd();
                if (start > 0)
                {
                    // Drop the first, probably partial, line.
                    int newline = text.IndexOf('\n');
                    text = newline >= 0 ? text[(newline + 1)..] : text;
                }

                return text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                return "";
            }
        }
    }

    private static string Numbered(string directory, int number) =>
        Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"pseudophonic.{number}.log"));

    private void Rotate()
    {
        if (_keep == 0)
        {
            File.Delete(CurrentPath);
            return;
        }

        File.Delete(Numbered(_directory, _keep));
        for (int i = _keep - 1; i >= 1; i--)
        {
            string from = Numbered(_directory, i);
            if (File.Exists(from))
            {
                File.Move(from, Numbered(_directory, i + 1), overwrite: true);
            }
        }

        File.Move(CurrentPath, Numbered(_directory, 1), overwrite: true);
    }
}

using System.Text;

namespace Pseudophonic.App;

/// <summary>
/// Gives the command-line modes somewhere to print.
/// <para>
/// Pseudophonic is a Windows-subsystem program, so Windows does not connect it to the console it was
/// started from, and the .NET Console class cannot be relied on. Two cases matter and both must work:
/// </para>
/// <para>
/// 1. Output redirected to a pipe or file (test harnesses, "Pseudophonic --version > out.txt"). The
/// standard handles are then valid pipe or disk handles, and text is written to them as UTF-8.
/// </para>
/// <para>
/// 2. Started by hand from a command prompt. There is no usable standard handle, so the program
/// attaches to the parent's console and writes to it directly.
/// </para>
/// </summary>
internal static class ConsoleBridge
{
    public static (TextWriter Output, TextWriter Error) Open()
    {
        nint outputHandle = NativeMethods.GetStdHandle(NativeMethods.StdOutputHandle);
        nint errorHandle = NativeMethods.GetStdHandle(NativeMethods.StdErrorHandle);
        bool outputRedirected = IsRedirected(outputHandle);
        bool errorRedirected = IsRedirected(errorHandle);

        // Only reach for the parent's console when something would otherwise have nowhere to go.
        // Attaching does not disturb handles that were redirected.
        bool attached = (!outputRedirected || !errorRedirected) && NativeMethods.AttachConsole(NativeMethods.AttachParentProcess);

        TextWriter output = outputRedirected ? StreamWriterFor(Console.OpenStandardOutput) : ConsoleWriter(outputHandle, attached);
        TextWriter error = errorRedirected ? StreamWriterFor(Console.OpenStandardError) : ConsoleWriter(errorHandle, attached);
        return (output, error);
    }

    private static bool IsValid(nint handle) => handle != 0 && handle != NativeMethods.InvalidHandle;

    private static bool IsRedirected(nint handle)
    {
        if (!IsValid(handle))
        {
            return false;
        }

        uint type = NativeMethods.GetFileType(handle);
        return type is NativeMethods.FileTypeDisk or NativeMethods.FileTypePipe;
    }

    /// <summary>Wraps a redirected standard stream. The stream writes with WriteFile, which suits pipes and files.</summary>
    private static TextWriter StreamWriterFor(Func<Stream> open)
    {
        try
        {
            return new StreamWriter(open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return TextWriter.Null;
        }
    }

    private static TextWriter ConsoleWriter(nint inherited, bool attached)
    {
        if (!attached)
        {
            // No console and no redirection: started from Explorer or a shortcut. Nobody is reading.
            return TextWriter.Null;
        }

        if (IsValid(inherited))
        {
            if (NativeMethods.GetConsoleMode(inherited, out _))
            {
                return new ConsoleHandleWriter(inherited);
            }

            if (NativeMethods.GetFileType(inherited) == NativeMethods.FileTypeChar)
            {
                // A character device that is not a console, in practice NUL. Honour it by printing nothing.
                return TextWriter.Null;
            }
        }

        nint console = NativeMethods.CreateFileW(
            "CONOUT$",
            NativeMethods.GenericRead | NativeMethods.GenericWrite,
            NativeMethods.FileShareRead | NativeMethods.FileShareWrite,
            0,
            NativeMethods.OpenExisting,
            0,
            0);
        return IsValid(console) ? new ConsoleHandleWriter(console) : TextWriter.Null;
    }

    /// <summary>Writes UTF-16 text straight to a console screen buffer, which sidesteps code pages.</summary>
    private sealed class ConsoleHandleWriter : TextWriter
    {
        private readonly nint _handle;

        public ConsoleHandleWriter(nint handle)
        {
            _handle = handle;
        }

        public override Encoding Encoding => Encoding.Unicode;

        public override void Write(char value) => Write(value.ToString());

        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            // Failure is ignored: there is nowhere better to report it.
            _ = NativeMethods.WriteConsoleW(_handle, value, (uint)value.Length, out _, 0);
        }
    }
}

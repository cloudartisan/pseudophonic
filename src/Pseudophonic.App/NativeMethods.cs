using System.Runtime.InteropServices;

namespace Pseudophonic.App;

internal static class NativeMethods
{
    public const uint AttachParentProcess = 0xFFFFFFFF;
    public const int StdOutputHandle = -11;
    public const int StdErrorHandle = -12;
    public const uint FileTypeDisk = 1;
    public const uint FileTypeChar = 2;
    public const uint FileTypePipe = 3;
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileShareRead = 1;
    public const uint FileShareWrite = 2;
    public const uint OpenExisting = 3;

    public const int WmClose = 0x0010;
    public const int WmQueryEndSession = 0x0011;
    public const int WmEndSession = 0x0016;

    public static readonly nint InvalidHandle = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern nint GetStdHandle(int which);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetFileType(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern nint CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WriteConsoleW(nint handle, string text, uint charsToWrite, out uint charsWritten, nint reserved);
}

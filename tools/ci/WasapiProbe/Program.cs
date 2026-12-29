using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Pseudophonic.Tools.WasapiProbe;

/// <summary>
/// Lists audio endpoints through WASAPI and prints a Markdown table.
/// For every active endpoint it activates an IAudioClient and reads the shared-mode
/// mix format, which only succeeds when the Windows audio engine is really running.
/// Usage: WasapiProbe [--min-render N] [--min-capture N]
/// Exit codes: 0 success, 1 too few working endpoints, 2 usage or platform error.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("WasapiProbe only runs on Windows.");
            return 2;
        }

        var minRender = 1;
        var minCapture = 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--min-render" && i + 1 < args.Length && int.TryParse(args[i + 1], out var r))
            {
                minRender = r;
                i++;
            }
            else if (args[i] == "--min-capture" && i + 1 < args.Length && int.TryParse(args[i + 1], out var c))
            {
                minCapture = c;
                i++;
            }
            else
            {
                Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
                return 2;
            }
        }

        List<EndpointInfo> endpoints;
        try
        {
            endpoints = WasapiEnumerator.Enumerate();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Console.WriteLine($"WASAPI enumeration failed: {ex.Message} (0x{ex.HResult:X8})");
            return 1;
        }

        var text = new StringBuilder();
        text.AppendLine("| Flow | Name | State | Default | Channels | Sample rate | Bits | Channel mask | Notes |");
        text.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var e in endpoints)
        {
            text.Append("| ").Append(e.Flow)
                .Append(" | ").Append(e.Name.Replace("|", "\\|", StringComparison.Ordinal))
                .Append(" | ").Append(e.State)
                .Append(" | ").Append(e.IsDefault ? "yes" : string.Empty)
                .Append(" | ").Append(e.Channels?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)
                .Append(" | ").Append(e.SampleRate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)
                .Append(" | ").Append(e.BitsPerSample?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)
                .Append(" | ").Append(e.ChannelMask is { } mask ? $"0x{mask:X}" : string.Empty)
                .Append(" | ").Append(e.Error ?? string.Empty)
                .AppendLine(" |");
        }

        var workingRender = endpoints.Count(e => e.Flow == "render" && e.Channels is not null);
        var workingCapture = endpoints.Count(e => e.Flow == "capture" && e.Channels is not null);
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Working endpoints (mix format readable): {workingRender} render, {workingCapture} capture.");
        Console.Write(text.ToString());

        if (workingRender < minRender || workingCapture < minCapture)
        {
            Console.WriteLine();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"FAILED: needed at least {minRender} render and {minCapture} capture."));
            return 1;
        }

        return 0;
    }
}

internal sealed record EndpointInfo(
    string Flow,
    string Name,
    string State,
    bool IsDefault,
    int? Channels,
    int? SampleRate,
    int? BitsPerSample,
    uint? ChannelMask,
    string? Error);

[SupportedOSPlatform("windows")]
internal static class WasapiEnumerator
{
    private const uint DeviceStateActive = 0x1;
    private const uint DeviceStateAll = 0xF;
    private const uint ClsCtxAll = 23;
    private const uint StgmRead = 0;
    private const ushort VtLpwstr = 31;
    private const short WaveFormatExtensible = unchecked((short)0xFFFE);

    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");

    public static List<EndpointInfo> Enumerate()
    {
        var result = new List<EndpointInfo>();
        var enumerator = (IMMDeviceEnumerator)(object)new MMDeviceEnumeratorComObject();
        foreach (var flow in new[] { EDataFlow.Render, EDataFlow.Capture })
        {
            string? defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(flow, ERole.Console, out var defaultDevice) == 0)
            {
                defaultDevice.GetId(out defaultId);
            }

            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(flow, DeviceStateAll, out var collection));
            Marshal.ThrowExceptionForHR(collection.GetCount(out var count));
            for (uint i = 0; i < count; i++)
            {
                Marshal.ThrowExceptionForHR(collection.Item(i, out var device));
                result.Add(Describe(device, flow, defaultId));
            }
        }

        return result;
    }

    private static EndpointInfo Describe(IMMDevice device, EDataFlow flow, string? defaultId)
    {
        device.GetId(out var id);
        device.GetState(out var state);
        var name = ReadFriendlyName(device) ?? id ?? "(unknown)";
        var flowName = flow == EDataFlow.Render ? "render" : "capture";
        var stateName = state switch
        {
            0x1 => "active",
            0x2 => "disabled",
            0x4 => "not present",
            0x8 => "unplugged",
            _ => string.Create(CultureInfo.InvariantCulture, $"0x{state:X}"),
        };
        var isDefault = id is not null && id == defaultId;

        if (state != DeviceStateActive)
        {
            return new EndpointInfo(flowName, name, stateName, isDefault, null, null, null, null, null);
        }

        var iid = IidAudioClient;
        var hr = device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var clientObject);
        if (hr != 0)
        {
            return new EndpointInfo(flowName, name, stateName, isDefault, null, null, null, null,
                string.Create(CultureInfo.InvariantCulture, $"Activate failed 0x{hr:X8}"));
        }

        var client = (IAudioClient)clientObject;
        hr = client.GetMixFormat(out var formatPointer);
        if (hr != 0 || formatPointer == IntPtr.Zero)
        {
            return new EndpointInfo(flowName, name, stateName, isDefault, null, null, null, null,
                string.Create(CultureInfo.InvariantCulture, $"GetMixFormat failed 0x{hr:X8}"));
        }

        try
        {
            // WAVEFORMATEX is packed to 1 byte: tag(2) channels(2) rate(4) avgBytes(4)
            // blockAlign(2) bits(2) cbSize(2), then for WAVEFORMATEXTENSIBLE
            // validBits(2) channelMask(4) subFormat(16).
            var tag = Marshal.ReadInt16(formatPointer, 0);
            int channels = Marshal.ReadInt16(formatPointer, 2);
            var sampleRate = Marshal.ReadInt32(formatPointer, 4);
            int bits = Marshal.ReadInt16(formatPointer, 14);
            int extraSize = Marshal.ReadInt16(formatPointer, 16);
            uint? mask = null;
            if (tag == WaveFormatExtensible && extraSize >= 22)
            {
                mask = unchecked((uint)Marshal.ReadInt32(formatPointer, 20));
            }

            return new EndpointInfo(flowName, name, stateName, isDefault, channels, sampleRate, bits, mask, null);
        }
        finally
        {
            Marshal.FreeCoTaskMem(formatPointer);
        }
    }

    private static string? ReadFriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(StgmRead, out var store) != 0)
        {
            return null;
        }

        // PKEY_Device_FriendlyName
        var key = new PropertyKey { FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), PropertyId = 14 };
        if (store.GetValue(ref key, out var value) != 0)
        {
            return null;
        }

        try
        {
            return value.VariantType == VtLpwstr ? Marshal.PtrToStringUni(value.Pointer) : null;
        }
        finally
        {
            _ = PropVariantClear(ref value);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}

internal enum EDataFlow
{
    Render = 0,
    Capture = 1,
}

internal enum ERole
{
    Console = 0,
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey
{
    public Guid FormatId;
    public uint PropertyId;
}

// PROPVARIANT is 24 bytes on 64-bit Windows and 16 bytes on 32-bit Windows.
// The explicit layout below covers both because the union starts at offset 8.
[StructLayout(LayoutKind.Explicit)]
internal struct PropVariant
{
    [FieldOffset(0)]
    public ushort VariantType;

    [FieldOffset(8)]
    public IntPtr Pointer;

    [FieldOffset(16)]
    public IntPtr Padding;
}

[ComImport]
[Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal sealed class MMDeviceEnumeratorComObject
{
}

// Only the leading methods that are called are declared. COM dispatches by
// vtable slot, so the declaration order must match the Windows SDK headers.
[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
}

[ComImport]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    [PreserveSig]
    int GetCount(out uint count);

    [PreserveSig]
    int Item(uint index, out IMMDevice device);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(ref Guid interfaceId, uint classContext, IntPtr activationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object instance);

    [PreserveSig]
    int OpenPropertyStore(uint access, out IPropertyStore properties);

    [PreserveSig]
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);

    [PreserveSig]
    int GetState(out uint state);
}

[ComImport]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig]
    int GetCount(out uint count);

    [PreserveSig]
    int GetAt(uint index, out PropertyKey key);

    [PreserveSig]
    int GetValue(ref PropertyKey key, out PropVariant value);
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    // Slots 1 to 5 are never called. They exist only to put GetMixFormat in slot 6.
    [PreserveSig]
    int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint frames);

    [PreserveSig]
    int GetStreamLatency(out long latency);

    [PreserveSig]
    int GetCurrentPadding(out uint frames);

    [PreserveSig]
    int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

    [PreserveSig]
    int GetMixFormat(out IntPtr format);
}

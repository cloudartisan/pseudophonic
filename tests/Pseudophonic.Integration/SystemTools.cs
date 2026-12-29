using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.RegularExpressions;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Audio.Windows.Interop;

namespace Pseudophonic.Integration;

/// <summary>The devices the CI job installs: one virtual cable to capture and three Scream outputs.</summary>
internal sealed record TestDevices(AudioEndpointInfo Cable, IReadOnlyList<AudioEndpointInfo> Screams, IReadOnlyList<AudioEndpointInfo> All)
{
    /// <summary>Finds the devices. Returns null, after reporting a required failure, when they are not all there.</summary>
    public static TestDevices? Resolve(Ctx c, int screamsNeeded = 0)
    {
        if (screamsNeeded <= 0)
        {
            screamsNeeded = TestConfig.Outputs;
        }
        using WasapiDeviceCatalogue catalogue = new();
        IReadOnlyList<AudioEndpointInfo> all = catalogue.GetRenderEndpoints();
        AudioEndpointInfo? cable = catalogue.FindVirtualCable();
        List<AudioEndpointInfo> screams = all
            .Where(e => e.FriendlyName.Contains("Scream", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => InstanceNumber(e.FriendlyName))
            .ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (cable == null || screams.Count < screamsNeeded)
        {
            c.Fail("test devices", $"needs VB-CABLE and {screamsNeeded} Scream endpoints; found cable: {cable?.FriendlyName ?? "none"}, Scream endpoints: {screams.Count} ({string.Join(", ", all.Select(e => e.FriendlyName))})");
            return null;
        }
        return new TestDevices(cable, screams, all);
    }

    /// <summary>Windows names duplicate devices "2- Name", "3- Name" and so on. The first has no number.</summary>
    public static int InstanceNumber(string friendlyName)
    {
        Match match = Regex.Match(friendlyName, @"\((\d+)- ");
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
    }
}

/// <summary>Direct access to one endpoint's volume control, for setting up and checking the tests.</summary>
internal sealed class EndpointVolume : IDisposable
{
    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _device;
    private IAudioEndpointVolume? _volume;

    public EndpointVolume(string deviceId)
    {
        try
        {
            _enumerator = Com.CreateEnumerator();
            _device = Com.GetDevice(_enumerator, deviceId);
            _volume = Com.ActivateEndpointVolume(_device);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public float Scalar
    {
        get
        {
            HResults.Check(_volume!.GetMasterVolumeLevelScalar(out float value), "Reading the volume");
            return value;
        }
        set => HResults.Check(_volume!.SetMasterVolumeLevelScalar(value, 0), "Setting the volume");
    }

    public float Decibels
    {
        get
        {
            HResults.Check(_volume!.GetMasterVolumeLevel(out float value), "Reading the volume in dB");
            return value;
        }
    }

    public bool Muted
    {
        get
        {
            HResults.Check(_volume!.GetMute(out int value), "Reading the mute state");
            return value != 0;
        }
        set => HResults.Check(_volume!.SetMute(value ? 1 : 0, 0), "Setting the mute state");
    }

    public bool HardwareVolume => _volume!.QueryHardwareSupport(out uint mask) >= 0 && (mask & Native.EndpointHardwareSupportVolume) != 0;

    public string Range
    {
        get
        {
            int hr = _volume!.GetVolumeRange(out float min, out float max, out float step);
            return hr < 0 ? Fmt.Hr(hr) : $"{Fmt.N(min)} to {Fmt.N(max)} dB in {Fmt.N(step, "F3")} dB steps";
        }
    }

    public void Dispose()
    {
        Com.Release(ref _volume);
        Com.Release(ref _device);
        Com.Release(ref _enumerator);
    }
}

/// <summary>
/// The undocumented but long-stable interface the Windows sound control panel itself uses to change a
/// device's format. Test-only: Pseudophonic never calls it.
/// </summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
internal partial interface IPolicyConfig
{
    [PreserveSig]
    int GetMixFormat(string deviceId, out nint format);

    [PreserveSig]
    int GetDeviceFormat(string deviceId, int useDefault, out nint format);

    [PreserveSig]
    int ResetDeviceFormat(string deviceId);

    [PreserveSig]
    int SetDeviceFormat(string deviceId, nint endpointFormat, nint mixFormat);

    [PreserveSig]
    int GetProcessingPeriod(string deviceId, int useDefault, out long defaultPeriod, out long minimumPeriod);

    [PreserveSig]
    int SetProcessingPeriod(string deviceId, in long period);

    [PreserveSig]
    int GetShareMode(string deviceId, nint mode);

    [PreserveSig]
    int SetShareMode(string deviceId, nint mode);

    [PreserveSig]
    int GetPropertyValue(string deviceId, int fxStore, nint key, nint value);

    [PreserveSig]
    int SetPropertyValue(string deviceId, int fxStore, nint key, nint value);

    [PreserveSig]
    int SetDefaultEndpoint(string deviceId, int role);

    [PreserveSig]
    int SetEndpointVisibility(string deviceId, int visible);
}

internal static partial class PolicyConfig
{
    private static readonly Guid ClsidPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IidPolicyConfig = new("F8679F50-850A-41CF-9C72-430F290290C8");

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint clsContext, in Guid iid, out nint instance);

    /// <summary>Creates the policy configuration object, or returns null with the HRESULT when Windows refuses.</summary>
    public static IPolicyConfig? Create(out int hr)
    {
        hr = CoCreateInstance(ClsidPolicyConfigClient, 0, Native.ClsCtxAll, IidPolicyConfig, out nint pointer);
        return hr < 0 || pointer == 0 ? null : Com.Wrap<IPolicyConfig>(pointer);
    }

    /// <summary>
    /// Disables or enables one endpoint, as the Sound control panel's "Disable" does. To a program
    /// playing on it this looks the same as the device going away: its streams are invalidated.
    /// </summary>
    public static (bool Ok, string Output) SetEndpointEnabled(string deviceId, bool enabled)
    {
        IPolicyConfig? policy = Create(out int createHr);
        if (policy == null)
        {
            return (false, "IPolicyConfig could not be created: " + HResults.Format(createHr));
        }
        try
        {
            int hr = policy.SetEndpointVisibility(deviceId, enabled ? 1 : 0);
            return (hr >= 0, hr >= 0 ? "ok" : "IPolicyConfig.SetEndpointVisibility: " + HResults.Format(hr));
        }
        finally
        {
            Com.Release(ref policy);
        }
    }
}

/// <summary>Plug and Play operations on the Scream device nodes, through PowerShell.</summary>
internal static class Pnp
{
    public static List<string> ScreamInstanceIds()
    {
        (int code, string output) = Shell.PowerShell(
            "Get-PnpDevice -Class MEDIA -ErrorAction SilentlyContinue | Where-Object { $_.FriendlyName -like '*Scream*' } | Sort-Object InstanceId | ForEach-Object { $_.InstanceId }");
        if (code != 0)
        {
            return new List<string>();
        }
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    public static (bool Ok, string Output) Disable(string instanceId)
    {
        (int code, string output) = Shell.PowerShell($"Disable-PnpDevice -InstanceId '{instanceId}' -Confirm:$false -ErrorAction Stop");
        if (code == 0)
        {
            return (true, output);
        }
        (int code2, string output2) = Shell.Run("pnputil.exe", ["/disable-device", instanceId], 60_000);
        return (code2 == 0, $"Disable-PnpDevice: {output}; pnputil: {output2}");
    }

    public static (bool Ok, string Output) Enable(string instanceId)
    {
        (int code, string output) = Shell.PowerShell($"Enable-PnpDevice -InstanceId '{instanceId}' -Confirm:$false -ErrorAction Stop");
        if (code == 0)
        {
            return (true, output);
        }
        (int code2, string output2) = Shell.Run("pnputil.exe", ["/enable-device", instanceId], 60_000);
        return (code2 == 0, $"Enable-PnpDevice: {output}; pnputil: {output2}");
    }
}

using Microsoft.Win32;

namespace Pseudophonic.App;

/// <summary>The two Windows "Run" registry keys, reduced to what the autostart logic needs.</summary>
public interface IRunKeyStore
{
    /// <summary>The value under HKEY_LOCAL_MACHINE, which applies to every user. Null when absent.</summary>
    string? GetMachineValue(string name);

    /// <summary>The value under HKEY_CURRENT_USER. Null when absent.</summary>
    string? GetUserValue(string name);

    void SetUserValue(string name, string value);

    void DeleteUserValue(string name);
}

public enum AutostartState
{
    Off,

    /// <summary>On for this Windows account only. Pseudophonic can switch it off.</summary>
    PerUser,

    /// <summary>On for every account, set by the installer. Only the installer (or an administrator) can switch it off.</summary>
    MachineWide,
}

/// <summary>
/// "Start with Windows".
/// <para>
/// There are two places the entry can live, and they interact:
/// </para>
/// <para>
/// 1. The installer runs elevated and writes HKEY_LOCAL_MACHINE\...\Run when its "start when I sign in"
/// box is ticked. That entry starts Pseudophonic for every account on the PC. Pseudophonic runs without
/// administrator rights, so it cannot change that key, and it must not add a second entry of its own
/// or Windows would launch it twice at sign-in (the second copy would only wake the first, but it is
/// still wasteful). While the machine-wide entry exists the toggle is therefore shown ticked and
/// locked, with a note that the installer controls it.
/// </para>
/// <para>
/// 2. When there is no machine-wide entry (the box was unticked, or Pseudophonic was unpacked from a zip),
/// the toggle writes or removes a value under HKEY_CURRENT_USER\...\Run, which affects only the
/// signed-in account and needs no special rights. If the installer later adds the machine-wide entry,
/// the leftover per-user value is removed the next time <see cref="RemoveDuplicate"/> runs.
/// </para>
/// </summary>
public sealed class AutostartManager
{
    public const string ValueName = "Pseudophonic";

    private readonly IRunKeyStore _store;
    private readonly string _executablePath;

    public AutostartManager(IRunKeyStore store, string executablePath)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        _store = store;
        _executablePath = executablePath;
    }

    /// <summary>The command line written for the per-user entry.</summary>
    public string Command => $"\"{_executablePath}\" {CommandLine.TraySwitch}";

    public AutostartState State
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Read(_store.GetMachineValue)))
            {
                return AutostartState.MachineWide;
            }

            return string.IsNullOrWhiteSpace(Read(_store.GetUserValue)) ? AutostartState.Off : AutostartState.PerUser;
        }
    }

    public bool IsEnabled => State != AutostartState.Off;

    /// <summary>False when the installer's machine-wide entry is in charge.</summary>
    public bool CanChange => State != AutostartState.MachineWide;

    /// <summary>
    /// Turns the per-user entry on or off. Returns false, and changes nothing, when the machine-wide entry
    /// is in charge or the registry refuses.
    /// </summary>
    public bool SetEnabled(bool enabled)
    {
        if (!CanChange)
        {
            return false;
        }

        try
        {
            if (enabled)
            {
                _store.SetUserValue(ValueName, Command);
            }
            else
            {
                _store.DeleteUserValue(ValueName);
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// Keeps the per-user entry healthy at start-up: removes it when the machine-wide entry also exists,
    /// and rewrites it when the executable has moved. Returns true if anything was changed.
    /// </summary>
    public bool RemoveDuplicate()
    {
        try
        {
            string? user = Read(_store.GetUserValue);
            if (string.IsNullOrWhiteSpace(user))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(Read(_store.GetMachineValue)))
            {
                _store.DeleteUserValue(ValueName);
                return true;
            }

            if (!string.Equals(user, Command, StringComparison.OrdinalIgnoreCase))
            {
                _store.SetUserValue(ValueName, Command);
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static string? Read(Func<string, string?> read)
    {
        try
        {
            return read(ValueName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }
}

/// <summary>The real registry.</summary>
public sealed class RegistryRunKeyStore : IRunKeyStore
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? GetMachineValue(string name)
    {
        // The installer may be a 32-bit or a 64-bit program, and each writes to its own view of the registry.
        return ReadMachine(name, RegistryView.Registry64) ?? ReadMachine(name, RegistryView.Registry32);
    }

    public string? GetUserValue(string name)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        return key?.GetValue(name) as string;
    }

    public void SetUserValue(string name, string value)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    public void DeleteUserValue(string name)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    private static string? ReadMachine(string name, RegistryView view)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using RegistryKey? key = root.OpenSubKey(RunKey, writable: false);
        return key?.GetValue(name) as string;
    }
}

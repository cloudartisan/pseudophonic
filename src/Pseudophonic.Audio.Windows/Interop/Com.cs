using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Pseudophonic.Audio.Windows.Interop;

internal static partial class NativeMethods
{
    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(in Guid clsid, nint outer, uint clsContext, in Guid iid, out nint instance);

    [LibraryImport("ole32.dll")]
    internal static partial int PropVariantClear(ref PropVariant value);

    [LibraryImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll")]
    internal static partial int AvRevertMmThreadCharacteristics(nint handle);
}

/// <summary>Helpers for creating, wrapping and releasing COM objects.</summary>
internal static class Com
{
    private static readonly StrategyBasedComWrappers Wrappers = new();

    /// <summary>
    /// Wraps a COM pointer the caller owns in a unique managed wrapper and gives up the caller's reference.
    /// Unique wrappers are never shared between call sites, so <see cref="Release{T}"/> is always safe.
    /// </summary>
    public static T Wrap<T>(nint pointer) where T : class
    {
        try
        {
            return (T)Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    /// <summary>Releases the wrapper's COM references now and clears the variable. Safe on null.</summary>
    public static void Release<T>(ref T? wrapper) where T : class
    {
        object? o = wrapper;
        wrapper = null;
        if (o is ComObject comObject)
        {
            try
            {
                comObject.FinalRelease();
            }
            catch (Exception)
            {
                // Releasing must never throw into clean-up paths.
            }
        }
    }

    /// <summary>
    /// Takes a COM reference on a managed callback object and returns the interface pointer that holds it.
    /// IMMDeviceEnumerator::RegisterEndpointNotificationCallback does not AddRef the client it is given,
    /// so the caller must keep the object's COM wrapper alive from before registering until after
    /// unregistering. Without this reference the wrapper lives only as long as the managed object is
    /// reachable, and Windows would call into freed memory if the object were collected while registered.
    /// The pointer is the same one the generated marshaller passes for the same object.
    /// </summary>
    public static unsafe nint AddCallbackReference<T>(T callback) where T : class
    {
        return (nint)ComInterfaceMarshaller<T>.ConvertToUnmanaged(callback);
    }

    /// <summary>Gives up a reference taken by <see cref="AddCallbackReference{T}"/> and clears the variable. Safe on zero.</summary>
    public static void ReleaseCallbackReference(ref nint reference)
    {
        nint pointer = reference;
        reference = 0;
        if (pointer != 0)
        {
            Marshal.Release(pointer);
        }
    }

    public static IMMDeviceEnumerator CreateEnumerator()
    {
        int hr = NativeMethods.CoCreateInstance(Native.ClsidMMDeviceEnumerator, 0, Native.ClsCtxAll, Native.IidIMMDeviceEnumerator, out nint p);
        HResults.Check(hr, "Creating the audio device enumerator");
        return Wrap<IMMDeviceEnumerator>(p);
    }

    /// <summary>Opens a device by endpoint id. Throws when the id is unknown.</summary>
    public static IMMDevice GetDevice(IMMDeviceEnumerator enumerator, string id)
    {
        int hr = enumerator.GetDevice(id, out nint p);
        HResults.Check(hr, $"Opening audio device '{id}'");
        return Wrap<IMMDevice>(p);
    }

    public static bool IsActive(IMMDevice device)
    {
        return device.GetState(out uint state) >= 0 && state == Native.DeviceStateActive;
    }

    public static void RequireActive(IMMDevice device, string description)
    {
        int hr = device.GetState(out uint state);
        HResults.Check(hr, $"Reading the state of {description}");
        if (state != Native.DeviceStateActive)
        {
            string text = state switch
            {
                Native.DeviceStateDisabled => "disabled",
                Native.DeviceStateNotPresent => "not present",
                Native.DeviceStateUnplugged => "unplugged",
                _ => $"in state {state}",
            };
            throw new AudioDeviceException(HResults.AudclntEDeviceInvalidated, $"{description} is {text}");
        }
    }

    public static IAudioClient ActivateAudioClient(IMMDevice device)
    {
        int hr = device.Activate(Native.IidIAudioClient, Native.ClsCtxAll, 0, out nint p);
        HResults.Check(hr, "Activating the audio client");
        return Wrap<IAudioClient>(p);
    }

    public static IAudioEndpointVolume ActivateEndpointVolume(IMMDevice device)
    {
        int hr = device.Activate(Native.IidIAudioEndpointVolume, Native.ClsCtxAll, 0, out nint p);
        HResults.Check(hr, "Activating the endpoint volume control");
        return Wrap<IAudioEndpointVolume>(p);
    }

    public static string? GetId(IMMDevice device)
    {
        int hr = device.GetId(out nint p);
        if (hr < 0 || p == 0)
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(p);
        }
        finally
        {
            Marshal.FreeCoTaskMem(p);
        }
    }

    public static string? GetStringProperty(IPropertyStore store, in PropertyKey key)
    {
        int hr = store.GetValue(key, out PropVariant value);
        if (hr < 0)
        {
            return null;
        }
        try
        {
            return value.Vt == Native.VtLpwstr && value.Value1 != 0 ? Marshal.PtrToStringUni(value.Value1) : null;
        }
        finally
        {
            _ = NativeMethods.PropVariantClear(ref value);
        }
    }

    public static uint? GetUInt32Property(IPropertyStore store, in PropertyKey key)
    {
        int hr = store.GetValue(key, out PropVariant value);
        if (hr < 0)
        {
            return null;
        }
        try
        {
            return value.Vt == Native.VtUi4 ? unchecked((uint)(long)value.Value1) : null;
        }
        finally
        {
            _ = NativeMethods.PropVariantClear(ref value);
        }
    }

    /// <summary>Reads the friendly name of a device, or null when it cannot be read.</summary>
    public static string? GetFriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(Native.StgmRead, out nint p) < 0)
        {
            return null;
        }
        IPropertyStore? store = Wrap<IPropertyStore>(p);
        try
        {
            return GetStringProperty(store, Native.KeyDeviceFriendlyName);
        }
        finally
        {
            Release(ref store);
        }
    }

    /// <summary>Reads the shared-mode mix format of a device.</summary>
    public static AudioFormat GetMixFormat(IMMDevice device)
    {
        IAudioClient? client = ActivateAudioClient(device);
        try
        {
            int hr = client.GetMixFormat(out nint p);
            HResults.Check(hr, "Reading the device mix format");
            try
            {
                return AudioFormat.Parse(p);
            }
            finally
            {
                Marshal.FreeCoTaskMem(p);
            }
        }
        finally
        {
            Release(ref client);
        }
    }
}

/// <summary>
/// Runs work on a multithreaded-apartment thread. WASAPI objects are created and used on MTA threads only;
/// callers such as a WinForms UI thread (STA) are moved onto a short-lived worker.
/// </summary>
internal static class Mta
{
    public static T Run<T>(Func<T> work)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            return work();
        }
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Pseudophonic COM worker",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    public static void Run(Action work)
    {
        Run<object?>(() =>
        {
            work();
            return null;
        });
    }

    /// <summary>Creates a background MTA thread that is not yet started.</summary>
    public static Thread CreateThread(ThreadStart main, string name)
    {
        Thread thread = new(main)
        {
            IsBackground = true,
            Name = name,
        };
        thread.SetApartmentState(ApartmentState.MTA);
        return thread;
    }
}

/// <summary>Registers the calling thread with the Multimedia Class Scheduler Service.</summary>
internal static class Mmcss
{
    /// <summary>Returns a handle for <see cref="Leave"/>, or zero when registration was not possible.</summary>
    public static nint Enter()
    {
        try
        {
            uint taskIndex = 0;
            return NativeMethods.AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static void Leave(nint handle)
    {
        if (handle == 0)
        {
            return;
        }
        try
        {
            _ = NativeMethods.AvRevertMmThreadCharacteristics(handle);
        }
        catch (Exception)
        {
            // Nothing useful can be done if reverting fails.
        }
    }
}

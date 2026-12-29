using Pseudophonic.Audio.Windows.Interop;

namespace Pseudophonic.Audio.Windows;

/// <summary>The real <see cref="IAudioDeviceCatalogue"/>, backed by the Windows multimedia device API.</summary>
public sealed class WasapiDeviceCatalogue : IAudioDeviceCatalogue
{
    private readonly object _gate = new();
    private IMMDeviceEnumerator? _enumerator;
    private DeviceNotificationClient? _client;
    private nint _clientReference;
    private bool _disposed;

    /// <summary>
    /// Creates the catalogue and starts listening for device changes. Never throws: if Windows audio is
    /// unavailable, <see cref="GetRenderEndpoints"/> reports the problem when it is called.
    /// </summary>
    public WasapiDeviceCatalogue()
    {
        try
        {
            Mta.Run(() =>
            {
                IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
                DeviceNotificationClient client = new(OnDeviceChange);
                // Windows does not AddRef the client, so hold a reference for as long as it is registered.
                nint reference = Com.AddCallbackReference<IMMNotificationClient>(client);
                bool registered = false;
                try
                {
                    registered = enumerator.RegisterEndpointNotificationCallback(client) >= 0;
                }
                finally
                {
                    if (registered)
                    {
                        _enumerator = enumerator;
                        _client = client;
                        _clientReference = reference;
                    }
                    else
                    {
                        Com.ReleaseCallbackReference(ref reference);
                        Com.Release(ref enumerator);
                    }
                }
            });
        }
        catch (Exception)
        {
            // Notifications are a convenience. Enumeration reports the real error.
        }
    }

    public event EventHandler<DeviceChangedEventArgs>? DevicesChanged;

    /// <inheritdoc />
    /// <exception cref="AudioDeviceException">Windows audio is unavailable.</exception>
    public IReadOnlyList<AudioEndpointInfo> GetRenderEndpoints() => Mta.Run(Enumerate);

    public AudioEndpointInfo? FindVirtualCable()
    {
        // OrderBy is stable, so equally ranked cables keep the order Windows lists them in.
        return GetRenderEndpoints()
            .Where(e => e.IsVirtualCable)
            .OrderBy(e => VirtualCableRank(e.FriendlyName, e.Description))
            .FirstOrDefault();
    }

    /// <summary>
    /// Orders virtual cable endpoints by how well they suit Pseudophonic; lower is better.
    /// The plain VB-CABLE playback endpoint is the one whose speaker configuration can be set to 5.1.
    /// Older drivers call it "CABLE Input"; driver pack 45 and later call it "Speakers" and add a
    /// second, fixed-format endpoint named "CABLE In 16 Ch", which is never the right choice.
    /// </summary>
    public static int VirtualCableRank(string friendlyName, string description)
    {
        if (friendlyName.Contains("16 Ch", StringComparison.OrdinalIgnoreCase)
            || description.Contains("16 Ch", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }
        if (description.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        if (friendlyName.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }
        // Other VB-Audio cables (Cable A, Cable B, Hi-Fi Cable) work too, but only as a fallback.
        return 2;
    }

    /// <summary>True when the names identify a VB-Audio virtual cable playback endpoint.</summary>
    public static bool LooksLikeVirtualCable(string friendlyName, string description, string interfaceName)
    {
        bool vbAudio = friendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
            || interfaceName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
        bool cable = friendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase)
            || description.Contains("CABLE", StringComparison.OrdinalIgnoreCase);
        return vbAudio && cable;
    }

    private static List<AudioEndpointInfo> Enumerate()
    {
        List<AudioEndpointInfo> result = new();
        IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
        IMMDeviceCollection? collection = null;
        try
        {
            string? defaultId = GetDefaultId(enumerator, Native.RoleConsole);
            string? communicationsId = GetDefaultId(enumerator, Native.RoleCommunications);

            int hr = enumerator.EnumAudioEndpoints(Native.DataFlowRender, Native.DeviceStateActive, out nint collectionPointer);
            HResults.Check(hr, "Listing playback devices");
            collection = Com.Wrap<IMMDeviceCollection>(collectionPointer);
            hr = collection.GetCount(out uint count);
            HResults.Check(hr, "Counting playback devices");

            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out nint devicePointer) < 0)
                {
                    continue;
                }
                IMMDevice? device = Com.Wrap<IMMDevice>(devicePointer);
                try
                {
                    AudioEndpointInfo? info = Describe(device, defaultId, communicationsId);
                    if (info != null)
                    {
                        result.Add(info);
                    }
                }
                catch (Exception)
                {
                    // A device that vanishes mid-enumeration is simply left out.
                }
                finally
                {
                    Com.Release(ref device);
                }
            }
        }
        finally
        {
            Com.Release(ref collection);
            Com.Release(ref enumerator);
        }
        return result;
    }

    private static string? GetDefaultId(IMMDeviceEnumerator enumerator, int role)
    {
        // Fails with E_NOTFOUND when there is no playback device at all, which is not an error here.
        if (enumerator.GetDefaultAudioEndpoint(Native.DataFlowRender, role, out nint pointer) < 0)
        {
            return null;
        }
        IMMDevice? device = Com.Wrap<IMMDevice>(pointer);
        try
        {
            return Com.GetId(device);
        }
        finally
        {
            Com.Release(ref device);
        }
    }

    private static AudioEndpointInfo? Describe(IMMDevice device, string? defaultId, string? communicationsId)
    {
        string? id = Com.GetId(device);
        if (id == null)
        {
            return null;
        }

        string friendlyName = id;
        string description = "";
        string interfaceName = "";
        EndpointFormFactor formFactor = EndpointFormFactor.Unknown;
        if (device.OpenPropertyStore(Native.StgmRead, out nint storePointer) >= 0)
        {
            IPropertyStore? store = Com.Wrap<IPropertyStore>(storePointer);
            try
            {
                friendlyName = Com.GetStringProperty(store, Native.KeyDeviceFriendlyName) ?? id;
                description = Com.GetStringProperty(store, Native.KeyDeviceDescription) ?? "";
                interfaceName = Com.GetStringProperty(store, Native.KeyDeviceInterfaceFriendlyName) ?? "";
                uint? factor = Com.GetUInt32Property(store, Native.KeyAudioEndpointFormFactor);
                if (factor is <= (uint)EndpointFormFactor.Unknown)
                {
                    formFactor = (EndpointFormFactor)factor.Value;
                }
            }
            finally
            {
                Com.Release(ref store);
            }
        }

        AudioFormat format = default;
        try
        {
            format = Com.GetMixFormat(device);
        }
        catch (AudioDeviceException)
        {
            // Listed with zero channels so the app can show that the device is not usable right now.
        }

        return new AudioEndpointInfo
        {
            Id = id,
            FriendlyName = friendlyName,
            Description = description,
            InterfaceName = interfaceName,
            FormFactor = formFactor,
            Channels = format.Channels,
            ChannelMask = format.ChannelMask,
            SampleRate = format.SampleRate,
            BitsPerSample = format.BitsPerSample,
            IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
            IsDefaultCommunications = string.Equals(id, communicationsId, StringComparison.OrdinalIgnoreCase),
            IsVirtualCable = LooksLikeVirtualCable(friendlyName, description, interfaceName),
        };
    }

    private void OnDeviceChange(DeviceChangeKind kind, string? deviceId)
    {
        // Called on a Windows notification thread: hand over to the thread pool and return at once.
        EventHandler<DeviceChangedEventArgs>? handler = DevicesChanged;
        if (handler == null || _disposed)
        {
            return;
        }
        DeviceChangedEventArgs args = new(kind, deviceId);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                handler(this, args);
            }
            catch (Exception)
            {
                // A faulty handler must not take the process down from a pool thread.
            }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        try
        {
            Mta.Run(() =>
            {
                if (_enumerator != null && _client != null)
                {
                    _ = _enumerator.UnregisterEndpointNotificationCallback(_client);
                }
                Com.Release(ref _enumerator);
                // Only after unregistering: Windows may call the client until then.
                Com.ReleaseCallbackReference(ref _clientReference);
                _client = null;
            });
        }
        catch (Exception)
        {
            // Disposal is best effort.
        }
    }
}

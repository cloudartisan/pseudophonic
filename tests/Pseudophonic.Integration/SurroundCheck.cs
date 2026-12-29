using System.Runtime.InteropServices;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Audio.Windows.Interop;

namespace Pseudophonic.Integration;

/// <summary>
/// Check 8: switch the virtual cable to 5.1 from code, prove that loopback delivers six separate
/// channels, and repeat the session checks with a 5.1 source.
/// </summary>
internal static class SurroundCheck
{
    private const int ShareModeExclusive = 1;
    private const uint StgmReadWrite = 2;
    private const ushort VtBlob = 65;

    private static readonly PropertyKey KeyDeviceFormat = new("F19F064D-082C-4E27-BC73-6882A1BB8E4C", 0);
    private static readonly PropertyKey KeyPhysicalSpeakers = new("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E", 3);
    private static readonly PropertyKey KeyFullRangeSpeakers = new("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E", 6);

    public static void Run(Ctx c)
    {
        TestDevices? d = TestDevices.Resolve(c);
        if (d == null)
        {
            return;
        }
        string id = d.Cable.Id;
        c.Info("cable format before", $"'{d.Cable.FriendlyName}': {d.Cable.SampleRate} Hz, {d.Cable.Channels} ch, mask 0x{d.Cable.ChannelMask:X}");

        int formatEvents = 0;
        using WasapiDeviceCatalogue watcher = new();
        watcher.DevicesChanged += (_, e) =>
        {
            c.Log($"  device event: {e.Kind} {e.DeviceId}");
            if (e.Kind == DeviceChangeKind.FormatChanged && string.Equals(e.DeviceId, id, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref formatEvents);
            }
        };

        byte[]? original = null;
        string? method;
        List<string> tried = new();
        using (CriticalErrors.Suppress())
        {
            method = SwitchToSurround(c, id, d.Cable.SampleRate, tried, out original);
        }
        if (method == null)
        {
            c.Skip("switch the cable to 5.1 by script", "could not be done. Tried: " + string.Join(" | ", tried));
            c.Skip("5.1 session", "the cable could not be switched to 5.1 on this runner, so the six-channel path is still unproven");
            return;
        }
        c.Pass("switch the cable to 5.1 by script", $"worked with {method}. Attempts: " + string.Join(" | ", tried));
        Thread.Sleep(1500);
        c.Soft("format change is notified", Volatile.Read(ref formatEvents) > 0, $"{Volatile.Read(ref formatEvents)} FormatChanged event(s) for the cable from IMMNotificationClient.OnPropertyValueChanged");

        try
        {
            DiscreteChannels(c, id);
            SessionChecks.Scenario(c, surround: true);
        }
        finally
        {
            if (original != null)
            {
                using (CriticalErrors.Suppress())
                {
                    string restore = Restore(id, original);
                    AudioFormat now = ReadMixFormat(id);
                    c.Soft("restore the original format", now.Channels == 2, $"{restore}; mix format now {now}");
                }
            }
        }
    }

    private static WaveFormatExtensible Pcm(int rate, int channels, uint mask, int containerBits, int validBits)
    {
        ushort blockAlign = (ushort)(channels * containerBits / 8);
        return new WaveFormatExtensible
        {
            FormatTag = Native.WaveFormatExtensibleTag,
            Channels = (ushort)channels,
            SamplesPerSec = (uint)rate,
            AvgBytesPerSec = (uint)(rate * blockAlign),
            BlockAlign = blockAlign,
            BitsPerSample = (ushort)containerBits,
            CbSize = 22,
            ValidBitsPerSample = (ushort)validBits,
            ChannelMask = mask,
            SubFormat = Native.SubTypePcm,
        };
    }

    private static AudioFormat ReadMixFormat(string id)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = Com.CreateEnumerator();
            device = Com.GetDevice(enumerator, id);
            return Com.GetMixFormat(device);
        }
        catch (Exception)
        {
            return default;
        }
        finally
        {
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }

    private static bool WaitForChannels(string id, int channels, int timeoutMs)
    {
        long end = Environment.TickCount64 + timeoutMs;
        do
        {
            if (ReadMixFormat(id).Channels == channels)
            {
                return true;
            }
            Thread.Sleep(250);
        }
        while (Environment.TickCount64 < end);
        return false;
    }

    /// <summary>Tries each known way of changing the format. Returns the one that worked, or null.</summary>
    private static unsafe string? SwitchToSurround(Ctx c, string id, int rate, List<string> tried, out byte[]? original)
    {
        original = null;
        (string Name, WaveFormatExtensible Format)[] candidates =
        [
            ("16-bit mask 0x3F", Pcm(rate, 6, 0x3F, 16, 16)),
            ("24-bit mask 0x3F", Pcm(rate, 6, 0x3F, 24, 24)),
            ("24-in-32-bit mask 0x3F", Pcm(rate, 6, 0x3F, 32, 24)),
            ("16-bit mask 0x60F", Pcm(rate, 6, 0x60F, 16, 16)),
            ("24-bit mask 0x60F", Pcm(rate, 6, 0x60F, 24, 24)),
        ];

        // What does the driver itself accept? Exclusive-mode IsFormatSupported asks the driver directly.
        List<string> supported = new();
        IMMDeviceEnumerator? enumerator = Com.CreateEnumerator();
        IMMDevice? device = null;
        IAudioClient? client = null;
        try
        {
            device = Com.GetDevice(enumerator, id);
            client = Com.ActivateAudioClient(device);
            foreach ((string name, WaveFormatExtensible format) in candidates)
            {
                WaveFormatExtensible copy = format;
                int hr = client.IsFormatSupported(ShareModeExclusive, (nint)(&copy), out nint closest);
                if (closest != 0)
                {
                    Marshal.FreeCoTaskMem(closest);
                }
                supported.Add($"{name}: {(hr == 0 ? "yes" : Fmt.Hr(hr))}");
            }
        }
        catch (Exception ex)
        {
            supported.Add($"probe failed: {ex.Message}");
        }
        finally
        {
            Com.Release(ref client);
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
        c.Info("driver support for six-channel formats", string.Join("; ", supported));

        // Method A: IPolicyConfig::SetDeviceFormat, which is what the sound control panel calls.
        IPolicyConfig? policy = PolicyConfig.Create(out int createHr);
        if (policy == null)
        {
            tried.Add($"IPolicyConfig: CoCreateInstance {Fmt.Hr(createHr)}");
        }
        else
        {
            try
            {
                int hr = policy.GetDeviceFormat(id, 0, out nint current);
                if (hr >= 0 && current != 0)
                {
                    WaveFormatExtensible* f = (WaveFormatExtensible*)current;
                    int size = 18 + f->CbSize;
                    original = new byte[size];
                    Marshal.Copy(current, original, 0, size);
                    c.Log($"  device format before: {AudioFormat.Parse(current)}");
                    Marshal.FreeCoTaskMem(current);
                }
                else
                {
                    c.Log($"  IPolicyConfig.GetDeviceFormat: {Fmt.Hr(hr)}");
                }

                foreach ((string name, WaveFormatExtensible format) in candidates)
                {
                    WaveFormatExtensible endpoint = format;
                    WaveFormatExtensible mix = format;
                    hr = policy.SetDeviceFormat(id, (nint)(&endpoint), (nint)(&mix));
                    if (hr < 0)
                    {
                        // Some builds want the engine's float format as the second argument.
                        mix = AudioFormat.BuildFloat(rate, 6, format.ChannelMask);
                        int second = policy.SetDeviceFormat(id, (nint)(&endpoint), (nint)(&mix));
                        tried.Add($"IPolicyConfig.SetDeviceFormat {name}: {Fmt.Hr(hr)}, with float mix format {Fmt.Hr(second)}");
                        hr = second;
                    }
                    else
                    {
                        tried.Add($"IPolicyConfig.SetDeviceFormat {name}: ok");
                    }
                    if (hr >= 0)
                    {
                        if (WaitForChannels(id, 6, 5000))
                        {
                            SetSpeakerProperties(id, format.ChannelMask, tried);
                            return $"IPolicyConfig.SetDeviceFormat ({name}); mix format now {ReadMixFormat(id)}";
                        }
                        tried.Add($"  but the mix format stayed {ReadMixFormat(id)}");
                    }
                }
            }
            catch (Exception ex)
            {
                tried.Add($"IPolicyConfig failed: {ex.GetType().Name} 0x{unchecked((uint)ex.HResult):X8} {ex.Message}");
            }
            finally
            {
                Com.Release(ref policy);
            }
        }

        // Method B: write the endpoint's property store directly (needs administrator rights).
        byte[]? storedBefore = ReadDeviceFormatBlob(id);
        WaveFormatExtensible blob = candidates[0].Format;
        string write = WriteDeviceFormat(id, new ReadOnlySpan<byte>(&blob, sizeof(WaveFormatExtensible)).ToArray(), 0x3F);
        tried.Add($"property store write of PKEY_AudioEngine_DeviceFormat: {write}");
        if (WaitForChannels(id, 6, 4000))
        {
            return $"a property store write; mix format now {ReadMixFormat(id)}";
        }

        // Method C: the same, then restart the audio services so they read the stored format again.
        (int code, string output) = Shell.PowerShell("Restart-Service -Name AudioEndpointBuilder -Force -ErrorAction Stop; Start-Service -Name Audiosrv -ErrorAction Stop", 90_000);
        tried.Add($"restart of the audio services: exit code {code} {output}");
        if (WaitForChannels(id, 6, 20_000))
        {
            return $"a property store write followed by a restart of the audio services; mix format now {ReadMixFormat(id)}";
        }
        tried.Add($"mix format at the end: {ReadMixFormat(id)}");
        if (storedBefore != null)
        {
            // Leave the stored format as it was found, so later checks see a consistent device.
            tried.Add($"stored format put back: {WriteProperties(id, storedBefore, 0x3)}");
        }
        return null;
    }

    private static void SetSpeakerProperties(string id, uint mask, List<string> tried)
    {
        // The control panel also records the speaker layout. Harmless if it fails.
        string result = WriteProperties(id, null, mask);
        tried.Add($"speaker layout properties: {result}");
    }

    private static string WriteDeviceFormat(string id, byte[] format, uint mask) => WriteProperties(id, format, mask);

    private static unsafe string WriteProperties(string id, byte[]? format, uint mask)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IPropertyStore? store = null;
        try
        {
            enumerator = Com.CreateEnumerator();
            device = Com.GetDevice(enumerator, id);
            int hr = device.OpenPropertyStore(StgmReadWrite, out nint pointer);
            if (hr < 0)
            {
                return $"OpenPropertyStore(READWRITE) {Fmt.Hr(hr)}";
            }
            store = Com.Wrap<IPropertyStore>(pointer);
            List<string> results = new();
            if (format != null)
            {
                fixed (byte* data = format)
                {
                    PropVariant value = new() { Vt = VtBlob, Value1 = format.Length, Value2 = (nint)data };
                    results.Add($"DeviceFormat {Fmt.Hr(store.SetValue(KeyDeviceFormat, value))}");
                }
            }
            PropVariant speakers = new() { Vt = Native.VtUi4, Value1 = (nint)mask };
            results.Add($"PhysicalSpeakers {Fmt.Hr(store.SetValue(KeyPhysicalSpeakers, speakers))}");
            results.Add($"FullRangeSpeakers {Fmt.Hr(store.SetValue(KeyFullRangeSpeakers, speakers))}");
            results.Add($"Commit {Fmt.Hr(store.Commit())}");
            return string.Join(", ", results);
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name} 0x{unchecked((uint)ex.HResult):X8} {ex.Message}";
        }
        finally
        {
            Com.Release(ref store);
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }

    private static byte[]? ReadDeviceFormatBlob(string id)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IPropertyStore? store = null;
        try
        {
            enumerator = Com.CreateEnumerator();
            device = Com.GetDevice(enumerator, id);
            if (device.OpenPropertyStore(Native.StgmRead, out nint pointer) < 0)
            {
                return null;
            }
            store = Com.Wrap<IPropertyStore>(pointer);
            if (store.GetValue(KeyDeviceFormat, out PropVariant value) < 0)
            {
                return null;
            }
            try
            {
                int size = (int)((long)value.Value1 & 0xFFFFFFFF);
                if (value.Vt != VtBlob || value.Value2 == 0 || size is <= 0 or > 1024)
                {
                    return null;
                }
                byte[] bytes = new byte[size];
                Marshal.Copy(value.Value2, bytes, 0, size);
                return bytes;
            }
            finally
            {
                _ = NativeMethods.PropVariantClear(ref value);
            }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            Com.Release(ref store);
            Com.Release(ref device);
            Com.Release(ref enumerator);
        }
    }

    private static unsafe string Restore(string id, byte[] original)
    {
        IPolicyConfig? policy = PolicyConfig.Create(out int createHr);
        if (policy == null)
        {
            return $"IPolicyConfig: {Fmt.Hr(createHr)}";
        }
        try
        {
            fixed (byte* data = original)
            {
                int hr = policy.SetDeviceFormat(id, (nint)data, (nint)data);
                string speakers = WriteProperties(id, null, 0x3);
                bool ok = hr >= 0 && WaitForChannels(id, 2, 5000);
                return $"SetDeviceFormat {Fmt.Hr(hr)}, speaker layout {speakers}, stereo again: {ok}";
            }
        }
        finally
        {
            Com.Release(ref policy);
        }
    }

    /// <summary>
    /// The assumption the whole product rests on: with the cable set to 5.1, loopback capture returns the
    /// six channels separately, exactly as the game wrote them.
    /// </summary>
    private static void DiscreteChannels(Ctx c, string id)
    {
        string[] names = ["FL", "FR", "FC", "LFE", "BL/SL", "BR/SR"];
        using LoopbackRecorder recorder = LoopbackRecorder.Start(id, "cable-surround");
        Thread.Sleep(500);
        if (recorder.Channels != 6)
        {
            c.Fail("loopback delivers six discrete channels", $"the loopback stream has {recorder.Channels} channels ({recorder.MixFormat})");
            return;
        }
        bool ok = true;
        List<string> lines = new();
        for (int channel = 0; channel < 6; channel++)
        {
            long from = Clock.NowHns();
            TestTonePlayer.Play(id, new TestSignal { FrequencyHz = 300 + (100 * channel), DurationMs = 500, LevelDb = -12 }, channel);
            Thread.Sleep(250);
            long to = Clock.NowHns();
            double[] levels = recorder.RmsDb(from, to);
            double own = levels[channel];
            double others = levels.Where((_, i) => i != channel).Max();
            bool good = own > -40 && others < own - 40;
            ok &= good;
            lines.Add($"{names[channel]}: {Fmt.Db(own)} on its own channel, loudest other channel {Fmt.Db(others)}{(good ? "" : " <-- NOT SEPARATE")}");
        }
        recorder.Stop();
        c.Log("  " + recorder.Describe());
        recorder.WriteWav(c.ArtefactPath("surround-cable-channel-sweep.wav"));
        c.Require("loopback delivers six discrete channels", ok, $"mask 0x{recorder.ChannelMask:X}; a tone on each channel in turn: {string.Join("; ", lines)}");
    }
}

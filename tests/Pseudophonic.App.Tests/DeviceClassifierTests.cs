using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App.Tests;

public class DeviceClassifierTests
{
    [Fact]
    public void SixteenChannelCableIsRecognisedByNameOrChannelCount()
    {
        Assert.True(DeviceClassifier.IsSixteenChannelCable(Devices.Cable16()));
        Assert.True(DeviceClassifier.IsSixteenChannelCable(Devices.Cable16() with { Channels = 2 }));
        Assert.True(DeviceClassifier.IsSixteenChannelCable(Devices.Cable(channels: 16)));
        Assert.False(DeviceClassifier.IsSixteenChannelCable(Devices.Cable()));
        Assert.False(DeviceClassifier.IsSixteenChannelCable(Devices.Monitor("{m}") with { Channels = 16 }));
    }

    [Fact]
    public void DefaultSourceIsTheSpeakersCableNotTheSixteenChannelOne()
    {
        List<AudioEndpointInfo> endpoints = [Devices.Cable16(), Devices.Monitor("{m1}"), Devices.Cable(channels: 2, isDefault: false)];
        Assert.Equal(Devices.CableId, DeviceClassifier.FindDefaultSource(endpoints)?.Id);
    }

    [Fact]
    public void OlderDriverNameIsAccepted()
    {
        AudioEndpointInfo old = Devices.Cable(name: "CABLE Input (VB-Audio Virtual Cable)");
        Assert.Equal(old.Id, DeviceClassifier.FindDefaultSource([Devices.Headphones(), old])?.Id);
    }

    [Fact]
    public void StandardCableIsPreferredOverExtraCables()
    {
        AudioEndpointInfo cableA = Devices.Cable(name: "CABLE-A Input (VB-Audio Cable A)", isDefault: false) with { Id = "{a}" };
        Assert.Equal(Devices.CableId, DeviceClassifier.FindDefaultSource([cableA, Devices.Cable(isDefault: false)])?.Id);
        Assert.Equal("{a}", DeviceClassifier.FindDefaultSource([cableA])?.Id);
    }

    [Fact]
    public void NoCableMeansNoSource()
    {
        Assert.Null(DeviceClassifier.FindDefaultSource([Devices.Monitor("{m1}"), Devices.Headphones()]));
        Assert.Null(DeviceClassifier.FindDefaultSource([Devices.Cable16()]));
    }

    [Fact]
    public void ConfiguredSourceWinsWhenPresent()
    {
        List<AudioEndpointInfo> endpoints = Devices.ThreeMonitorRig();
        Assert.Equal("{phones}", DeviceClassifier.ResolveSource(endpoints, "{PHONES}")?.Id);
        Assert.Equal(Devices.CableId, DeviceClassifier.ResolveSource(endpoints, "{gone}")?.Id);
        Assert.Equal(Devices.CableId, DeviceClassifier.ResolveSource(endpoints, null)?.Id);
    }

    [Fact]
    public void CablesAreNeverOfferedAsOutputs()
    {
        IReadOnlyList<AudioEndpointInfo> outputs = DeviceClassifier.OutputCandidates(Devices.ThreeMonitorRig());
        Assert.Equal(["{m1}", "{m2}", "{m3}", "{phones}"], outputs.Select(o => o.Id));
    }

    [Fact]
    public void MonitorsAreRecognisedByFormFactor()
    {
        Assert.True(DeviceClassifier.LooksLikeMonitor(Devices.Monitor("{m}") with { InterfaceName = "Something Else" }));
    }

    [Theory]
    [InlineData("NVIDIA High Definition Audio")]
    [InlineData("AMD High Definition Audio Device")]
    [InlineData("Intel(R) Display Audio")]
    public void MonitorsAreRecognisedByGraphicsAdapterName(string adapter)
    {
        AudioEndpointInfo endpoint = Devices.Monitor("{m}") with { InterfaceName = adapter, FormFactor = EndpointFormFactor.Unknown };
        Assert.True(DeviceClassifier.LooksLikeMonitor(endpoint));
    }

    [Fact]
    public void OtherDevicesAreNotMonitors()
    {
        Assert.False(DeviceClassifier.LooksLikeMonitor(Devices.Headphones()));
        Assert.False(DeviceClassifier.LooksLikeMonitor(Devices.Cable()));
        AudioEndpointInfo virtualNvidia = Devices.Headphones() with
        {
            FriendlyName = "Speakers (NVIDIA Virtual Audio Device (Wave Extensible) (WDM))",
            InterfaceName = "NVIDIA Virtual Audio Device (Wave Extensible) (WDM)",
            FormFactor = EndpointFormFactor.Speakers,
        };
        Assert.False(DeviceClassifier.LooksLikeMonitor(virtualNvidia));
    }
}

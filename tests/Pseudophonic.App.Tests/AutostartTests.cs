namespace Pseudophonic.App.Tests;

public class AutostartTests
{
    private const string Exe = @"C:\Program Files\Pseudophonic\Pseudophonic.exe";

    [Fact]
    public void OffWhenNeitherEntryExists()
    {
        var manager = new AutostartManager(new FakeRunKeys(), Exe);
        Assert.Equal(AutostartState.Off, manager.State);
        Assert.False(manager.IsEnabled);
        Assert.True(manager.CanChange);
    }

    [Fact]
    public void EnablingWritesAQuotedPathWithTheTraySwitch()
    {
        var keys = new FakeRunKeys();
        var manager = new AutostartManager(keys, Exe);
        Assert.True(manager.SetEnabled(true));
        Assert.Equal($"\"{Exe}\" --tray", keys.User);
        Assert.Equal(AutostartState.PerUser, manager.State);
        Assert.True(CommandLine.Parse(["--tray"]).StartInTray);
    }

    [Fact]
    public void DisablingRemovesThePerUserEntry()
    {
        var keys = new FakeRunKeys { User = "anything" };
        var manager = new AutostartManager(keys, Exe);
        Assert.True(manager.SetEnabled(false));
        Assert.Null(keys.User);
        Assert.Equal(AutostartState.Off, manager.State);
    }

    [Fact]
    public void InstallerEntryIsInChargeAndIsNeverTouched()
    {
        var keys = new FakeRunKeys { Machine = $"\"{Exe}\"" };
        var manager = new AutostartManager(keys, Exe);
        Assert.Equal(AutostartState.MachineWide, manager.State);
        Assert.True(manager.IsEnabled);
        Assert.False(manager.CanChange);
        Assert.False(manager.SetEnabled(false));
        Assert.False(manager.SetEnabled(true));
        Assert.Null(keys.User);
        Assert.NotNull(keys.Machine);
    }

    [Fact]
    public void LeftoverPerUserEntryIsRemovedOnceTheInstallerEntryExists()
    {
        var keys = new FakeRunKeys { Machine = $"\"{Exe}\"", User = $"\"{Exe}\" --tray" };
        var manager = new AutostartManager(keys, Exe);
        Assert.True(manager.RemoveDuplicate());
        Assert.Null(keys.User);
        Assert.False(manager.RemoveDuplicate());
    }

    [Fact]
    public void PerUserEntryFollowsTheExecutableWhenItMoves()
    {
        var keys = new FakeRunKeys { User = "\"D:\\Old\\Pseudophonic.exe\" --tray" };
        var manager = new AutostartManager(keys, Exe);
        Assert.True(manager.RemoveDuplicate());
        Assert.Equal(manager.Command, keys.User);
    }

    [Fact]
    public void RegistryRefusalIsReportedNotThrown()
    {
        var manager = new AutostartManager(new FakeRunKeys { Locked = true }, Exe);
        Assert.False(manager.SetEnabled(true));
    }
}

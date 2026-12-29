namespace Pseudophonic.App.Tests;

public class CommandLineTests
{
    [Fact]
    public void NoArgumentsRunsTheAppWithAWindow()
    {
        CommandLineOptions options = CommandLine.Parse([]);
        Assert.Equal(AppCommand.Run, options.Command);
        Assert.False(options.StartInTray);
        Assert.False(options.IsConsoleMode);
    }

    [Theory]
    [InlineData("--tray")]
    [InlineData("--TRAY")]
    [InlineData("/tray")]
    public void TraySwitchStartsHidden(string arg)
    {
        CommandLineOptions options = CommandLine.Parse([arg]);
        Assert.Equal(AppCommand.Run, options.Command);
        Assert.True(options.StartInTray);
    }

    [Theory]
    [InlineData("--version", AppCommand.Version)]
    [InlineData("-v", AppCommand.Version)]
    [InlineData("/version", AppCommand.Version)]
    [InlineData("--list-devices", AppCommand.ListDevices)]
    [InlineData("--help", AppCommand.Help)]
    [InlineData("/?", AppCommand.Help)]
    public void ConsoleCommands(string arg, AppCommand expected)
    {
        CommandLineOptions options = CommandLine.Parse([arg]);
        Assert.Equal(expected, options.Command);
        Assert.True(options.IsConsoleMode);
    }

    [Fact]
    public void DiagnoseTakesAFile()
    {
        CommandLineOptions options = CommandLine.Parse(["--diagnose", "/tmp/Report File.txt"]);
        Assert.Equal(AppCommand.Diagnose, options.Command);
        Assert.Equal("/tmp/Report File.txt", options.DiagnosePath);
    }

    [Fact]
    public void DiagnoseAcceptsEqualsForm()
    {
        CommandLineOptions options = CommandLine.Parse([@"--diagnose=C:\Temp\Out.txt"]);
        Assert.Equal(AppCommand.Diagnose, options.Command);
        Assert.Equal(@"C:\Temp\Out.txt", options.DiagnosePath);
    }

    [Fact]
    public void DiagnoseWithoutAFileIsRejected()
    {
        CommandLineOptions options = CommandLine.Parse(["--diagnose"]);
        Assert.Equal(AppCommand.Invalid, options.Command);
        Assert.Contains("file", options.Error);
    }

    [Fact]
    public void UnknownOptionIsRejected()
    {
        CommandLineOptions options = CommandLine.Parse(["--frobnicate"]);
        Assert.Equal(AppCommand.Invalid, options.Command);
        Assert.Contains("--frobnicate", options.Error);
    }

    [Fact]
    public void FirstConsoleCommandWins()
    {
        Assert.Equal(AppCommand.Version, CommandLine.Parse(["--version", "--list-devices"]).Command);
    }

    [Fact]
    public void TrayDoesNotOverrideAConsoleCommand()
    {
        CommandLineOptions options = CommandLine.Parse(["--tray", "--version"]);
        Assert.Equal(AppCommand.Version, options.Command);
    }
}

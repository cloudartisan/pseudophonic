namespace Pseudophonic.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        CommandLineOptions options = CommandLine.Parse(args);
        return options.IsConsoleMode ? RunConsole(options) : RunTray(options);
    }

    /// <summary>--version, --list-devices, --diagnose and --help: print and exit. No window is ever created.</summary>
    private static int RunConsole(CommandLineOptions options)
    {
        (TextWriter output, TextWriter error) = ConsoleBridge.Open();
        try
        {
            return CliRunner.CreateDefault().Run(options, output, error);
        }
        catch (Exception ex)
        {
            // Last resort, so that a support run always ends with a message and a failure code.
            try
            {
                error.WriteLine($"Pseudophonic failed: {ex.Message}");
                error.Flush();
            }
            catch (Exception)
            {
                // Nothing left to try.
            }

            return CliRunner.Failure;
        }
    }

    private static int RunTray(CommandLineOptions options)
    {
        using SingleInstance instance = SingleInstance.Acquire();
        if (!instance.IsFirst)
        {
            // Opening Pseudophonic again from the Start menu brings up the running copy's window.
            // A second autostart launch (--tray) stays silent.
            if (!options.StartInTray)
            {
                instance.SignalFirst();
            }

            return 0;
        }

        ApplicationConfiguration.Initialize();

        // Route exceptions on the UI thread to Application.ThreadException, where they are logged and
        // the tray carries on. This must be set before the first window is created.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        using var app = new TrayApplication(options, instance);
        Application.Run(app);
        return 0;
    }
}

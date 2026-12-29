using System.Globalization;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>
/// The application while it lives in the notification area: the tray icon and its menu, the session
/// controller, and the glue that brings events from audio threads onto the UI thread.
/// </summary>
internal sealed class TrayApplication : ApplicationContext, IAppHost
{
    private readonly AppPaths _paths = AppPaths.Default;
    private readonly AppLog _log;
    private readonly SingleInstance _instance;
    private readonly MessageWindow _window;
    private readonly IAudioDeviceCatalogue _catalogue;
    private readonly SessionController _controller;
    private readonly AutostartManager _autostart;
    private readonly Debouncer _deviceDebounce;
    private readonly ProblemNotifier _notifier = new();
    private readonly NotifyIcon _notifyIcon;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Dictionary<IconState, Icon> _icons = [];

    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _enableItem = new();
    private readonly ToolStripMenuItem _presetItem = new("&Preset");
    private readonly ToolStripMenuItem _settingsItem = new("Open &settings");
    private readonly ToolStripMenuItem _wizardItem = new("&Run set-up again");
    private readonly ToolStripMenuItem _autostartItem = new("Start &with Windows");

    private PseudophonicConfig _config;
    private AppSettings _settings;
    private WizardForm? _wizard;
    private SettingsForm? _settingsForm;
    private CableReminderForm? _reminder;
    private bool _previewing;
    private bool _shutDown;
    private DateTime _lastErrorBalloon = DateTime.MinValue;

    public TrayApplication(CommandLineOptions options, SingleInstance instance)
    {
        _instance = instance;
        _log = new AppLog(_paths.LogDirectory);
        _log.Info($"Pseudophonic {AppVersion.Informational} starting{(options.StartInTray ? " in the tray" : "")}.");

        Application.ThreadException += (_, e) => OnUnhandledException("UI thread", e.Exception, canContinue: true);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            OnUnhandledException("background thread", e.ExceptionObject as Exception, canContinue: !e.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _log.Error("An unobserved task failed.", e.Exception);
            e.SetObserved();
        };

        _config = ConfigStore.LoadOrDefault(_paths.ConfigPath, out string? configError);
        bool configSetAside = false;
        if (configError != null)
        {
            // Keep the damaged file: the next save would otherwise write over it for good.
            string? kept = ConfigStore.SetAside(_paths.ConfigPath, DateTime.Now);
            configSetAside = true;
            _log.Warn(kept != null
                ? $"The config file could not be read ({configError}). It was renamed to {kept} and defaults are in use."
                : $"The config file could not be read ({configError}) and could not be renamed. Defaults are in use.");
        }

        _settings = AppSettingsStore.LoadOrDefault(_paths.SettingsPath, out string? settingsError);
        if (settingsError != null)
        {
            _log.Warn($"The settings file could not be read and defaults are in use: {settingsError}");
        }

        // A hidden top-level window: the target for cross-thread calls, and the window that receives
        // WM_CLOSE and the end-session messages from Windows, the installer and Restart Manager.
        _window = new MessageWindow(this);
        _ = _window.Handle;

        _catalogue = new WasapiDeviceCatalogue();
        _deviceDebounce = new Debouncer(TimeSpan.FromMilliseconds(500), () => Post(OnDevicesChanged));
        _catalogue.DevicesChanged += (_, _) => _deviceDebounce.Trigger();

        _controller = new SessionController(_catalogue, new WasapiSessionFactory(), _log.Info, readLoopback: LoopbackSwitchReader.Read);
        _controller.StatusChanged += (_, _) => Post(OnStatusChanged);

        _autostart = new AutostartManager(new RegistryRunKeyStore(), Environment.ProcessPath ?? Application.ExecutablePath);
        if (_autostart.RemoveDuplicate())
        {
            _log.Info("Tidied the per-user autostart entry.");
        }

        foreach (IconState state in Enum.GetValues<IconState>())
        {
            _icons[state] = Ui.TrayIcon(state, SystemInformation.SmallIconSize);
        }

        _notifyIcon = new NotifyIcon
        {
            Icon = _icons[IconState.Stopped],
            Text = "Pseudophonic",
            ContextMenuStrip = BuildMenu(),
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
        _notifyIcon.BalloonTipClicked += (_, _) => ShowMainWindow();

        _instance.ShowRequested += (_, _) => Post(ShowMainWindow);

        _controller.Apply(_config, _settings);
        OnStatusChanged();

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) => OnTimer();
        _timer.Start();

        if (configSetAside)
        {
            Post(() => Balloon("Your Pseudophonic settings file was damaged, so it has been put aside. Please run set-up again."));
        }

        // Started by Windows at sign-in (--tray), Pseudophonic normally stays out of the way. But when
        // there is nothing set up to run, staying hidden would leave the user with no sound and no
        // clue: that is the first start after the VB-CABLE restart, or a start after the settings
        // file was lost. Then the wizard opens by itself.
        if (!options.StartInTray || NeedsSetup)
        {
            // Wait for the message loop to start before showing a window.
            Post(ShowMainWindow);
        }
    }

    public event EventHandler? DevicesChanged;

    public event EventHandler? StatusChanged;

    public event EventHandler? ConfigChanged;

    public PseudophonicConfig Config => _config;

    public AppSettings Settings => _settings;

    public SessionController Controller => _controller;

    public IAudioTools Tools { get; } = new WasapiAudioTools();

    public AutostartManager Autostart => _autostart;

    public AppLog Log => _log;

    /// <summary>True when set-up has never been finished, or there is no output left to play on.</summary>
    private bool NeedsSetup => !_settings.SetupComplete || !_config.Outputs.Any(o => o.Enabled);

    public IReadOnlyList<AudioEndpointInfo> ReadEndpoints()
    {
        try
        {
            return _catalogue.GetRenderEndpoints();
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _log.Warn($"Could not list the playback devices: {ex.Message}");
            return [];
        }
    }

    public bool Commit(PseudophonicConfig config, AppSettings settings, out string? error)
    {
        error = null;
        try
        {
            ConfigStore.Save(_paths.ConfigPath, config);
            AppSettingsStore.Save(_paths.SettingsPath, settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            error = ex.Message;
            _log.Error($"Could not save the settings: {ex.Message}");
            return false;
        }

        _config = config;
        _settings = settings;
        _previewing = false;
        _log.Info($"Settings saved: preset {config.Preset}, {config.Outputs.Count(o => o.Enabled)} output(s), enabled {settings.Enabled}.");
        _controller.Apply(config, settings);
        UpdateMenu();
        ConfigChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Preview(PseudophonicConfig config, AppSettings settings)
    {
        if (_shutDown)
        {
            return;
        }

        _previewing = true;
        _controller.Apply(config, settings);
    }

    public void EndPreview()
    {
        if (_previewing && !_shutDown)
        {
            _previewing = false;
            _controller.Apply(_config, _settings);
        }
    }

    public void ShowWizard()
    {
        if (_wizard is { IsDisposed: false })
        {
            Activate(_wizard);
            return;
        }

        // The wizard and the settings window would fight over the same settings, so only one is open.
        _settingsForm?.CloseWithoutAsking();
        _wizard = new WizardForm(this);
        _wizard.FormClosed += (_, _) =>
        {
            _wizard = null;
            UpdateMenu();
        };
        UpdateMenu();
        _wizard.Show();
        Activate(_wizard);
    }

    public void SaveDiagnostics(IWin32Window? owner)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Save diagnostics log",
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = string.Create(CultureInfo.InvariantCulture, $"Pseudophonic-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.txt"),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            OverwritePrompt = true,
        };
        DialogResult result = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (result != DialogResult.OK)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, BuildDiagnostics());
            _log.Info($"Diagnostics saved to {dialog.FileName}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            // The user asked for this and is looking at the dialog, so a message box is right here.
            MessageBox.Show(
                $"The file could not be saved.\n\n{ex.Message}",
                "Pseudophonic",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    /// <summary>Stops the audio and removes the tray icon. Safe to call more than once.</summary>
    public void Shutdown()
    {
        if (_shutDown)
        {
            return;
        }

        _shutDown = true;
        _log.Info("Pseudophonic is closing.");
        _timer.Stop();
        _notifyIcon.Visible = false;
        try
        {
            _reminder?.Close();
            _wizard?.Close();
            _settingsForm?.CloseWithoutAsking();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // A window that will not close must not stop the audio from being shut down.
        }

        _deviceDebounce.Dispose();
        _controller.Dispose();
        _catalogue.Dispose();
    }

    /// <summary>Ends the program in an orderly way.</summary>
    public void Quit()
    {
        Shutdown();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Shutdown();
            _timer.Dispose();
            _notifyIcon.Dispose();
            foreach (Icon icon in _icons.Values)
            {
                icon.Dispose();
            }

            _window.Dispose();
        }

        base.Dispose(disposing);
    }

    private static void Activate(Form form)
    {
        if (form.WindowState == FormWindowState.Minimized)
        {
            form.WindowState = FormWindowState.Normal;
        }

        form.Show();
        form.Activate();
        form.BringToFront();
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        _enableItem.Click += (_, _) => ToggleEnabledFromMenu();
        _settingsItem.Click += (_, _) => ShowSettings();
        _wizardItem.Click += (_, _) => ShowWizard();
        _autostartItem.Click += (_, _) => ToggleAutostart();

        var diagnostics = new ToolStripMenuItem("Save &diagnostics log...");
        diagnostics.Click += (_, _) => SaveDiagnostics(null);
        var exit = new ToolStripMenuItem("E&xit");
        exit.Click += (_, _) => ExitFromMenu();

        foreach (string name in Presets.All.Select(p => p.Name).Append(Presets.Custom))
        {
            var item = new ToolStripMenuItem(name) { Tag = name };
            item.ToolTipText = Presets.Find(name)?.Description ?? "Your own values, from the settings window.";
            item.Click += (_, _) => SetPreset(name);
            _presetItem.DropDownItems.Add(item);
        }

        menu.Items.AddRange(
        [
            _statusItem,
            new ToolStripSeparator(),
            _enableItem,
            _presetItem,
            new ToolStripSeparator(),
            _settingsItem,
            _wizardItem,
            diagnostics,
            _autostartItem,
            new ToolStripSeparator(),
            exit,
        ]);
        menu.Opening += (_, _) => UpdateMenu();
        return menu;
    }

    private void UpdateMenu()
    {
        AppStatus status = _controller.Status;
        _statusItem.Text = $"Pseudophonic: {status.Summary}";
        _enableItem.Text = _settings.Enabled ? "&Disable Pseudophonic" : "&Enable Pseudophonic";

        // While the wizard is open it owns the settings, so the shortcuts that change them are greyed out.
        bool wizardOpen = _wizard is { IsDisposed: false };
        _enableItem.Enabled = !wizardOpen;
        _presetItem.Enabled = !wizardOpen;
        _settingsItem.Enabled = !wizardOpen;

        string current = Presets.Find(_config.Preset)?.Name ?? Presets.Custom;
        foreach (ToolStripMenuItem item in _presetItem.DropDownItems.OfType<ToolStripMenuItem>())
        {
            item.Checked = string.Equals(item.Tag as string, current, StringComparison.Ordinal);
        }

        AutostartState autostart = _autostart.State;
        _autostartItem.Checked = autostart != AutostartState.Off;
        _autostartItem.Enabled = autostart != AutostartState.MachineWide;
        _autostartItem.ToolTipText = autostart == AutostartState.MachineWide
            ? "Set by the installer for everyone on this PC. Run the installer again to change it."
            : "";
    }

    private void SetEnabled(bool enabled)
    {
        if (!Commit(_config, _settings with { Enabled = enabled }, out string? error))
        {
            Balloon($"That could not be saved: {error}");
        }
    }

    private void ToggleEnabledFromMenu()
    {
        bool enable = !_settings.Enabled;
        SetEnabled(enable);
        if (!enable && !_settings.Enabled)
        {
            ShowCableReminder();
        }
    }

    /// <summary>
    /// The user chose Exit. Only this path shows the reminder: a close asked for by Windows or by the
    /// installer goes straight to <see cref="Quit"/> and is never held up by a message.
    /// </summary>
    private void ExitFromMenu()
    {
        ShowCableReminder();
        Quit();
    }

    /// <summary>
    /// Tells the user, once per click and only when it applies, that Windows still plays into VB-CABLE.
    /// Returns when the message has been closed.
    /// </summary>
    private void ShowCableReminder()
    {
        if (_shutDown || _reminder != null || !CableReminder.ShouldShow(_settings, ReadEndpoints(), _config.SourceDeviceId))
        {
            return;
        }

        bool hide;
        using (var form = new CableReminderForm())
        {
            _reminder = form;
            try
            {
                form.ShowDialog();
                hide = form.DoNotShowAgain;
            }
            finally
            {
                _reminder = null;
            }
        }

        if (!hide || _shutDown)
        {
            return;
        }

        // Only the settings file changes. The audio session is not touched.
        AppSettings settings = _settings with { HideCableReminder = true };
        try
        {
            AppSettingsStore.Save(_paths.SettingsPath, settings);
            _settings = settings;
            ConfigChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            _log.Warn($"Could not save the settings: {ex.Message}");
        }
    }

    private void SetPreset(string name)
    {
        if (!Commit(_config with { Preset = name }, _settings, out string? error))
        {
            Balloon($"That could not be saved: {error}");
        }
    }

    private void ToggleAutostart()
    {
        bool wanted = !_autostart.IsEnabled;
        if (!_autostart.SetEnabled(wanted))
        {
            Balloon("Windows would not let Pseudophonic change that setting.");
        }
        else
        {
            _log.Info($"Start with Windows turned {(wanted ? "on" : "off")}.");
        }

        UpdateMenu();
    }

    private void ShowMainWindow()
    {
        if (_shutDown)
        {
            return;
        }

        if (_wizard is { IsDisposed: false } || NeedsSetup)
        {
            ShowWizard();
        }
        else
        {
            ShowSettings();
        }
    }

    private void ShowSettings()
    {
        if (_wizard is { IsDisposed: false })
        {
            Activate(_wizard);
            return;
        }

        if (_settingsForm is { IsDisposed: false })
        {
            Activate(_settingsForm);
            return;
        }

        _settingsForm = new SettingsForm(this);
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
        Activate(_settingsForm);
    }

    private void OnDevicesChanged()
    {
        if (_shutDown)
        {
            return;
        }

        _controller.Refresh();
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnStatusChanged()
    {
        if (_shutDown)
        {
            return;
        }

        AppStatus status = _controller.Status;
        _notifyIcon.Icon = _icons[status.Icon];

        // Older versions of Windows cut tooltips off at 63 characters, so stay inside that.
        string tip = $"Pseudophonic: {status.Summary}";
        _notifyIcon.Text = tip.Length <= 63 ? tip : tip[..63];
        UpdateMenu();
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTimer()
    {
        if (_shutDown)
        {
            return;
        }

        _controller.Tick();

        // No tips while the wizard is open: the user is in the middle of changing things.
        if (_wizard is { IsDisposed: false })
        {
            return;
        }

        string? tip = _notifier.Observe(_controller.Status);
        if (tip != null)
        {
            Balloon(tip);
        }
    }

    private void Balloon(string text)
    {
        if (_shutDown)
        {
            return;
        }

        _notifyIcon.ShowBalloonTip(8000, "Pseudophonic", text, ToolTipIcon.Info);
    }

    private string BuildDiagnostics()
    {
        SessionDiagnostics? live = _controller.GetDiagnostics();
        return DiagnosticsReport.Build(
            AppVersion.Informational,
            _paths,
            DiagnosticsReport.DescribeEndpoints(_catalogue),
            File.Exists(_paths.ConfigPath) ? _config : null,
            null,
            _settings,
            _controller.Status,
            live != null ? DiagnosticsFormatter.Format(live) : null,
            _log.ReadTail(),
            LoopbackSwitchReader.Read());
    }

    private void OnUnhandledException(string where, Exception? exception, bool canContinue)
    {
        _log.Error($"Unhandled exception on a {where}{(canContinue ? "" : " (the program is ending)")}.", exception ?? new InvalidOperationException("Unknown error."));
        if (!canContinue || _shutDown)
        {
            return;
        }

        // Tell the user once in a while, without a message box, and keep the tray alive.
        if (DateTime.UtcNow - _lastErrorBalloon > TimeSpan.FromMinutes(10))
        {
            _lastErrorBalloon = DateTime.UtcNow;
            Post(() => Balloon("Something went wrong, but Pseudophonic is still running. The details are in its log."));
        }
    }

    /// <summary>Runs an action on the UI thread, from any thread. Dropped silently if the program is closing.</summary>
    private void Post(Action action)
    {
        try
        {
            if (!_shutDown && _window.IsHandleCreated && !_window.IsDisposed)
            {
                _window.BeginInvoke(action);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The window went away between the check and the call.
        }
    }

    /// <summary>
    /// A window that is never shown. It gives Windows something to send WM_CLOSE, WM_QUERYENDSESSION and
    /// WM_ENDSESSION to, so that sign-out, shutdown, "taskkill" without /F and the installer's Restart
    /// Manager request all stop the audio cleanly and promptly.
    /// </summary>
    private sealed class MessageWindow : Form
    {
        private readonly TrayApplication _owner;

        public MessageWindow(TrayApplication owner)
        {
            _owner = owner;
            Text = "Pseudophonic";
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
        }

        protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case NativeMethods.WmQueryEndSession:
                    // Always agree. There is never unsaved work to protect.
                    m.Result = 1;
                    return;
                case NativeMethods.WmEndSession:
                    if (m.WParam != 0)
                    {
                        // Windows may end the process as soon as this returns, so stop the audio now.
                        _owner.Quit();
                    }

                    m.Result = 0;
                    return;
                case NativeMethods.WmClose:
                    _owner.Quit();
                    return;
                default:
                    base.WndProc(ref m);
                    break;
            }
        }
    }
}

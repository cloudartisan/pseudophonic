using System.Globalization;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>
/// The set-up wizard. One decision per page, in plain words. All the state and the rules for moving
/// between pages are in <see cref="WizardModel"/>. This class only draws it.
/// </summary>
internal sealed class WizardForm : Form
{
    private readonly IAppHost _host;
    private readonly WizardModel _model;
    private readonly Label _title;
    private readonly Label _step;
    private readonly Panel _pageHost;
    private readonly Label _blocked;
    private readonly Button _back;
    private readonly Button _next;
    private readonly Button _cancel;
    private readonly Dictionary<WizardPage, StackPanel> _pages = [];
    private readonly System.Windows.Forms.Timer _trimTimer = new() { Interval = 600 };
    private readonly System.Windows.Forms.Timer _clickTimer = new() { Interval = 100 };
    private readonly ClickQueue _clicks;
    private readonly Font _titleFont;

    // Cable page.
    private readonly Label _cableStatus;
    private readonly Label _cableSteps;

    // Default device page.
    private readonly Label _defaultStatus;
    private readonly Label _surroundStatus;
    private readonly Label _defaultSteps;
    private readonly Label _soundPanelError;

    // Outputs page.
    private readonly FlowLayoutPanel _choicesHost;

    // Arrange page.
    private readonly FlowLayoutPanel _cardsHost;
    private readonly LayoutDiagram _diagram;
    private readonly Label _toneError;

    // Alignment page.
    private readonly Label _alignStatus;
    private readonly FlowLayoutPanel _trimsHost;

    // Volume page.
    private readonly Button _volumeButton;
    private readonly Label _volumeResult;

    // Finish page.
    private readonly List<RadioButton> _presetButtons = [];
    private readonly CheckBox _autostart;

    private bool _finished;
    private bool _volumeRunning;

    public WizardForm(IAppHost host)
    {
        _host = host;
        _model = new WizardModel(host.Config, host.Settings, host.Autostart.State);
        _model.UpdateDevices(host.ReadEndpoints(), LoopbackSwitchReader.Read());
        _clicks = new ClickQueue(() => host.Controller.Status, host.Controller.PlayClick);

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Pseudophonic set-up";
        Icon = Ui.WindowIcon();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(720, 580);
        MinimumSize = new Size(520, 420);
        MaximizeBox = false;
        _titleFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.45f, FontStyle.Regular);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Padding = new Padding(12, 10, 12, 2),
        };
        _step = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 0) };
        _title = new Label { AutoSize = true, Font = _titleFont, Margin = new Padding(3, 0, 3, 4), UseMnemonic = false };
        header.Controls.Add(_step);
        header.Controls.Add(_title);
        root.Controls.Add(header, 0, 0);

        _pageHost = new Panel { Dock = DockStyle.Fill };
        root.Controls.Add(_pageHost, 0, 1);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Padding = new Padding(9, 4, 9, 8) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _blocked = new Label { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = SystemColors.GrayText, UseMnemonic = false };
        _back = Ui.Button("< &Back", (_, _) => Go(_model.Back()));
        _next = Ui.Button("&Next >", (_, _) => OnNext());
        _cancel = Ui.Button("Cancel", (_, _) => Close());
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right };
        buttons.Controls.AddRange([_back, _next, _cancel]);
        footer.Controls.Add(_blocked, 0, 0);
        footer.Controls.Add(buttons, 1, 0);
        root.Controls.Add(footer, 0, 2);
        Controls.Add(root);
        AcceptButton = _next;
        CancelButton = _cancel;

        // Page 1: VB-CABLE.
        StackPanel cable = NewPage(WizardPage.Cable);
        cable.Add(Ui.Text("Pseudophonic plays your game's sound on all your monitors at once, and moves it left and right to match the action."));
        cable.Add(Ui.Text("It needs one free helper called VB-CABLE, which lets Pseudophonic listen to the sound Windows is playing."));
        _cableStatus = cable.Add(Ui.Text("", bold: true, baseFont: Font));
        _cableSteps = cable.Add(Ui.Text(
            "1. Open the link below and download VB-CABLE.\n" +
            "2. Unzip the download, right-click VBCABLE_Setup_x64 and choose \"Run as administrator\".\n" +
            "3. Restart Windows if it asks you to.\n\n" +
            "This page notices by itself when VB-CABLE has been installed."));
        var link = new LinkLabel { Text = SetupChecks.VbCableUrl, AutoSize = true, Margin = new Padding(3, 4, 3, 6) };
        link.LinkClicked += (_, _) => Ui.TryStart(SetupChecks.VbCableUrl);
        cable.Add(link);
        cable.Add(Ui.Text(SetupChecks.VbCableCredit));
        cable.Add(Ui.Button("&Check again", (_, _) => ReloadDevices()));

        // Page 2: default device and 5.1.
        StackPanel defaults = NewPage(WizardPage.DefaultDevice);
        defaults.Add(Ui.Text("Windows has to send its sound to VB-CABLE, in 5.1 surround, for Pseudophonic to place it around you."));
        _defaultStatus = defaults.Add(Ui.Text("", bold: true, baseFont: Font));
        _surroundStatus = defaults.Add(Ui.Text("", bold: true, baseFont: Font));
        _defaultSteps = defaults.Add(Ui.Text(""));
        defaults.Add(Ui.Button("&Open Windows sound settings", (_, _) => OpenSoundPanel()));
        _soundPanelError = defaults.Add(Ui.Text(""));
        _soundPanelError.Visible = false;
        defaults.Add(Ui.Text("Older versions of VB-CABLE call the device \"CABLE Input\". If you also see \"CABLE In 16 Ch\", leave that one alone."));
        defaults.Add(Ui.Text("You can carry on with stereo. Pseudophonic will still spread the sound across your screens, but it cannot place sounds beside or behind you."));
        defaults.Add(Ui.Text("Pseudophonic never changes these Windows settings itself."));

        // Page 3: choose outputs.
        StackPanel outputs = NewPage(WizardPage.Outputs);
        outputs.Add(Ui.Text("Tick every monitor or speaker that should play. Anything that looks like a monitor is ticked for you."));
        _choicesHost = outputs.Add(Ui.DynamicList(FlowDirection.TopDown));
        outputs.Add(Ui.Text("A monitor only shows up here if it has speakers, is switched on and is connected by HDMI or DisplayPort."));

        // Page 4: arrange.
        StackPanel arrange = NewPage(WizardPage.Arrange);
        arrange.Add(Ui.Text("Press Play on each one and listen for where the beeps come from. Then use the Left and Right buttons until the order here matches your desk, from left to right."));
        _cardsHost = arrange.Add(Ui.DynamicList(FlowDirection.LeftToRight));
        _toneError = arrange.Add(Ui.Text(""));
        _toneError.Visible = false;
        arrange.Add(Ui.Text("If a speaker is beside you or behind you, change \"In front\" to say so. The picture shows you in the middle, facing up."));
        _diagram = arrange.AddFill(new LayoutDiagram { Margin = new Padding(3, 6, 3, 6) });

        // Page 5: alignment.
        StackPanel align = NewPage(WizardPage.Alignment);
        _alignStatus = align.Add(Ui.Text("", bold: true, baseFont: Font));
        align.Add(Ui.Text("Press the button. You should hear one sharp click from every screen at the same moment."));
        align.Add(Ui.Button("&Play click", (_, _) => PlayClick()));
        align.Add(Ui.Text("If it sounds like an echo, drag the slider for the screen that clicks first until the echo goes away. Identical monitors normally need no adjustment at all."));
        _trimsHost = align.AddWide(Ui.DynamicList(FlowDirection.TopDown));
        align.Add(Ui.Text("Hear nothing? Check that the Windows volume is turned up and not muted."));

        // Page 6: volume check.
        StackPanel volume = NewPage(WizardPage.Volume);
        volume.Add(Ui.Text("Pseudophonic needs to find out how the Windows volume control affects the sound it picks up, so that your volume keys work as you expect."));
        volume.Add(Ui.Text("The check takes about two seconds. It plays a quiet tone and moves the Windows volume up and down, then puts it back exactly where it was. Please pause any game or music first."));
        _volumeButton = volume.Add(Ui.Button("&Run the volume check", (_, _) => RunVolumeCheck()));
        _volumeResult = volume.Add(Ui.Text("", bold: true, baseFont: Font));
        volume.Add(Ui.Text("You can skip this step. Pseudophonic will make a sensible guess, and you can run the check later from the settings window."));

        // Page 7: finish.
        StackPanel finish = NewPage(WizardPage.Finish);
        finish.Add(Ui.Text("Pick a sound style. You can change it at any time from the Pseudophonic icon next to the clock."));
        foreach (string name in Presets.All.Select(p => p.Name).Append(Presets.Custom))
        {
            Preset? preset = Presets.Find(name);
            if (preset == null && _model.Preset != Presets.Custom)
            {
                continue;
            }

            var radio = new RadioButton
            {
                Text = preset != null ? $"{preset.Name}: {preset.Description}" : "Custom: keep the values from the settings window.",
                Tag = name,
                AutoSize = true,
                Checked = name == _model.Preset,
                Margin = new Padding(12, 2, 3, 2),
                UseMnemonic = false,
            };
            radio.CheckedChanged += (_, _) =>
            {
                if (radio.Checked)
                {
                    _model.Preset = name;
                }
            };
            _presetButtons.Add(radio);
        }

        // Radio buttons only act as a group when they share a parent, so they get a panel of their own.
        var presetGroup = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 8) };
        presetGroup.Controls.AddRange([.. _presetButtons]);
        finish.Add(presetGroup);
        _autostart = finish.Add(new CheckBox
        {
            Text = "&Start Pseudophonic when I sign in to Windows",
            AutoSize = true,
            Checked = _model.StartWithWindows,
            Enabled = _model.CanChangeAutostart,
            Margin = new Padding(3, 4, 3, 2),
        });
        _autostart.CheckedChanged += (_, _) => _model.StartWithWindows = _autostart.Checked;
        if (!_model.CanChangeAutostart)
        {
            finish.Add(Ui.Text("The installer has already set Pseudophonic to start for everyone who uses this PC."));
        }

        finish.Add(Ui.Text("One last thing", bold: true, baseFont: Font));
        finish.Add(Ui.Text("In each game's audio settings, set the speaker or output mode to 5.1 or Home Theatre. Otherwise the game only sends stereo and nothing can be placed around you."));
        finish.Add(Ui.Text("Pseudophonic keeps running next to the clock. Right-click its icon to switch it off, change the style or open the settings."));

        ResumeLayout(true);

        _trimTimer.Tick += (_, _) =>
        {
            _trimTimer.Stop();
            ApplyPreview();
        };
        _clickTimer.Tick += (_, _) => ShowClickStep(_clicks.Poll());
        _host.DevicesChanged += OnDevicesChanged;
        _host.StatusChanged += OnStatusChanged;
        ShowPage();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Ui.FitToScreen(this);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _host.DevicesChanged -= OnDevicesChanged;
        _host.StatusChanged -= OnStatusChanged;
        _trimTimer.Stop();
        ForgetClick();
        if (!_finished)
        {
            // Put back whatever was running before the wizard started trying things out.
            _host.EndPreview();
        }

        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _trimTimer.Dispose();
            _clickTimer.Dispose();
            _titleFont.Dispose();
        }

        base.Dispose(disposing);
    }

    private static string TitleOf(WizardPage page) => page switch
    {
        WizardPage.Cable => "Welcome to Pseudophonic",
        WizardPage.DefaultDevice => "Send Windows sound to VB-CABLE",
        WizardPage.Outputs => "Choose where the sound should play",
        WizardPage.Arrange => "Put them in order",
        WizardPage.Alignment => "Check they play together",
        WizardPage.Volume => "Volume check",
        _ => "Nearly done",
    };

    private static string PlacementText(Placement placement) => placement switch
    {
        Placement.LeftSide => "To my left",
        Placement.RightSide => "To my right",
        Placement.Behind => "Behind me",
        _ => "In front",
    };

    private StackPanel NewPage(WizardPage page)
    {
        var panel = new StackPanel { Visible = false };
        _pages[page] = panel;
        _pageHost.Controls.Add(panel);
        return panel;
    }

    private void OnNext()
    {
        if (_model.IsLastPage)
        {
            Finish();
            return;
        }

        Go(_model.Next());
    }

    private void Go(bool moved)
    {
        if (!moved)
        {
            UpdateButtons();
            return;
        }

        ForgetClick();

        if (_model.Page == WizardPage.Alignment || _model.Page == WizardPage.Volume)
        {
            // From here on the user needs to hear the new arrangement, so run it without saving yet.
            ApplyPreview();
        }

        ShowPage();
    }

    private void ShowPage()
    {
        foreach ((WizardPage page, StackPanel panel) in _pages)
        {
            panel.Visible = page == _model.Page;
        }

        _title.Text = TitleOf(_model.Page);
        _step.Text = string.Create(CultureInfo.CurrentCulture, $"Step {_model.PageNumber} of {WizardModel.PageCount}");
        RefreshPage();
        StackPanel current = _pages[_model.Page];
        current.AutoScrollPosition = Point.Empty;
        current.SelectNextControl(null, forward: true, tabStopOnly: true, nested: true, wrap: false);
    }

    /// <summary>Redraws the parts of the current page that depend on devices or choices.</summary>
    private void RefreshPage()
    {
        switch (_model.Page)
        {
            case WizardPage.Cable:
                _cableStatus.Text = !_model.Cable.Installed
                    ? "VB-CABLE is not installed yet."
                    : _model.Cable.NeedsRepair
                        ? SetupChecks.RepairAdvice
                        : $"VB-CABLE is installed: {_model.Cable.CableName}. Choose Next.";
                _cableSteps.Visible = !_model.Cable.Installed;
                break;
            case WizardPage.DefaultDevice:
                RefreshDefaultDevicePage();
                break;
            case WizardPage.Outputs:
                RebuildChoices();
                break;
            case WizardPage.Arrange:
                RebuildCards();
                break;
            case WizardPage.Alignment:
                RebuildTrims();
                UpdateAlignStatus();
                break;
            case WizardPage.Volume:
                _volumeButton.Enabled = !_volumeRunning && _model.SourceId != null;
                break;
        }

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        _back.Enabled = _model.CanGoBack && !_volumeRunning;
        _next.Text = _model.IsLastPage ? "&Finish" : "&Next >";
        _next.Enabled = (_model.IsLastPage || _model.CanGoNext) && !_volumeRunning;
        _blocked.Text = _model.NextBlockedReason ?? "";
    }

    private void RefreshDefaultDevicePage()
    {
        CableCheck check = _model.Cable;
        if (!check.Installed)
        {
            _defaultStatus.Text = "VB-CABLE has gone missing. Go back a step.";
            _surroundStatus.Text = "";
            _defaultSteps.Text = "";
            return;
        }

        _defaultStatus.Text = check.CableIsDefault
            ? $"Default device: {check.CableName}. Good."
            : $"Windows is playing through \"{check.DefaultDeviceName ?? "nothing"}\". It needs to be \"{check.CableName}\".";
        _surroundStatus.Text = check.CableIsSurround
            ? "Surround: 5.1. Good."
            : check.CableChannels == 2
                ? "Surround: set to stereo. Directional surround needs 5.1."
                : string.Create(CultureInfo.CurrentCulture, $"Surround: set to {check.CableChannels} channels. Pseudophonic works best with 5.1.");
        _defaultSteps.Text = check.AllGood
            ? "Nothing to change here. Choose Next."
            : "1. Choose \"Open Windows sound settings\" below.\n" +
              $"2. On the Playback tab, click \"{check.CableName}\" once to select it.\n" +
              "3. Choose Set Default.\n" +
              "4. Choose Configure, pick 5.1 Surround, then keep choosing Next until Finish.\n" +
              "5. Choose OK and come back here. This page updates by itself.";
    }

    private void OpenSoundPanel()
    {
        bool opened = Ui.OpenSoundControlPanel();
        _soundPanelError.Visible = !opened;
        _soundPanelError.Text = opened ? "" : "That did not open. Press the Windows key, type \"Change system sounds\" and press Enter, then choose the Playback tab.";
    }

    private void RebuildChoices()
    {
        var list = new List<Control>();
        IReadOnlyList<OutputChoice> choices = _model.Choices;
        if (choices.Count == 0)
        {
            list.Add(Ui.Text("No speakers or monitors were found. Check they are switched on and plugged in."));
        }

        foreach (OutputChoice choice in choices)
        {
            var box = new CheckBox
            {
                Text = choice.Present ? choice.Name : $"{choice.Name} (not connected)",
                AutoSize = true,
                Checked = choice.Ticked,
                Margin = new Padding(3, 3, 3, 3),
                UseMnemonic = false,
            };
            box.CheckedChanged += (_, _) =>
            {
                _model.SetTicked(choice.Id, box.Checked);
                UpdateButtons();
            };
            list.Add(box);
        }

        Ui.Refill(_choicesHost, list);
    }

    private void RebuildCards(string? focusId = null, bool focusRight = false)
    {
        var cards = new List<Control>();
        Control? focus = null;
        int number = 0;
        foreach (LayoutItem item in _model.Layout.Items)
        {
            number++;
            string id = item.Id;
            var card = new GroupBox
            {
                Text = string.Create(CultureInfo.CurrentCulture, $"{number}"),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(3, 3, 6, 6),
                Padding = new Padding(6, 4, 6, 6),
            };
            var inner = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
            var name = new Label { Text = item.Name, AutoSize = true, MaximumSize = new Size(170, 0), MinimumSize = new Size(170, 0), Margin = new Padding(3, 2, 3, 4), UseMnemonic = false };
            Button play = Ui.Button("Play", (_, _) => { });
            play.AccessibleName = $"Play a test sound on {item.Name}";
            play.Click += async (_, _) => await PlayTone(id, play);
            Button left = Ui.SmallButton("< Left", $"Move {item.Name} left", 80);
            left.Click += (_, _) => MoveCard(id, toRight: false);
            left.Enabled = _model.Layout.CanMoveLeft(id);
            Button right = Ui.SmallButton("Right >", $"Move {item.Name} right", 80);
            right.Click += (_, _) => MoveCard(id, toRight: true);
            right.Enabled = _model.Layout.CanMoveRight(id);
            var placement = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = Ui.RowMargin, AccessibleName = $"Where {item.Name} is" };
            foreach (Placement value in Enum.GetValues<Placement>())
            {
                placement.Items.Add(PlacementText(value));
            }

            placement.SelectedIndex = (int)item.Placement;
            placement.SelectedIndexChanged += (_, _) =>
            {
                _model.Layout.SetPlacement(id, (Placement)placement.SelectedIndex);
                _diagram.SetOutputs(_model.Layout.ToOutputs());
            };
            inner.Controls.AddRange([name, play, Ui.Row(left, right), placement]);
            card.Controls.Add(inner);
            cards.Add(card);
            if (DeviceClassifier.SameId(id, focusId))
            {
                focus = focusRight ? (right.Enabled ? right : left) : (left.Enabled ? left : right);
            }
        }

        Ui.Refill(_cardsHost, cards);
        _diagram.SetOutputs(_model.Layout.ToOutputs());
        focus?.Select();
    }

    private void MoveCard(string id, bool toRight)
    {
        bool moved = toRight ? _model.Layout.MoveRight(id) : _model.Layout.MoveLeft(id);
        if (moved)
        {
            // Rebuild after the click has finished, and keep the keyboard focus on the device that moved.
            BeginInvoke(() => RebuildCards(id, toRight));
        }
    }

    private async Task PlayTone(string id, Button button)
    {
        button.Enabled = false;
        _toneError.Visible = false;
        try
        {
            await _host.Tools.PlayToneAsync(id);
        }
        catch (Exception ex) when (ex is AudioDeviceException or ArgumentException or InvalidOperationException)
        {
            _host.Log.Warn($"Test tone failed on {id}: {ex.Message}");
            if (!IsDisposed)
            {
                _toneError.Text = $"That one could not play: {ex.Message}";
                _toneError.Visible = true;
            }
        }
        finally
        {
            if (!button.IsDisposed)
            {
                button.Enabled = true;
            }
        }
    }

    private void RebuildTrims()
    {
        var table = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        int number = 0;
        foreach (LayoutItem item in _model.Layout.Items)
        {
            number++;
            string id = item.Id;
            var name = new Label
            {
                Text = string.Create(CultureInfo.CurrentCulture, $"{number}. {item.Name}"),
                AutoSize = true,
                MaximumSize = new Size(260, 0),
                Anchor = AnchorStyles.Left,
                Margin = new Padding(3, 6, 8, 6),
                UseMnemonic = false,
            };
            var value = new Label { AutoSize = true, Anchor = AnchorStyles.Left, MinimumSize = new Size(60, 0), Margin = new Padding(6, 6, 3, 6) };
            var slider = new TrackBar
            {
                Minimum = 0,
                Maximum = 100,
                TickFrequency = 10,
                SmallChange = 1,
                LargeChange = 5,
                Width = 240,
                Value = (int)Math.Clamp(Math.Round(item.TrimMs), 0, 100),
                AccessibleName = $"Delay for {item.Name} in milliseconds",
            };
            value.Text = string.Create(CultureInfo.CurrentCulture, $"{slider.Value} ms");
            slider.ValueChanged += (_, _) =>
            {
                value.Text = string.Create(CultureInfo.CurrentCulture, $"{slider.Value} ms");
                _model.Layout.SetTrim(id, slider.Value);

                // Each change restarts the sound for a moment, so wait until the slider comes to rest.
                _trimTimer.Stop();
                _trimTimer.Start();
            };
            table.Controls.Add(name);
            table.Controls.Add(slider);
            table.Controls.Add(value);
        }

        Ui.Refill(_trimsHost, [table]);
    }

    private void ApplyPreview()
    {
        _host.Preview(_model.BuildConfig(), _model.BuildSettings(finished: false));
        UpdateAlignStatus();
    }

    private void UpdateAlignStatus()
    {
        if (_clicks.IsWaiting)
        {
            // A click is queued. Its own message stays until it has played or given up.
            return;
        }

        AppStatus status = _host.Controller.Status;
        _alignStatus.Text = status.Kind switch
        {
            AppStateKind.Running => status.IsStereoSource ? "Ready (Windows is sending stereo)." : "Ready.",
            AppStateKind.Starting => "Getting ready...",
            _ => status.Detail,
        };
    }

    private void PlayClick()
    {
        if (_trimTimer.Enabled)
        {
            _trimTimer.Stop();
            ApplyPreview();
        }

        // Moving a slider restarts the sound, so it may not be ready. The click is kept and played when it is.
        ShowClickStep(_clicks.Request());
    }

    private void ShowClickStep(ClickStep step)
    {
        if (IsDisposed)
        {
            return;
        }

        switch (step)
        {
            case ClickStep.Waiting:
                _alignStatus.Text = "Getting ready. The click will play in a moment.";
                _clickTimer.Start();
                break;
            case ClickStep.TimedOut:
                _clickTimer.Stop();
                AppStatus status = _host.Controller.Status;
                _alignStatus.Text = status.Kind is AppStateKind.Running or AppStateKind.Starting
                    ? "The sound did not start in time, so the click did not play. Wait a few seconds and press the button again."
                    : $"The click did not play. {status.Detail}";
                break;
            default:
                _clickTimer.Stop();
                UpdateAlignStatus();
                break;
        }
    }

    private void ForgetClick()
    {
        _clickTimer.Stop();
        _clicks.Cancel();
    }

    private async void RunVolumeCheck()
    {
        string? source = _model.SourceId;
        if (source == null || _volumeRunning)
        {
            return;
        }

        _volumeRunning = true;
        _volumeButton.Enabled = false;
        _volumeResult.Text = "Checking...";
        UpdateButtons();
        try
        {
            VolumeCalibrationResult result = await Task.Run(() => _host.Tools.RunVolumeCheck(source));
            _host.Log.Info($"Volume check: {result.Summary}");
            if (IsDisposed)
            {
                return;
            }

            _model.SetVolumeCheckResult(result);
            _volumeResult.Text = result.Conclusive
                ? "Done. Pseudophonic now knows how your volume control behaves. Choose Next."
                : "The check could not tell for certain, so Pseudophonic will use its best guess. You can try again, or choose Next.";
            ApplyPreview();
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or ArgumentException)
        {
            _host.Log.Warn($"Volume check failed: {ex.Message}");
            if (!IsDisposed)
            {
                _volumeResult.Text = $"The check could not run: {ex.Message} You can try again, or choose Next to skip it.";
            }
        }
        finally
        {
            _volumeRunning = false;
            if (!IsDisposed)
            {
                RefreshPage();
            }
        }
    }

    private void Finish()
    {
        PseudophonicConfig config = _model.BuildConfig();
        AppSettings settings = _model.BuildSettings(finished: true);
        if (!_host.Commit(config, settings, out string? error))
        {
            _blocked.Text = $"Could not save: {error}";
            return;
        }

        if (_model.CanChangeAutostart && _host.Autostart.IsEnabled != _model.StartWithWindows && !_host.Autostart.SetEnabled(_model.StartWithWindows))
        {
            _host.Log.Warn("Windows refused the change to the autostart setting.");
        }

        _finished = true;
        Close();
    }

    private void ReloadDevices()
    {
        _model.UpdateDevices(_host.ReadEndpoints(), LoopbackSwitchReader.Read());
        RefreshPage();
    }

    private void OnDevicesChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
        {
            return;
        }

        // Do not rebuild a list the user may be half way through clicking, unless it has really changed.
        string before = Snapshot();
        _model.UpdateDevices(_host.ReadEndpoints(), LoopbackSwitchReader.Read());
        if (_model.Page is WizardPage.Cable or WizardPage.DefaultDevice || before != Snapshot())
        {
            RefreshPage();
        }
        else
        {
            UpdateButtons();
        }
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed && _model.Page == WizardPage.Alignment)
        {
            UpdateAlignStatus();
        }
    }

    private string Snapshot() =>
        string.Join("|", _model.Choices.Select(c => $"{c.Id}:{c.Name}:{c.Present}")) + "#" + string.Join("|", _model.Layout.Items.Select(i => i.Id));
}

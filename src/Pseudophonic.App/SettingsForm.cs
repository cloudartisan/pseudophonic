using System.Globalization;
using Pseudophonic.Audio.Windows;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>
/// The settings window: devices, sound options and live status. Edits collect in a
/// <see cref="SettingsModel"/> and reach the audio session only when Apply is chosen, because most
/// changes restart the session and cause a short gap in the sound.
/// </summary>
internal sealed class SettingsForm : Form
{
    private static readonly (VolumeMode Mode, string Text)[] VolumeModes =
    [
        (VolumeMode.Auto, "Work it out automatically"),
        (VolumeMode.ApplyInApp, "Pseudophonic applies the Windows volume"),
        (VolumeMode.AlreadyApplied, "Windows has already applied it"),
    ];

    private readonly IAppHost _host;
    private readonly TabControl _tabs;
    private readonly TabPage _statusTab;
    private readonly Button _apply;
    private readonly Label _message;
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 500 };

    // Devices tab.
    private readonly ComboBox _source;
    private readonly FlowLayoutPanel _gridHost;
    private readonly Label _toneError;

    // Sound tab.
    private readonly ComboBox _preset;
    private readonly Label _presetDescription;
    private readonly NumericUpDown _buffer;
    private readonly NumericUpDown _spread;
    private readonly NumericUpDown _lfe;
    private readonly CheckBox _upmix;
    private readonly ComboBox _volumeMode;
    private readonly Button _volumeCheck;
    private readonly Label _volumeResult;

    // Status tab.
    private readonly Label _statusDetail;
    private readonly Label _statusSource;
    private readonly ListView _statusList;

    private SettingsModel _model;
    private IReadOnlyList<SourceChoice> _sourceChoices = [];
    private bool _loading;
    private bool _closeWithoutAsking;
    private bool _volumeRunning;

    public SettingsForm(IAppHost host)
    {
        _host = host;
        _model = new SettingsModel(host.Config, host.Settings, host.ReadEndpoints());

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Pseudophonic settings";
        Icon = Ui.WindowIcon();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(860, 580);
        MinimumSize = new Size(560, 420);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _tabs = new TabControl { Dock = DockStyle.Fill, Margin = new Padding(8, 8, 8, 0) };
        root.Controls.Add(_tabs, 0, 0);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Padding = new Padding(6, 4, 6, 6) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _message = new Label { AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false };
        _apply = Ui.Button("&Apply", (_, _) => Apply());
        Button close = Ui.Button("Close", (_, _) => Close());
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right };
        buttons.Controls.AddRange([_apply, close]);
        footer.Controls.Add(_message, 0, 0);
        footer.Controls.Add(buttons, 1, 0);
        root.Controls.Add(footer, 0, 1);
        Controls.Add(root);
        CancelButton = close;

        // Devices tab.
        var devicesTab = new TabPage("Devices") { UseVisualStyleBackColor = true };
        var devices = new StackPanel();
        devices.Add(Ui.Text("Sound source", bold: true, baseFont: Font));
        _source = devices.Add(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420, Margin = Ui.RowMargin, AccessibleName = "Sound source" });
        _source.SelectedIndexChanged += (_, _) => Edit(() =>
        {
            if (_source.SelectedIndex >= 0 && _source.SelectedIndex < _sourceChoices.Count)
            {
                _model.SourceId = _sourceChoices[_source.SelectedIndex].Id;
            }
        });
        devices.Add(Ui.Text("Play on", bold: true, baseFont: Font));
        devices.Add(Ui.Text("Tick the devices to use. They are listed in order from left to right as you face them. Use Up and Down to change the order."));
        _gridHost = devices.AddWide(Ui.DynamicList(FlowDirection.TopDown));
        _toneError = devices.Add(Ui.Text(""));
        _toneError.Visible = false;
        devices.Add(Ui.Text("Delay makes a device play later, to cure an echo between devices. Changes take effect when you choose Apply, and the sound pauses for a moment."));
        devicesTab.Controls.Add(devices);
        _tabs.TabPages.Add(devicesTab);

        // Sound tab.
        var soundTab = new TabPage("Sound") { UseVisualStyleBackColor = true };
        var sound = new StackPanel();
        sound.Add(Ui.Text("Sound style", bold: true, baseFont: Font));
        _preset = sound.Add(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, Margin = Ui.RowMargin, AccessibleName = "Sound style" });
        foreach (string name in _model.PresetNames)
        {
            _preset.Items.Add(name);
        }

        _preset.SelectedIndexChanged += (_, _) => Edit(() =>
        {
            if (_preset.SelectedItem is string name)
            {
                _model.Preset = name;
            }
        });
        _presetDescription = sound.Add(Ui.Text(""));

        sound.Add(Ui.Text("Advanced", bold: true, baseFont: Font));
        sound.Add(Ui.Text("Changing any of these turns the style into Custom."));
        var advanced = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 6) };
        advanced.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        advanced.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _buffer = Number(10, 500, 5, 0);
        _spread = Number(0, 100, 5, 0);
        _lfe = Number(-60, 12, 1, 0);
        AddOption(advanced, "Buffer (milliseconds). Higher is safer, lower is quicker:", _buffer);
        AddOption(advanced, "Spread (percent). How far each sound reaches into neighbouring screens:", _spread);
        AddOption(advanced, "Bass channel level (decibels):", _lfe);
        _buffer.ValueChanged += (_, _) => Edit(() => _model.TargetBufferMs = (double)_buffer.Value);
        _spread.ValueChanged += (_, _) => Edit(() => _model.Spread = (double)_spread.Value / 100.0);
        _lfe.ValueChanged += (_, _) => Edit(() => _model.LfeGainDb = (double)_lfe.Value);
        sound.Add(advanced);
        _upmix = sound.Add(new CheckBox { Text = "When the source is stereo, also play on the middle screens", AutoSize = true, Margin = Ui.RowMargin, UseMnemonic = false });
        _upmix.CheckedChanged += (_, _) => Edit(() => _model.UpmixStereo = _upmix.Checked);

        sound.Add(Ui.Text("Windows volume", bold: true, baseFont: Font));
        sound.Add(Ui.Text("How the Windows volume control reaches Pseudophonic. If the volume keys do nothing, or act twice as strongly as they should, run the check."));
        _volumeMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, Margin = Ui.RowMargin, AccessibleName = "Windows volume handling" };
        foreach ((VolumeMode _, string text) in VolumeModes)
        {
            _volumeMode.Items.Add(text);
        }

        _volumeMode.SelectedIndexChanged += (_, _) => Edit(() =>
        {
            if (_volumeMode.SelectedIndex >= 0)
            {
                _model.VolumeMode = VolumeModes[_volumeMode.SelectedIndex].Mode;
            }
        });
        _volumeCheck = Ui.Button("Run &volume check...", (_, _) => RunVolumeCheck());
        sound.Add(Ui.Row(_volumeMode, _volumeCheck));
        _volumeResult = sound.Add(Ui.Text(""));
        soundTab.Controls.Add(sound);
        _tabs.TabPages.Add(soundTab);

        // Status tab.
        _statusTab = new TabPage("Status") { UseVisualStyleBackColor = true };
        var status = new StackPanel();
        _statusDetail = status.Add(Ui.Text("", bold: true, baseFont: Font));
        _statusSource = status.Add(Ui.Text(""));
        _statusList = status.AddFill(new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            HideSelection = true,
            MultiSelect = false,
            Height = 200,
            Margin = new Padding(3, 6, 3, 6),
            AccessibleName = "Status of each device",
        });
        _statusList.Columns.Add("Device", 280);
        _statusList.Columns.Add("State", 110);
        _statusList.Columns.Add("Buffered", 80, HorizontalAlignment.Right);
        _statusList.Columns.Add("Drift", 80, HorizontalAlignment.Right);
        _statusList.Columns.Add("Underruns", 80, HorizontalAlignment.Right);
        status.Add(Ui.Text("Buffered is the sound waiting to play on each device. Drift is how far that device's clock runs from the source, which Pseudophonic corrects. Underruns count gaps: a number that keeps climbing means the buffer is too small."));
        status.Add(Ui.Row(
            Ui.Button("Play &click on all", (_, _) => PlayClick()),
            Ui.Button("Save &diagnostics...", (_, _) => _host.SaveDiagnostics(this)),
            Ui.Button("&Run set-up again", (_, _) => _host.ShowWizard())));
        _statusTab.Controls.Add(status);
        _tabs.TabPages.Add(_statusTab);

        ResumeLayout(true);

        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusList.SizeChanged += (_, _) => SizeStatusColumns();
        _tabs.SelectedIndexChanged += (_, _) => RefreshStatus();
        _host.DevicesChanged += OnDevicesChanged;
        _host.StatusChanged += OnStatusChanged;
        _host.ConfigChanged += OnConfigChanged;
        LoadFromModel();
    }

    /// <summary>Closes the window and throws away edits that were not applied, without a question.</summary>
    public void CloseWithoutAsking()
    {
        _closeWithoutAsking = true;
        Close();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Ui.FitToScreen(this);
        SizeStatusColumns();
        _statusTimer.Start();
        RefreshStatus();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        BeginInvoke(SizeStatusColumns);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closeWithoutAsking && e.CloseReason == CloseReason.UserClosing && _model.IsDirty)
        {
            DialogResult answer = MessageBox.Show(
                this,
                "Apply your changes before closing?",
                "Pseudophonic",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel || (answer == DialogResult.Yes && !Apply()))
            {
                e.Cancel = true;
            }
        }

        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _statusTimer.Stop();
        _host.DevicesChanged -= OnDevicesChanged;
        _host.StatusChanged -= OnStatusChanged;
        _host.ConfigChanged -= OnConfigChanged;
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _statusTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    private static NumericUpDown Number(decimal minimum, decimal maximum, decimal step, int decimals) => new()
    {
        Minimum = minimum,
        Maximum = maximum,
        Increment = step,
        DecimalPlaces = decimals,
        Width = 80,
        TextAlign = HorizontalAlignment.Right,
        Margin = Ui.RowMargin,
    };

    private static void AddOption(TableLayoutPanel table, string caption, NumericUpDown control)
    {
        var label = new Label { Text = caption, AutoSize = true, MaximumSize = new Size(430, 0), Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 8, 6), UseMnemonic = false };
        control.AccessibleName = caption;
        table.Controls.Add(label);
        table.Controls.Add(control);
    }

    private static string PlacementText(Placement placement) => placement switch
    {
        Placement.LeftSide => "To my left",
        Placement.RightSide => "To my right",
        Placement.Behind => "Behind me",
        _ => "In front",
    };

    private static void SetValue(NumericUpDown control, double value) =>
        control.Value = Math.Clamp((decimal)Math.Round(value, control.DecimalPlaces), control.Minimum, control.Maximum);

    /// <summary>Runs a change coming from a control, unless the controls are being filled in from the model.</summary>
    private void Edit(Action change)
    {
        if (_loading)
        {
            return;
        }

        change();
        _message.Text = "";
        RefreshSoundValues();
        UpdateApply();
    }

    private void UpdateApply() => _apply.Enabled = _model.IsDirty;

    private void LoadFromModel()
    {
        _loading = true;
        try
        {
            _sourceChoices = _model.SourceChoices;
            _source.Items.Clear();
            foreach (SourceChoice choice in _sourceChoices)
            {
                _source.Items.Add(choice.Label);
            }

            int selected = _sourceChoices.ToList().FindIndex(c => DeviceClassifier.SameId(c.Id, _model.SourceId) || (c.Id == null && string.IsNullOrWhiteSpace(_model.SourceId)));
            _source.SelectedIndex = Math.Max(0, selected);
            _volumeMode.SelectedIndex = Math.Max(0, Array.FindIndex(VolumeModes, m => m.Mode == _model.VolumeMode));
        }
        finally
        {
            _loading = false;
        }

        RefreshSoundValues();
        RebuildGrid();
        UpdateApply();
    }

    /// <summary>Shows the model's preset and option values, which change together.</summary>
    private void RefreshSoundValues()
    {
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            _preset.SelectedItem = _model.Preset;
            _presetDescription.Text = _model.PresetDescription;
            SetValue(_buffer, _model.TargetBufferMs);
            SetValue(_spread, _model.Spread * 100);
            SetValue(_lfe, _model.LfeGainDb);
            _upmix.Checked = _model.UpmixStereo;
            _volumeMode.SelectedIndex = Math.Max(0, Array.FindIndex(VolumeModes, m => m.Mode == _model.VolumeMode));
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void RebuildGrid(string? focusId = null, bool focusDown = false)
    {
        var table = new TableLayoutPanel { ColumnCount = 7, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        for (int i = 0; i < table.ColumnCount; i++)
        {
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }

        foreach (string heading in new[] { "Device", "Position", "Delay (ms)", "Volume (dB)", "", "", "" })
        {
            table.Controls.Add(new Label { Text = heading, AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 2) });
        }

        Control? focus = null;
        IReadOnlyList<OutputRow> rows = _model.Rows;
        foreach (OutputRow row in rows)
        {
            LayoutItem item = row.Item;
            string id = item.Id;
            var enabled = new CheckBox
            {
                Text = row.DisplayName,
                Checked = item.Enabled,
                AutoSize = true,
                MaximumSize = new Size(230, 0),
                MinimumSize = new Size(180, 0),
                Anchor = AnchorStyles.Left,
                Margin = new Padding(3, 4, 8, 4),
                UseMnemonic = false,
            };
            var placement = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, Anchor = AnchorStyles.Left, Margin = Ui.RowMargin, AccessibleName = $"Position of {item.Name}" };
            foreach (Placement value in Enum.GetValues<Placement>())
            {
                placement.Items.Add(PlacementText(value));
            }

            placement.SelectedIndex = (int)item.Placement;
            NumericUpDown trim = Number(0, 500, 1, 0);
            trim.Anchor = AnchorStyles.Left;
            trim.AccessibleName = $"Delay for {item.Name} in milliseconds";
            SetValue(trim, item.TrimMs);
            NumericUpDown gain = Number(-60, 12, 1, 0);
            gain.Anchor = AnchorStyles.Left;
            gain.AccessibleName = $"Volume for {item.Name} in decibels";
            SetValue(gain, item.GainDb);
            Button up = Ui.SmallButton("Up", $"Move {item.Name} up, which is further left");
            Button down = Ui.SmallButton("Down", $"Move {item.Name} down, which is further right");
            Button test = Ui.SmallButton("Test", $"Play a test sound on {item.Name}");
            up.Enabled = _model.Layout.CanMoveLeft(id);
            down.Enabled = _model.Layout.CanMoveRight(id);
            test.Enabled = row.Present;

            enabled.CheckedChanged += (_, _) => Edit(() => _model.Layout.SetEnabled(id, enabled.Checked));
            placement.SelectedIndexChanged += (_, _) => Edit(() => _model.Layout.SetPlacement(id, (Placement)placement.SelectedIndex));
            trim.ValueChanged += (_, _) => Edit(() => _model.Layout.SetTrim(id, (double)trim.Value));
            gain.ValueChanged += (_, _) => Edit(() => _model.Layout.SetGain(id, (double)gain.Value));
            up.Click += (_, _) => MoveRow(id, down: false);
            down.Click += (_, _) => MoveRow(id, down: true);
            test.Click += async (_, _) => await PlayTone(id, test);

            table.Controls.AddRange([enabled, placement, trim, gain, up, down, test]);
            if (DeviceClassifier.SameId(id, focusId))
            {
                focus = focusDown ? (down.Enabled ? down : up) : (up.Enabled ? up : down);
            }
        }

        var fresh = new List<Control> { table };
        if (rows.Count == 0)
        {
            fresh.Add(Ui.Text("No speakers or monitors were found. Check they are switched on and plugged in."));
        }

        Ui.Refill(_gridHost, fresh);
        focus?.Select();
    }

    private void MoveRow(string id, bool down)
    {
        bool moved = down ? _model.Layout.MoveRight(id) : _model.Layout.MoveLeft(id);
        if (moved)
        {
            _message.Text = "";
            UpdateApply();
            BeginInvoke(() => RebuildGrid(id, down));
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

    private bool Apply()
    {
        PseudophonicConfig config = _model.BuildConfig();
        AppSettings settings = _model.BuildSettings();
        if (config.Outputs.Count(o => o.Enabled) == 0)
        {
            _message.Text = "Tick at least one device on the Devices tab.";
            return false;
        }

        // Commit raises ConfigChanged, which reloads this window from what was saved.
        if (!_host.Commit(config, settings, out string? error))
        {
            _message.Text = $"Could not save: {error}";
            return false;
        }

        _message.Text = "Applied.";
        return true;
    }

    private void PlayClick()
    {
        _message.Text = _host.Controller.PlayClick() ? "" : "The click can only play while Pseudophonic is running.";
    }

    private async void RunVolumeCheck()
    {
        if (_volumeRunning)
        {
            return;
        }

        string? source = DeviceClassifier.ResolveSource(_host.ReadEndpoints(), _model.SourceId)?.Id;
        if (source == null)
        {
            _volumeResult.Text = "VB-CABLE was not found, so there is nothing to check.";
            return;
        }

        DialogResult answer = MessageBox.Show(
            this,
            "The check takes about two seconds. It plays a quiet tone and moves the Windows volume up and down, then puts it back exactly where it was.\n\nPause any game or music first, then choose OK.",
            "Volume check",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Information);
        if (answer != DialogResult.OK)
        {
            return;
        }

        _volumeRunning = true;
        _volumeCheck.Enabled = false;
        _volumeResult.Text = "Checking...";
        try
        {
            VolumeCalibrationResult result = await Task.Run(() => _host.Tools.RunVolumeCheck(source));
            _host.Log.Info($"Volume check: {result.Summary}");
            if (IsDisposed)
            {
                return;
            }

            _model.VolumeMode = result.Recommended;
            RefreshSoundValues();
            UpdateApply();
            _volumeResult.Text = result.Conclusive
                ? "Done. Choose Apply to use the result."
                : "The check could not tell for certain. The best guess has been selected. Choose Apply to use it.";
        }
        catch (Exception ex) when (ex is AudioDeviceException or InvalidOperationException or ArgumentException)
        {
            _host.Log.Warn($"Volume check failed: {ex.Message}");
            if (!IsDisposed)
            {
                _volumeResult.Text = $"The check could not run: {ex.Message}";
            }
        }
        finally
        {
            _volumeRunning = false;
            if (!IsDisposed)
            {
                _volumeCheck.Enabled = true;
            }
        }
    }

    private void SizeStatusColumns()
    {
        if (IsDisposed || _statusList.Columns.Count < 5)
        {
            return;
        }

        float scale = DeviceDpi / 96f;
        int fixedWidth = 0;
        int[] widths = [110, 80, 80, 80];
        for (int i = 0; i < widths.Length; i++)
        {
            _statusList.Columns[i + 1].Width = (int)(widths[i] * scale);
            fixedWidth += _statusList.Columns[i + 1].Width;
        }

        _statusList.Columns[0].Width = Math.Max((int)(160 * scale), _statusList.ClientSize.Width - fixedWidth - SystemInformation.VerticalScrollBarWidth);
    }

    private void RefreshStatus()
    {
        if (IsDisposed || !Visible || _tabs.SelectedTab != _statusTab)
        {
            return;
        }

        AppStatus status = _host.Controller.Status;
        SessionDiagnostics? diagnostics = _host.Controller.GetDiagnostics();
        SetText(_statusDetail, status.Detail);
        SetText(_statusSource, StatusFormatter.SourceLine(diagnostics, status));

        IReadOnlyList<StatusRow> rows = StatusFormatter.Rows(diagnostics, status);
        bool sameRows = rows.Count == _statusList.Items.Count
            && rows.Select(r => r.Id).SequenceEqual(_statusList.Items.Cast<ListViewItem>().Select(i => i.Tag as string));
        if (!sameRows)
        {
            _statusList.BeginUpdate();
            _statusList.Items.Clear();
            foreach (StatusRow row in rows)
            {
                _statusList.Items.Add(new ListViewItem([row.Name, row.State, row.Buffered, row.Drift, row.Underruns]) { Tag = row.Id });
            }

            _statusList.EndUpdate();
            return;
        }

        // Update in place, touching only cells that changed, so the list does not flicker.
        for (int i = 0; i < rows.Count; i++)
        {
            string[] cells = [rows[i].Name, rows[i].State, rows[i].Buffered, rows[i].Drift, rows[i].Underruns];
            ListViewItem item = _statusList.Items[i];
            for (int c = 0; c < cells.Length; c++)
            {
                if (item.SubItems[c].Text != cells[c])
                {
                    item.SubItems[c].Text = cells[c];
                }
            }
        }
    }

    private static void SetText(Label label, string text)
    {
        if (label.Text != text)
        {
            label.Text = text;
        }
    }

    private void OnDevicesChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
        {
            return;
        }

        string before = string.Join("|", _model.Rows.Select(r => $"{r.Item.Id}:{r.Present}")) + "#" + string.Join("|", _model.SourceChoices.Select(c => c.Label));
        _model.UpdateDevices(_host.ReadEndpoints());
        string after = string.Join("|", _model.Rows.Select(r => $"{r.Item.Id}:{r.Present}")) + "#" + string.Join("|", _model.SourceChoices.Select(c => c.Label));
        if (before != after)
        {
            LoadFromModel();
        }
    }

    private void OnStatusChanged(object? sender, EventArgs e) => RefreshStatus();

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
        {
            return;
        }

        // The saved settings changed, from this window's Apply or from the tray menu. Start again from them.
        _model = new SettingsModel(_host.Config, _host.Settings, _host.ReadEndpoints());
        LoadFromModel();
    }
}

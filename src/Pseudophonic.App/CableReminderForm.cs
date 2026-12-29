namespace Pseudophonic.App;

/// <summary>
/// A short message for the moment Pseudophonic is switched off or closed while Windows still plays into
/// VB-CABLE. It offers the Windows sound settings and a way never to be shown again.
/// </summary>
internal sealed class CableReminderForm : Form
{
    private readonly CheckBox _hide;
    private readonly Label _error;

    public CableReminderForm()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Pseudophonic";
        Icon = Ui.WindowIcon();
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        // There may be no other Pseudophonic window, so make sure this one is not left behind others.
        TopMost = true;

        var root = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(12, 12, 12, 8),
        };
        Label message = Ui.Text(CableReminder.Text);
        message.MaximumSize = new Size(420, 0);
        root.Controls.Add(message);

        Button open = Ui.Button("&Open Windows sound settings", (_, _) => OpenSoundPanel());
        root.Controls.Add(open);
        _error = Ui.Text("");
        _error.MaximumSize = new Size(420, 0);
        _error.Visible = false;
        root.Controls.Add(_error);

        _hide = new CheckBox { Text = "&Do not show this again", AutoSize = true, Margin = new Padding(3, 10, 3, 6) };
        root.Controls.Add(_hide);

        Button ok = Ui.Button("OK", (_, _) => Close());
        ok.Anchor = AnchorStyles.Right;
        root.Controls.Add(ok);
        Controls.Add(root);
        AcceptButton = ok;
        CancelButton = ok;
        ResumeLayout(true);
    }

    public bool DoNotShowAgain => _hide.Checked;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Ui.FitToScreen(this);
    }

    private void OpenSoundPanel()
    {
        bool opened = Ui.OpenSoundControlPanel();
        _error.Visible = !opened;
        _error.Text = opened ? "" : "That did not open. Press the Windows key, type \"Change system sounds\" and press Enter, then choose the Playback tab.";
    }
}

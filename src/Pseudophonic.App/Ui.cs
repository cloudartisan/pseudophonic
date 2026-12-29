using System.Diagnostics;

namespace Pseudophonic.App;

/// <summary>
/// Small helpers shared by the windows.
/// <para>
/// Sizes throughout the UI are written in 96 DPI pixels. Each form sets AutoScaleMode.Dpi, so Windows
/// Forms scales everything built in the constructor. Controls created later (device lists) are built at
/// 96 DPI in a fresh panel and passed through <see cref="ScaleForDevice"/> before they are shown.
/// </para>
/// </summary>
internal static class Ui
{
    public static readonly Padding RowMargin = new(3, 4, 3, 4);

    public static Label Text(string text, bool bold = false, Font? baseFont = null)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            Margin = new Padding(3, 4, 3, 6),
            UseMnemonic = false,
        };
        if (bold)
        {
            label.Font = new Font(baseFont ?? Control.DefaultFont, FontStyle.Bold);
        }

        return label;
    }

    public static Button Button(string text, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowOnly,
            MinimumSize = new Size(92, 30),
            Padding = new Padding(8, 2, 8, 2),
            Margin = RowMargin,
            UseVisualStyleBackColor = true,
        };
        button.Click += onClick;
        return button;
    }

    /// <summary>A compact button for use inside lists, where several sit side by side on every line.</summary>
    public static Button SmallButton(string text, string accessibleName, int minimumWidth = 56) => new()
    {
        Text = text,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowOnly,
        MinimumSize = new Size(minimumWidth, 27),
        Anchor = AnchorStyles.Left,
        Margin = new Padding(2, 3, 2, 3),
        AccessibleName = accessibleName,
        UseVisualStyleBackColor = true,
    };

    /// <summary>A row of controls that wraps onto further lines when the window is narrow.</summary>
    public static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 2, 0, 2),
        };
        row.Controls.AddRange(controls);
        return row;
    }

    /// <summary>A panel whose contents are replaced as devices come and go. See <see cref="Refill"/>.</summary>
    public static FlowLayoutPanel DynamicList(FlowDirection direction) => new()
    {
        FlowDirection = direction,
        WrapContents = direction == FlowDirection.LeftToRight,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Margin = new Padding(3),
    };

    /// <summary>
    /// Replaces the contents of a <see cref="DynamicList"/> with freshly built controls. The new controls
    /// must have been built at 96 DPI. They are scaled here for the screen the window is on.
    /// </summary>
    public static void Refill(FlowLayoutPanel host, IEnumerable<Control> fresh)
    {
        host.SuspendLayout();
        foreach (Control old in host.Controls.Cast<Control>().ToArray())
        {
            host.Controls.Remove(old);
            old.Dispose();
        }

        foreach (Control control in fresh)
        {
            ScaleForDevice(control, host);
            host.Controls.Add(control);
        }

        host.ResumeLayout(true);
        (host.Parent as StackPanel)?.Reflow();
    }

    /// <summary>Scales a freshly built, not yet shown, control tree from 96 DPI to the DPI of <paramref name="reference"/>.</summary>
    public static void ScaleForDevice(Control fresh, Control reference)
    {
        float factor = reference.DeviceDpi / 96f;
        if (Math.Abs(factor - 1f) > 0.01f)
        {
            fresh.Scale(new SizeF(factor, factor));
        }
    }

    /// <summary>Keeps a window within the screen it opens on, which matters at 200% scaling on small screens.</summary>
    public static void FitToScreen(Form form)
    {
        Rectangle area = Screen.FromControl(form).WorkingArea;
        var size = new Size(Math.Min(form.Width, area.Width), Math.Min(form.Height, area.Height));
        if (size != form.Size)
        {
            form.MinimumSize = new Size(Math.Min(form.MinimumSize.Width, size.Width), Math.Min(form.MinimumSize.Height, size.Height));
            form.Size = size;
        }

        form.Location = new Point(
            Math.Max(area.Left, Math.Min(form.Left, area.Right - form.Width)),
            Math.Max(area.Top, Math.Min(form.Top, area.Bottom - form.Height)));
    }

    /// <summary>Opens a web page or a Windows settings page. Failure is reported to the caller, never shown here.</summary>
    public static bool TryStart(string fileName, string arguments = "")
    {
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo(fileName, arguments) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Opens the classic Sound control panel on its Playback tab.</summary>
    public static bool OpenSoundControlPanel() =>
        TryStart("rundll32.exe", "shell32.dll,Control_RunDLL mmsys.cpl,,0") || TryStart("control.exe", "mmsys.cpl sounds");

    public static Icon TrayIcon(IconState state, Size size) =>
        new(new MemoryStream(IconArt.BuildIco(state, IconArt.TraySizes)), size);

    public static Icon WindowIcon() =>
        new(new MemoryStream(IconArt.BuildIco(IconState.Running, IconArt.TraySizes)), SystemInformation.IconSize);
}

/// <summary>
/// A page of content stacked top to bottom, scrolling vertically when it does not fit. Labels and rows
/// are given the page width as their maximum, so that they wrap instead of running off the edge, and
/// controls added with <see cref="AddFill"/> are stretched to the full width.
/// </summary>
internal sealed class StackPanel : FlowLayoutPanel
{
    private readonly HashSet<Control> _fill = [];
    private readonly HashSet<Control> _wide = [];
    private int _appliedWidth = -1;

    public StackPanel()
    {
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        AutoScroll = true;
        Dock = DockStyle.Fill;
        Padding = new Padding(12, 8, 12, 8);
    }

    public T Add<T>(T control)
        where T : Control
    {
        Controls.Add(control);
        _appliedWidth = -1;
        return control;
    }

    /// <summary>Adds a control that should always be as wide as the page.</summary>
    public T AddFill<T>(T control)
        where T : Control
    {
        _fill.Add(control);
        return Add(control);
    }

    /// <summary>
    /// Adds a control that may be wider than the page, such as a table with many columns. The page
    /// scrolls sideways to reach the rest of it when the window is narrow.
    /// </summary>
    public T AddWide<T>(T control)
        where T : Control
    {
        _wide.Add(control);
        return Add(control);
    }

    protected override void OnControlRemoved(ControlEventArgs e)
    {
        if (e.Control != null)
        {
            _fill.Remove(e.Control);
            _wide.Remove(e.Control);
        }

        base.OnControlRemoved(e);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        ApplyWidths();
        base.OnLayout(levent);
    }

    /// <summary>Call after changing the contents of a nested panel, so that the new controls are told the page width.</summary>
    public void Reflow()
    {
        _appliedWidth = -1;
        PerformLayout();
    }

    private static void Constrain(Control control, int width)
    {
        control.MaximumSize = new Size(width, 0);

        // A nested top-to-bottom list passes the limit on, so that its own labels and tick boxes wrap too.
        if (control is FlowLayoutPanel { FlowDirection: FlowDirection.TopDown } list)
        {
            foreach (Control child in list.Controls)
            {
                if (child is Label or CheckBox or RadioButton or FlowLayoutPanel)
                {
                    Constrain(child, Math.Max(50, width - list.Padding.Horizontal - child.Margin.Horizontal));
                }
            }
        }
    }

    private void ApplyWidths()
    {
        // Always leave room for the vertical scroll bar, so that its arrival never forces a horizontal one.
        int available = Width - Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 2;
        if (available < 50 || available == _appliedWidth)
        {
            return;
        }

        _appliedWidth = available;
        foreach (Control child in Controls)
        {
            int width = Math.Max(50, available - child.Margin.Horizontal);
            if (_fill.Contains(child))
            {
                child.Width = width;
            }
            else if (!_wide.Contains(child) && child is Label or Panel or CheckBox or RadioButton or GroupBox)
            {
                Constrain(child, width);
            }
        }
    }
}

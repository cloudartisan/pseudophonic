using System.Drawing.Drawing2D;
using System.Globalization;
using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>A simple picture, seen from above, of the listener and where each device sits around them.</summary>
internal sealed class LayoutDiagram : Control
{
    private IReadOnlyList<(string Label, double AzimuthDegrees)> _devices = [];

    public LayoutDiagram()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Size = new Size(400, 190);
        TabStop = false;
        AccessibleRole = AccessibleRole.Graphic;
        AccessibleName = "Diagram of device positions";
    }

    /// <summary>Shows the enabled outputs, numbered in left-to-right order.</summary>
    public void SetOutputs(IReadOnlyList<OutputConfig> outputs)
    {
        var devices = new List<(string, double)>();
        var words = new List<string>();
        int number = 0;
        foreach (OutputConfig output in outputs)
        {
            number++;
            if (!output.Enabled)
            {
                continue;
            }

            devices.Add((number.ToString(CultureInfo.CurrentCulture), output.AzimuthDegrees));
            words.Add($"{number}: {Describe(output.AzimuthDegrees)}");
        }

        _devices = devices;
        AccessibleDescription = words.Count == 0 ? "No devices." : string.Join(". ", words) + ".";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        float scale = DeviceDpi / 96f;
        float box = 26 * scale;
        float margin = (box / 2) + (4 * scale);
        float centreX = ClientSize.Width / 2f;
        float centreY = ClientSize.Height / 2f;
        float radiusX = Math.Max(10, Math.Min((ClientSize.Width / 2f) - margin, ClientSize.Height * 1.2f));
        float radiusY = Math.Max(10, (ClientSize.Height / 2f) - margin);

        using var outline = new Pen(SystemColors.GrayText, Math.Max(1, scale)) { DashStyle = DashStyle.Dot };
        g.DrawEllipse(outline, centreX - radiusX, centreY - radiusY, radiusX * 2, radiusY * 2);

        using var textBrush = new SolidBrush(ForeColor);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        // The listener, with a small mark showing which way they face (up the picture).
        float head = 9 * scale;
        using (var headBrush = new SolidBrush(SystemColors.GrayText))
        {
            g.FillEllipse(headBrush, centreX - head, centreY - head, head * 2, head * 2);
            PointF[] nose =
            [
                new(centreX, centreY - head - (6 * scale)),
                new(centreX - (4 * scale), centreY - head + scale),
                new(centreX + (4 * scale), centreY - head + scale),
            ];
            g.FillPolygon(headBrush, nose);
        }

        g.DrawString("You", Font, textBrush, new RectangleF(centreX - (40 * scale), centreY + head, 80 * scale, Font.Height + (2 * scale)), format);

        using var deviceBrush = new SolidBrush(SystemColors.Highlight);
        using var deviceText = new SolidBrush(SystemColors.HighlightText);
        foreach ((string label, double azimuth) in _devices)
        {
            double radians = azimuth * Math.PI / 180;
            float x = centreX + (float)(radiusX * Math.Sin(radians));
            float y = centreY - (float)(radiusY * Math.Cos(radians));
            var rectangle = new RectangleF(x - (box / 2), y - (box / 2), box, box);
            g.FillRectangle(deviceBrush, rectangle);
            g.DrawString(label, Font, deviceText, rectangle, format);
        }
    }

    private static string Describe(double azimuth)
    {
        Placement placement = LayoutEditor.PlacementOf(azimuth);
        return placement switch
        {
            Placement.LeftSide => "to your left",
            Placement.RightSide => "to your right",
            Placement.Behind => "behind you",
            _ => Math.Abs(azimuth) < 5 ? "straight ahead" : azimuth < 0 ? "in front, to the left" : "in front, to the right",
        };
    }
}

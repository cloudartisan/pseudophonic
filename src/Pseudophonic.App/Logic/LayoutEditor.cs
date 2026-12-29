using Pseudophonic.Core;

namespace Pseudophonic.App;

/// <summary>Where a device sits, in words a person would use.</summary>
public enum Placement
{
    /// <summary>In the row of screens in front of the listener.</summary>
    Front,
    LeftSide,
    RightSide,
    Behind,
}

/// <summary>One device in the arrangement.</summary>
public sealed record LayoutItem
{
    public required string Id { get; init; }

    public string Name { get; init; } = "";

    public Placement Placement { get; init; } = Placement.Front;

    public double TrimMs { get; init; }

    public double GainDb { get; init; }

    public bool Enabled { get; init; } = true;
}

/// <summary>
/// The arrangement of output devices as the user edits it: an order from left to right and, for each
/// device, whether it is in front, to one side or behind. Angles are worked out from that, so nobody
/// has to type degrees.
/// </summary>
public sealed class LayoutEditor
{
    /// <summary>Angle given to a single device at the side.</summary>
    public const double SideDegrees = 90;

    /// <summary>Speaker width given to side and rear devices.</summary>
    public const double SurroundWidthDegrees = 20;

    private readonly List<LayoutItem> _items = [];

    public LayoutEditor()
    {
    }

    public LayoutEditor(IEnumerable<LayoutItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (LayoutItem item in items)
        {
            Add(item);
        }
    }

    /// <summary>The devices in left-to-right order.</summary>
    public IReadOnlyList<LayoutItem> Items => _items;

    /// <summary>Builds an editor from saved outputs, working each device's placement back from its angle.</summary>
    public static LayoutEditor FromOutputs(IEnumerable<OutputConfig> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        var editor = new LayoutEditor();
        foreach (OutputConfig output in outputs)
        {
            editor.Add(new LayoutItem
            {
                Id = output.Id,
                Name = output.Name,
                Placement = PlacementOf(output.AzimuthDegrees),
                TrimMs = output.TrimMs,
                GainDb = output.GainDb,
                Enabled = output.Enabled,
            });
        }

        return editor;
    }

    /// <summary>The placement an angle falls in. Up to 60 degrees either way counts as in front.</summary>
    public static Placement PlacementOf(double azimuthDegrees)
    {
        double azimuth = MixMatrixBuilder.WrapDegrees(azimuthDegrees);
        double size = Math.Abs(azimuth);
        if (size <= MixMatrixBuilder.FrontLimitDegrees)
        {
            return Placement.Front;
        }

        if (size > 120)
        {
            return Placement.Behind;
        }

        return azimuth < 0 ? Placement.LeftSide : Placement.RightSide;
    }

    public int IndexOf(string id) => _items.FindIndex(i => DeviceClassifier.SameId(i.Id, id));

    public LayoutItem? Find(string id)
    {
        int index = IndexOf(id);
        return index < 0 ? null : _items[index];
    }

    /// <summary>Adds a device at the right-hand end. Ignored if it is already present.</summary>
    public bool Add(LayoutItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Id) || IndexOf(item.Id) >= 0)
        {
            return false;
        }

        _items.Add(item);
        return true;
    }

    public bool Remove(string id)
    {
        int index = IndexOf(id);
        if (index < 0)
        {
            return false;
        }

        _items.RemoveAt(index);
        return true;
    }

    /// <summary>Swaps the device with its left-hand neighbour. Returns false if it is already leftmost.</summary>
    public bool MoveLeft(string id) => Move(id, -1);

    /// <summary>Swaps the device with its right-hand neighbour. Returns false if it is already rightmost.</summary>
    public bool MoveRight(string id) => Move(id, 1);

    public bool CanMoveLeft(string id) => IndexOf(id) > 0;

    public bool CanMoveRight(string id)
    {
        int index = IndexOf(id);
        return index >= 0 && index < _items.Count - 1;
    }

    /// <summary>Moves the device to a position, shifting the others along, as a drag would.</summary>
    public bool MoveTo(string id, int newIndex)
    {
        int index = IndexOf(id);
        if (index < 0 || _items.Count == 0)
        {
            return false;
        }

        newIndex = Math.Clamp(newIndex, 0, _items.Count - 1);
        if (newIndex == index)
        {
            return false;
        }

        LayoutItem item = _items[index];
        _items.RemoveAt(index);
        _items.Insert(newIndex, item);
        return true;
    }

    /// <summary>Replaces a device's details. Returns false if nothing changed or the device is unknown.</summary>
    public bool Update(string id, Func<LayoutItem, LayoutItem> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        int index = IndexOf(id);
        if (index < 0)
        {
            return false;
        }

        LayoutItem updated = change(_items[index]) with { Id = _items[index].Id };
        if (updated == _items[index])
        {
            return false;
        }

        _items[index] = updated;
        return true;
    }

    public bool SetPlacement(string id, Placement placement) => Update(id, i => i with { Placement = placement });

    public bool SetTrim(string id, double trimMs) => Update(id, i => i with { TrimMs = Math.Clamp(trimMs, 0, 500) });

    public bool SetGain(string id, double gainDb) => Update(id, i => i with { GainDb = Math.Clamp(gainDb, -60, 12) });

    public bool SetEnabled(string id, bool enabled) => Update(id, i => i with { Enabled = enabled });

    /// <summary>
    /// Keeps only the given devices, in their existing order, and adds any new ones at the right-hand end.
    /// Used when the ticked devices change in the wizard.
    /// </summary>
    public void SetDevices(IEnumerable<(string Id, string Name)> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        List<(string Id, string Name)> wanted = [.. devices];
        _items.RemoveAll(i => !wanted.Any(w => DeviceClassifier.SameId(w.Id, i.Id)));
        foreach ((string id, string name) in wanted)
        {
            int index = IndexOf(id);
            if (index < 0)
            {
                Add(new LayoutItem { Id = id, Name = name });
            }
            else if (!string.IsNullOrWhiteSpace(name))
            {
                _items[index] = _items[index] with { Name = name };
            }
        }
    }

    /// <summary>
    /// The outputs to save, in left-to-right order, with an angle and width for each.
    /// <para>
    /// Front devices share the front arc evenly (see <see cref="OutputLayout"/>). A side device sits at 90
    /// degrees, and several on one side fan out between 75 and 105 degrees. Rear devices fan out behind
    /// the listener between 150 degrees left and 150 degrees right. Anything beyond 60 degrees is fed the
    /// surround channels by the engine.
    /// </para>
    /// </summary>
    public IReadOnlyList<OutputConfig> ToOutputs()
    {
        var angles = new Dictionary<string, (double Azimuth, double Width)>(StringComparer.OrdinalIgnoreCase);
        List<LayoutItem> active = [.. _items.Where(i => i.Enabled)];

        List<LayoutItem> front = [.. active.Where(i => i.Placement == Placement.Front)];
        IReadOnlyList<(double AzimuthDegrees, double WidthDegrees)> frontPlaces = OutputLayout.Arrange(front.Count);
        for (int i = 0; i < front.Count; i++)
        {
            angles[front[i].Id] = frontPlaces[i];
        }

        // The order runs clockwise round the listener: on the left side the first device is the one
        // furthest back, and on the right side the last device is the one furthest back.
        List<LayoutItem> left = [.. active.Where(i => i.Placement == Placement.LeftSide)];
        for (int i = 0; i < left.Count; i++)
        {
            angles[left[i].Id] = (-Fan(left.Count - 1 - i, left.Count, 75, 105), SurroundWidthDegrees);
        }

        List<LayoutItem> right = [.. active.Where(i => i.Placement == Placement.RightSide)];
        for (int i = 0; i < right.Count; i++)
        {
            angles[right[i].Id] = (Fan(i, right.Count, 75, 105), SurroundWidthDegrees);
        }

        List<LayoutItem> behind = [.. active.Where(i => i.Placement == Placement.Behind)];
        for (int i = 0; i < behind.Count; i++)
        {
            // 210 degrees is the same direction as 150 degrees to the left.
            double angle = Fan(behind.Count - 1 - i, behind.Count, 150, 210);
            angles[behind[i].Id] = (Math.Round(MixMatrixBuilder.WrapDegrees(angle), 3), SurroundWidthDegrees);
        }

        var result = new List<OutputConfig>(_items.Count);
        foreach (LayoutItem item in _items)
        {
            (double azimuth, double width) = angles.TryGetValue(item.Id, out (double Azimuth, double Width) place)
                ? place
                : (RestingAzimuth(item.Placement), SurroundWidthDegrees);
            result.Add(new OutputConfig
            {
                Id = item.Id,
                Name = item.Name,
                AzimuthDegrees = azimuth,
                WidthDegrees = width,
                TrimMs = item.TrimMs,
                GainDb = item.GainDb,
                Enabled = item.Enabled,
            });
        }

        return result;
    }

    /// <summary>Angle kept for a disabled device, so that its placement is remembered.</summary>
    private static double RestingAzimuth(Placement placement) => placement switch
    {
        Placement.LeftSide => -SideDegrees,
        Placement.RightSide => SideDegrees,
        Placement.Behind => 180,
        _ => 0,
    };

    /// <summary>Position <paramref name="index"/> of <paramref name="count"/> spread evenly from <paramref name="from"/> to <paramref name="to"/>; one item sits in the middle.</summary>
    private static double Fan(int index, int count, double from, double to)
    {
        double t = count <= 1 ? 0.5 : index / (double)(count - 1);
        return Math.Round(from + ((to - from) * t), 3);
    }

    private bool Move(string id, int direction)
    {
        int index = IndexOf(id);
        int target = index + direction;
        if (index < 0 || target < 0 || target >= _items.Count)
        {
            return false;
        }

        (_items[index], _items[target]) = (_items[target], _items[index]);
        return true;
    }
}

using Pseudophonic.Core;

namespace Pseudophonic.App.Tests;

public class LayoutEditorTests
{
    private static LayoutEditor Three() => new(
    [
        new LayoutItem { Id = "a", Name = "A" },
        new LayoutItem { Id = "b", Name = "B" },
        new LayoutItem { Id = "c", Name = "C" },
    ]);

    [Fact]
    public void ThreeFrontDevicesSpreadLeftToRight()
    {
        IReadOnlyList<OutputConfig> outputs = Three().ToOutputs();
        Assert.Equal(["a", "b", "c"], outputs.Select(o => o.Id));
        Assert.Equal([-30.0, 0.0, 30.0], outputs.Select(o => o.AzimuthDegrees));
        Assert.All(outputs, o => Assert.True(o.WidthDegrees > 0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(8)]
    public void AnyNumberOfFrontDevicesStaysWithinTheFrontArcInOrder(int count)
    {
        var editor = new LayoutEditor(Enumerable.Range(0, count).Select(i => new LayoutItem { Id = $"d{i}" }));
        double[] angles = [.. editor.ToOutputs().Select(o => o.AzimuthDegrees)];
        Assert.Equal(count, angles.Length);
        Assert.All(angles, a => Assert.InRange(a, -MixMatrixBuilder.FrontLimitDegrees, MixMatrixBuilder.FrontLimitDegrees));
        Assert.Equal(angles.OrderBy(a => a), angles);
        Assert.Equal(0, angles.Sum(), 6);
    }

    [Fact]
    public void MovingSwapsNeighbours()
    {
        LayoutEditor editor = Three();
        Assert.True(editor.MoveRight("a"));
        Assert.Equal(["b", "a", "c"], editor.Items.Select(i => i.Id));
        Assert.True(editor.MoveLeft("c"));
        Assert.Equal(["b", "c", "a"], editor.Items.Select(i => i.Id));
        Assert.False(editor.MoveLeft("b"));
        Assert.False(editor.MoveRight("a"));
        Assert.False(editor.MoveLeft("missing"));
        Assert.False(editor.CanMoveLeft("b"));
        Assert.True(editor.CanMoveRight("b"));
    }

    [Fact]
    public void MoveToShiftsTheOthersAlong()
    {
        LayoutEditor editor = Three();
        Assert.True(editor.MoveTo("a", 2));
        Assert.Equal(["b", "c", "a"], editor.Items.Select(i => i.Id));
        Assert.True(editor.MoveTo("a", -5));
        Assert.Equal(["a", "b", "c"], editor.Items.Select(i => i.Id));
        Assert.False(editor.MoveTo("a", 0));
    }

    [Fact]
    public void SideAndRearDevicesGoBeyondTheFrontArc()
    {
        LayoutEditor editor = Three();
        editor.Add(new LayoutItem { Id = "l", Placement = Placement.LeftSide });
        editor.Add(new LayoutItem { Id = "r", Placement = Placement.RightSide });
        editor.Add(new LayoutItem { Id = "back", Placement = Placement.Behind });
        Dictionary<string, double> angles = editor.ToOutputs().ToDictionary(o => o.Id, o => o.AzimuthDegrees);

        // The front row is unaffected by the extra devices.
        Assert.Equal(-30, angles["a"]);
        Assert.Equal(30, angles["c"]);
        Assert.Equal(-90, angles["l"]);
        Assert.Equal(90, angles["r"]);
        Assert.Equal(180, Math.Abs(angles["back"]));
        Assert.All(new[] { "l", "r", "back" }, id => Assert.True(Math.Abs(angles[id]) > MixMatrixBuilder.FrontLimitDegrees));
    }

    [Fact]
    public void TwoRearDevicesSitBehindLeftAndBehindRight()
    {
        var editor = new LayoutEditor(
        [
            new LayoutItem { Id = "bl", Placement = Placement.Behind },
            new LayoutItem { Id = "br", Placement = Placement.Behind },
        ]);
        IReadOnlyList<OutputConfig> outputs = editor.ToOutputs();
        Assert.Equal(-150, outputs[0].AzimuthDegrees);
        Assert.Equal(150, outputs[1].AzimuthDegrees);
    }

    [Fact]
    public void DisabledDevicesTakeNoRoomButKeepTheirSettings()
    {
        LayoutEditor editor = Three();
        editor.SetEnabled("b", false);
        editor.SetTrim("b", 12);
        IReadOnlyList<OutputConfig> outputs = editor.ToOutputs();
        Assert.Equal([-15.0, 15.0], outputs.Where(o => o.Enabled).Select(o => o.AzimuthDegrees));
        OutputConfig disabled = outputs.Single(o => !o.Enabled);
        Assert.Equal("b", disabled.Id);
        Assert.Equal(12, disabled.TrimMs);
    }

    [Fact]
    public void TrimAndGainAreClamped()
    {
        LayoutEditor editor = Three();
        editor.SetTrim("a", -5);
        editor.SetGain("a", 99);
        Assert.Equal(0, editor.Find("a")!.TrimMs);
        Assert.Equal(12, editor.Find("a")!.GainDb);
        Assert.False(editor.SetTrim("a", 0));
    }

    [Fact]
    public void SavedOutputsRoundTripThroughTheEditor()
    {
        LayoutEditor editor = Three();
        editor.Add(new LayoutItem { Id = "l1", Placement = Placement.LeftSide, TrimMs = 5 });
        editor.Add(new LayoutItem { Id = "l2", Placement = Placement.LeftSide });
        editor.Add(new LayoutItem { Id = "r", Placement = Placement.RightSide, GainDb = -3 });
        editor.Add(new LayoutItem { Id = "b1", Placement = Placement.Behind });
        editor.Add(new LayoutItem { Id = "b2", Placement = Placement.Behind });
        editor.Add(new LayoutItem { Id = "off", Placement = Placement.Behind, Enabled = false });
        IReadOnlyList<OutputConfig> first = editor.ToOutputs();

        LayoutEditor reloaded = LayoutEditor.FromOutputs(first);
        Assert.Equal(editor.Items, reloaded.Items);
        Assert.Equal(first, reloaded.ToOutputs());
    }

    [Theory]
    [InlineData(0, Placement.Front)]
    [InlineData(-60, Placement.Front)]
    [InlineData(61, Placement.RightSide)]
    [InlineData(-90, Placement.LeftSide)]
    [InlineData(150, Placement.Behind)]
    [InlineData(-180, Placement.Behind)]
    [InlineData(270, Placement.LeftSide)]
    public void PlacementIsWorkedOutFromTheAngle(double azimuth, Placement expected)
    {
        Assert.Equal(expected, LayoutEditor.PlacementOf(azimuth));
    }

    [Fact]
    public void SetDevicesKeepsOrderAndSettingsOfSurvivors()
    {
        LayoutEditor editor = Three();
        editor.MoveRight("a");
        editor.SetTrim("c", 7);
        editor.SetDevices([("c", "C2"), ("d", "D"), ("a", "")]);
        Assert.Equal(["a", "c", "d"], editor.Items.Select(i => i.Id));
        Assert.Equal(7, editor.Find("c")!.TrimMs);
        Assert.Equal("C2", editor.Find("c")!.Name);
        Assert.Equal("A", editor.Find("a")!.Name);
    }

    [Fact]
    public void DuplicateAndEmptyIdsAreRejected()
    {
        LayoutEditor editor = Three();
        Assert.False(editor.Add(new LayoutItem { Id = "A" }));
        Assert.False(editor.Add(new LayoutItem { Id = " " }));
        Assert.Equal(3, editor.Items.Count);
    }
}

using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App.Tests;

public class ClickQueueTests
{
    private readonly FakeCatalogue _catalogue = new() { Endpoints = Devices.ThreeMonitorRig() };
    private readonly FakeSessionFactory _factory = new();
    private readonly FakeClock _clock = new();

    private (SessionController Controller, ClickQueue Queue) Create()
    {
        var controller = new SessionController(_catalogue, _factory, null, _clock.Read);
        return (controller, new ClickQueue(() => controller.Status, controller.PlayClick, _clock.Read));
    }

    [Fact]
    public void PlaysAtOnceWhenTheSoundIsReady()
    {
        (SessionController controller, ClickQueue queue) = Create();
        using SessionController owned = controller;
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll();
        Assert.Equal(ClickStep.Played, queue.Request());
        Assert.False(queue.IsWaiting);
        Assert.Equal(1, _factory.Last.Clicks);
        Assert.Equal(ClickStep.Idle, queue.Poll());
    }

    [Fact]
    public void AClickAskedForDuringARestartPlaysOnceTheSessionIsRunning()
    {
        (SessionController controller, ClickQueue queue) = Create();
        using SessionController owned = controller;
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        _factory.Last.RunAll();

        // The user moves a delay slider, which restarts the session, and presses Play straight away.
        ApplyTrim(controller, 12);
        Assert.Equal(2, _factory.Created.Count);
        Assert.Equal(AppStateKind.Starting, controller.Status.Kind);
        Assert.Equal(ClickStep.Waiting, queue.Request());
        Assert.Equal(ClickStep.Waiting, queue.Request());
        Assert.Equal(ClickStep.Waiting, queue.Poll());
        Assert.Equal(0, _factory.Last.Clicks);

        // The session comes up, but one output has not started yet.
        _factory.Last.Raise(SessionState.Running);
        _factory.Last.RaiseOutput("{m1}", OutputState.Running);
        _factory.Last.RaiseOutput("{m2}", OutputState.Running);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ClickStep.Waiting, queue.Poll());

        // Everything is up. The click waits a moment for the outputs to settle, then plays once.
        _factory.Last.RaiseOutput("{m3}", OutputState.Running);
        Assert.Equal(ClickStep.Waiting, queue.Poll());
        _clock.Advance(ClickQueue.Settle);
        Assert.Equal(ClickStep.Played, queue.Poll());
        Assert.Equal(1, _factory.Last.Clicks);
        Assert.Equal(ClickStep.Idle, queue.Poll());
    }

    [Fact]
    public void AMissingOutputDoesNotHoldTheClickBack()
    {
        (SessionController controller, ClickQueue queue) = Create();
        using SessionController owned = controller;
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(ClickStep.Waiting, queue.Request());
        _factory.Last.RunAll();
        _factory.Last.RaiseOutput("{m2}", OutputState.WaitingForDevice);
        Assert.Equal(AppStateKind.Degraded, controller.Status.Kind);
        Assert.Equal(ClickStep.Waiting, queue.Poll());
        _clock.Advance(ClickQueue.Settle);
        Assert.Equal(ClickStep.Played, queue.Poll());
    }

    [Fact]
    public void GivesUpWhenTheSoundNeverStarts()
    {
        (SessionController controller, ClickQueue queue) = Create();
        using SessionController owned = controller;
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(ClickStep.Waiting, queue.Request());
        _clock.Advance(ClickQueue.DefaultTimeout - TimeSpan.FromSeconds(1));
        Assert.Equal(ClickStep.Waiting, queue.Poll());
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ClickStep.TimedOut, queue.Poll());
        Assert.False(queue.IsWaiting);
        Assert.Equal(0, _factory.Last.Clicks);
        Assert.Equal(ClickStep.Idle, queue.Poll());
    }

    [Fact]
    public void AtTheDeadlineARunningSessionStillClicks()
    {
        (SessionController controller, ClickQueue queue) = Create();
        using SessionController owned = controller;
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(ClickStep.Waiting, queue.Request());

        // Running, but no output ever reports.
        _factory.Last.Raise(SessionState.Running);
        _clock.Advance(ClickQueue.DefaultTimeout);
        Assert.Equal(ClickStep.Played, queue.Poll());
        Assert.Equal(1, _factory.Last.Clicks);
    }

    [Fact]
    public void CancelForgetsTheClick()
    {
        (SessionController controller, ClickQueue queue) = Create();
        using SessionController owned = controller;
        controller.Apply(Devices.ThreeMonitorConfig(), new AppSettings());
        Assert.Equal(ClickStep.Waiting, queue.Request());
        queue.Cancel();
        _factory.Last.RunAll();
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ClickStep.Idle, queue.Poll());
        Assert.Equal(0, _factory.Last.Clicks);
    }

    private static void ApplyTrim(SessionController controller, double trimMs)
    {
        Pseudophonic.Core.PseudophonicConfig config = Devices.ThreeMonitorConfig();
        controller.Apply(config with { Outputs = [.. config.Outputs.Select((o, i) => i == 0 ? o with { TrimMs = trimMs } : o)] }, new AppSettings());
    }
}

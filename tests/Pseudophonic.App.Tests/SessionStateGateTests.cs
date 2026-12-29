using Pseudophonic.Audio.Windows;

namespace Pseudophonic.App.Tests;

public class SessionStateGateTests
{
    [Fact]
    public void ANormalRunPassesThroughEveryState()
    {
        var gate = new SessionStateGate();
        var seen = new List<SessionState>();
        foreach (SessionState state in new[] { SessionState.Starting, SessionState.WaitingForSource, SessionState.Running, SessionState.Stopping, SessionState.Stopped })
        {
            Assert.True(gate.TryMove(state, seen.Add));
            Assert.Equal(state, gate.Current);
        }

        Assert.Equal([SessionState.Starting, SessionState.WaitingForSource, SessionState.Running, SessionState.Stopping, SessionState.Stopped], seen);
    }

    [Fact]
    public void ALateStoppingNeverReplacesStopped()
    {
        // The capture thread ends by itself and reports Stopped just before Stop() reports Stopping.
        var gate = new SessionStateGate();
        gate.TryMove(SessionState.Starting);
        gate.TryMove(SessionState.Running);
        Assert.True(gate.TryMove(SessionState.Stopped));

        bool notified = false;
        Assert.False(gate.TryMove(SessionState.Stopping, _ => notified = true));
        Assert.False(gate.TryMove(SessionState.Running));
        Assert.False(gate.TryMove(SessionState.WaitingForSource));
        Assert.Equal(SessionState.Stopped, gate.Current);
        Assert.False(notified);
    }

    [Fact]
    public void OnceStoppingOnlyStoppedFollows()
    {
        var gate = new SessionStateGate();
        gate.TryMove(SessionState.Starting);
        gate.TryMove(SessionState.Stopping);
        Assert.False(gate.TryMove(SessionState.Running));
        Assert.False(gate.TryMove(SessionState.WaitingForSource));
        Assert.Equal(SessionState.Stopping, gate.Current);
        Assert.True(gate.TryMove(SessionState.Stopped));
    }

    [Fact]
    public void StartBeginsANewRunAndRepeatsAreIgnored()
    {
        var gate = new SessionStateGate();
        Assert.False(gate.TryMove(SessionState.Stopped));
        Assert.True(gate.TryMove(SessionState.Starting));
        Assert.False(gate.TryMove(SessionState.Starting));
        gate.TryMove(SessionState.Stopped);
        Assert.True(gate.TryMove(SessionState.Starting));
    }

    [Fact]
    public void RacingStopAndExitAlwaysEndStopped()
    {
        for (int i = 0; i < 2000; i++)
        {
            var gate = new SessionStateGate();
            gate.TryMove(SessionState.Starting);
            gate.TryMove(SessionState.Running);
            var last = SessionState.Running;
            using var go = new ManualResetEventSlim();
            var stopper = new Thread(() =>
            {
                go.Wait();
                gate.TryMove(SessionState.Stopping, s => last = s);
            });
            var capture = new Thread(() =>
            {
                go.Wait();
                gate.TryMove(SessionState.WaitingForSource, s => last = s);
                gate.TryMove(SessionState.Stopped, s => last = s);
            });
            stopper.Start();
            capture.Start();
            go.Set();
            stopper.Join();
            capture.Join();
            Assert.Equal(SessionState.Stopped, gate.Current);
            Assert.Equal(SessionState.Stopped, last);
        }
    }
}

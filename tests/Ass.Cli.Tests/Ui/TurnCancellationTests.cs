using Ass.Cli.Ui;
using Microsoft.Extensions.Time.Testing;

namespace Ass.Cli.Tests.Ui;

public class TurnCancellationTests
{
    [Fact]
    public void First_press_cancels_turn_second_within_2s_exits()
    {
        var time = new FakeTimeProvider();
        using var tc = new TurnCancellation(time);
        using var turn = tc.BeginTurn();
        Assert.Equal(CancelOutcome.TurnCancelled, tc.OnCancelPressed());
        Assert.True(turn.Token.IsCancellationRequested);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(CancelOutcome.ExitRequested, tc.OnCancelPressed());
        Assert.True(tc.ExitToken.IsCancellationRequested);
    }

    [Fact]
    public void Second_press_after_window_does_not_exit()
    {
        var time = new FakeTimeProvider();
        using var tc = new TurnCancellation(time);
        using (var t1 = tc.BeginTurn()) tc.OnCancelPressed();
        time.Advance(TimeSpan.FromSeconds(3));
        using var t2 = tc.BeginTurn();
        Assert.False(t2.Token.IsCancellationRequested);
        Assert.Equal(CancelOutcome.TurnCancelled, tc.OnCancelPressed());
        Assert.False(tc.ExitToken.IsCancellationRequested);
    }

    [Fact]
    public void Idle_press_gives_hint_then_exit()
    {
        var time = new FakeTimeProvider();
        using var tc = new TurnCancellation(time);
        Assert.False(tc.IsTurnActive);
        Assert.Equal(CancelOutcome.ExitHint, tc.OnCancelPressed());
        Assert.Equal(CancelOutcome.ExitRequested, tc.OnCancelPressed());
    }
}

using Ass.Application.Models;
using Ass.Cli.Adapters;
using Xunit;

namespace Ass.Cli.Tests.App;

public class SessionUsageContextTests
{
    private static SessionUsage Create() { var u = new SessionUsage(); u.Configure(new AssSettings { MaxContextWindowTokens = 1000 }); return u; }

    [Fact]
    public void Warns_once_from_last_call_input_not_from_the_summed_turn_total()
    {
        var u = Create();
        u.Add(input: 2000, output: 10, lastCallInput: 400); // summed over several calls, but context is only 40%
        Assert.Null(u.TakeContextWarning());
        u.Add(input: 900, output: 10, lastCallInput: 800);
        Assert.Equal(80, u.TakeContextWarning());
        Assert.Null(u.TakeContextWarning());
    }

    [Fact]
    public void Sub_agent_tokens_count_for_totals_and_budget_but_never_for_the_context_fill()
    {
        var u = new SessionUsage();
        u.Configure(new AssSettings { MaxContextWindowTokens = 1000, SessionTokenBudget = 5000 });
        u.Add(input: 6000, output: 100, lastCallInput: 300, subAgent: 5500);   // the explore sub-agent read a lot; the main conversation is small
        Assert.Equal((6000L, 100L, 5500L), (u.InputTokens, u.OutputTokens, u.SubAgentTokens));
        Assert.True(u.OverBudget);
        Assert.Null(u.TakeContextWarning());
        u.Add(input: 900, output: 10, lastCallInput: null, subAgent: 910);     // no main-agent figure: sub-agent tokens must not stand in for it
        Assert.Null(u.TakeContextWarning());
        u.Reset();
        Assert.Equal(0, u.SubAgentTokens);
    }

    [Fact]
    public void Reset_rearms_the_warning()
    {
        var u = Create();
        u.Add(900, 1, 900);
        Assert.NotNull(u.TakeContextWarning());
        u.Reset();
        u.Add(900, 1, 900);
        Assert.NotNull(u.TakeContextWarning());
    }

    [Fact]
    public void Threshold_comes_from_settings_and_zero_disables_the_offer()
    {
        var u = new SessionUsage();
        u.Configure(new AssSettings { MaxContextWindowTokens = 1000, CompactionThresholdPercent = 50 });
        Assert.True(u.CompactionEnabled);
        u.Add(600, 1, 600);
        Assert.Equal(60, u.TakeContextWarning());

        var off = new SessionUsage();
        off.Configure(new AssSettings { MaxContextWindowTokens = 1000, CompactionThresholdPercent = 0 });
        Assert.False(off.CompactionEnabled);
        off.Add(600, 1, 600);
        Assert.Null(off.TakeContextWarning());   // plain warning stays at 75%
        off.Add(800, 1, 800);
        Assert.Equal(80, off.TakeContextWarning());
    }
}

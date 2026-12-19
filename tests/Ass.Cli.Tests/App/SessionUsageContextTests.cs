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
    public void Reset_rearms_the_warning()
    {
        var u = Create();
        u.Add(900, 1, 900);
        Assert.NotNull(u.TakeContextWarning());
        u.Reset();
        u.Add(900, 1, 900);
        Assert.NotNull(u.TakeContextWarning());
    }
}

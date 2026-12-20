using Ass.Application.Features.Plan;

namespace Ass.Application.Tests;

public class PlanVerifyTests
{
    [Fact]
    public async Task Empty_request_is_rejected()
    {
        var r = await new TestHost().Mediator.Send(new PlanVerifyQuery(null, [], null));
        Assert.True(r.IsFailure);
        Assert.Equal("validation.invalid", r.Error!.Code);
    }

    [Fact]
    public async Task Item_caps_are_enforced_per_list()
    {
        var m = new TestHost().Mediator;
        var ok = Enumerable.Range(0, 100).Select(i => $"a{i}.cs").ToList();
        var over = Enumerable.Range(0, 101).Select(i => $"a{i}.cs").ToList();
        Assert.True((await m.Send(new PlanVerifyQuery(ok, null, null))).IsSuccess);
        Assert.True((await m.Send(new PlanVerifyQuery(over, null, null))).IsFailure);
        Assert.True((await m.Send(new PlanVerifyQuery(null, over, null))).IsFailure);
        Assert.True((await m.Send(new PlanVerifyQuery(null, null, over))).IsFailure);
    }

    [Fact]
    public async Task References_are_verified_through_the_ports()
    {
        var r = await new TestHost().Mediator.Send(new PlanVerifyQuery(["a.cs", "new:b.cs"], ["N.A"], ["x.csproj"]));
        Assert.True(r.IsSuccess);
        Assert.Equal(4, r.Value.Items.Count);
    }
}

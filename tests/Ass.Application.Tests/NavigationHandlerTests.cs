using Ass.Application.Features.Code;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

public class NavigationHandlerTests
{
    private static readonly Error Boom = Error.Of("x.fail", "fail");
    private static readonly SymbolRef Sym = new(null, null, null, "N.A");

    [Fact]
    public async Task Navigation_requests_validate_and_clamp_depth()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new FindImplementationsQuery(Sym))).IsSuccess);
        Assert.True((await h.Mediator.Send(new GetSymbolInfoQuery(Sym))).IsSuccess);
        Assert.True((await h.Mediator.Send(new GetTypeMembersQuery("N.A", false, false))).IsSuccess);
        Assert.True((await h.Mediator.Send(new GetTypeMembersQuery(" ", false, false))).IsFailure);
        Assert.True((await h.Mediator.Send(new GetSymbolInfoQuery(new SymbolRef(null, null, null, null)))).IsFailure);
        Assert.True((await h.Mediator.Send(new GetCallHierarchyQuery(Sym, 0, false))).IsFailure);
        await h.Mediator.Send(new GetCallHierarchyQuery(Sym, 9, false));
        Assert.Equal(3, h.Nav.LastDepth);
        await h.Mediator.Send(new GetCallHierarchyQuery(Sym, null, false));
        Assert.Equal(1, h.Nav.LastDepth);
        h.Nav.Fail = Boom;
        Assert.Equal("x.fail", (await h.Mediator.Send(new FindImplementationsQuery(Sym))).Error!.Code);
    }
}

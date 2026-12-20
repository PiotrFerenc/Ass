using Ass.Application.Features.Plan;
using Ass.Application.Models;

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

    [Fact]
    public async Task Existence_is_probed_without_reading_files_and_results_keep_the_input_order()
    {
        var host = new TestHost();
        host.Fs.ExistsFor = p => p switch { "src" => PathKind.Directory, "src/a.cs" or "x.csproj" => PathKind.File, _ => PathKind.Missing };
        host.Fs.GlobFor = _ => [];
        var r = await host.Mediator.Send(new PlanVerifyQuery(["src/a.cs", "src", "new:src/b.cs", "new:src/a.cs", "new:gone/c.cs", "gone.cs"], null, ["x.csproj", "y.csproj"]));
        Assert.Equal(
            [("file", "src/a.cs", PlanRefStatus.Ok), ("file", "src", PlanRefStatus.Ok), ("new file", "src/b.cs", PlanRefStatus.Ok), ("new file", "src/a.cs", PlanRefStatus.Rejected),
             ("new file", "gone/c.cs", PlanRefStatus.Missing), ("file", "gone.cs", PlanRefStatus.Missing), ("project", "x.csproj", PlanRefStatus.Ok), ("project", "y.csproj", PlanRefStatus.Missing)],
            r.Value.Items.Select(i => (i.Kind, i.Reference, i.Status)));
        Assert.Equal("directory", r.Value.Items[1].Note);
        Assert.DoesNotContain(host.Fs.Calls, c => c.StartsWith("read"));
    }

    [Fact]
    public async Task Path_outside_the_workspace_is_rejected()
    {
        var host = new TestHost();
        host.Fs.Fail = Ass.Domain.Common.Error.Of("path.outside_root", "outside");
        var r = await host.Mediator.Send(new PlanVerifyQuery(["../x.cs"], null, null));
        Assert.Equal((PlanRefStatus.Rejected, "outside the workspace"), (r.Value.Items[0].Status, r.Value.Items[0].Note));
    }

    [Fact]
    public async Task Path_suggestions_are_not_cached_across_requests()
    {
        var host = new TestHost();
        host.Fs.ExistsFor = _ => PathKind.Missing;
        var onDisk = new List<string> { "src/Order.cs" };
        host.Fs.GlobFor = p => p == "**/*.cs" ? onDisk : [];

        var first = await host.Mediator.Send(new PlanVerifyQuery(["src/Ordr.cs", "lib/Ordr.cs"], null, null));
        Assert.All(first.Value.Items, i => Assert.Equal("src/Order.cs", i.Suggestion));
        // inside one request the listing is fetched once per pattern and shared by both items
        Assert.Equal(2, host.Fs.Calls.Count(c => c.StartsWith("glob:")));
        Assert.Equal(["glob:**/*.cs", "glob:**/Ordr.cs"], host.Fs.Calls.Where(c => c.StartsWith("glob:")).Order(StringComparer.Ordinal));

        onDisk = ["src/Ordr2.cs"];               // the file was renamed between two calls
        var second = await host.Mediator.Send(new PlanVerifyQuery(["src/Ordr.cs"], null, null));
        Assert.Equal("src/Ordr2.cs", second.Value.Items[0].Suggestion);
    }

    [Fact]
    public async Task Path_suggestion_survives_the_glob_cap_of_a_large_repository()
    {
        var host = new TestHost();
        host.Fs.ExistsFor = _ => PathKind.Missing;
        // "**/*.cs" is cut off at 1000 matches and does not contain the file we are after
        var capped = Enumerable.Range(0, 1000).Select(i => $"gen/File{i:0000}Generated.cs").ToList();
        host.Fs.GlobFor = p => p switch
        {
            "**/*.cs" => capped,
            "**/OrderService.cs" => ["src/Orders/OrderService.cs"],
            "**/O*.cs" => ["src/Orders/OrderService.cs", "src/Orders/OrderLine.cs"],
            _ => [],
        };
        var r = await host.Mediator.Send(new PlanVerifyQuery(["src/OrderService.cs", "src/OrderServce.cs"], null, null));
        Assert.Equal("src/Orders/OrderService.cs", r.Value.Items[0].Suggestion);   // right name, wrong directory
        Assert.Equal("src/Orders/OrderService.cs", r.Value.Items[1].Suggestion);   // misspelt name
    }

    [Fact]
    public async Task Symbols_with_the_same_last_segment_search_the_solution_once()
    {
        var host = new TestHost();
        host.Nav.Fail = Ass.Domain.Common.Error.Of("symbol.not_found", "no");
        var r = await host.Mediator.Send(new PlanVerifyQuery(null, ["A.Run", "B.Run()", "C.Stop"], null));
        Assert.Equal(3, r.Value.Items.Count);
        Assert.All(r.Value.Items, i => Assert.Equal(PlanRefStatus.Missing, i.Status));
        Assert.Equal(["Run", "Stop"], host.Nav.SymbolQueries);
    }

    [Theory]
    [InlineData("", "", 0)]
    [InlineData("abc", "", 3)]
    [InlineData("Order.cs", "order.CS", 0)]
    [InlineData("kitten", "sitting", 3)]
    [InlineData("OrderService.cs", "OrderServce.cs", 1)]
    public void Distance_is_case_insensitive_levenshtein(string a, string b, int expected)
    {
        Assert.Equal(expected, PlanVerifyHandler.Distance(a, b));
        Assert.Equal(expected, PlanVerifyHandler.Distance(b, a));
        Assert.Equal(300, PlanVerifyHandler.Distance(new string('a', 300), new string('b', 300)));   // beyond the stack buffer
    }
}

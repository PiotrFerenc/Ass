using Ass.Application.Features.Code;
using Ass.Application.Models;

namespace Ass.Application.Tests;

public class RepoMapRendererTests
{
    private static RepoMapType T(string name, params string[] members) => new(name, $"public class {name}", members);

    private static RepoMap Sample() => new([
        new RepoMapProject("Core", "src/Core/Core.csproj", "net10.0", [],
        [
            new RepoMapFile("src/Core/Orders.cs", [T("OrderService", "void Place(Order o)", "Order Get(int id)")]),
            new RepoMapFile("src/Core/Billing.cs", [T("Invoice", "decimal Total { get; }"), T("InvoiceLine")]),
        ]),
        new RepoMapProject("App", "src/App/App.csproj", "net10.0", ["Core"],
        [
            new RepoMapFile("src/App/Program.cs", [T("Program", "void Main()")]),
        ]),
    ]);

    [Fact]
    public void Renders_projects_with_framework_references_files_and_members()
    {
        var text = RepoMapRenderer.Render(Sample(), null, null, 6000);
        Assert.Contains("# Core (src/Core/Core.csproj) net10.0", text);
        Assert.Contains("# App (src/App/App.csproj) net10.0 -> Core", text);
        Assert.Contains("    public class OrderService\n      void Place(Order o)", text);
        Assert.Contains("2 project(s)", text);
    }

    [Fact]
    public void Without_focus_files_with_more_types_come_first()
    {
        var text = RepoMapRenderer.Render(Sample(), null, null, 6000);
        Assert.True(text.IndexOf("Billing.cs", StringComparison.Ordinal) < text.IndexOf("Orders.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void Focus_ranks_matching_files_first_and_is_case_insensitive()
    {
        var text = RepoMapRenderer.Render(Sample(), null, "ORDER", 6000);
        Assert.True(text.IndexOf("Orders.cs", StringComparison.Ordinal) < text.IndexOf("Billing.cs", StringComparison.Ordinal));
        Assert.Contains("focus: order", text);
    }

    [Fact]
    public void Focus_decides_which_files_survive_a_tight_budget()
    {
        var types = Enumerable.Range(0, 200).Select(i => new RepoMapFile($"src/Core/F{i}.cs", [T($"Thing{i}", "void A()", "void B()")])).ToList();
        types.Add(new RepoMapFile("src/Core/Zebra.cs", [T("PaymentGateway", "void Charge()")]));
        var map = new RepoMap([new RepoMapProject("Core", "src/Core/Core.csproj", "net10.0", [], types)]);
        var text = RepoMapRenderer.Render(map, null, "payment", 1500);
        Assert.Contains("PaymentGateway", text);
        Assert.Contains("more file(s) omitted", text);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1200)]
    [InlineData(6000)]
    public void Output_never_exceeds_the_budget(int budget)
    {
        var files = Enumerable.Range(0, 300).Select(i => new RepoMapFile($"src/Core/File{i}.cs", [T($"Type{i}", Enumerable.Range(0, 30).Select(j => $"void Method{j}(int a, string b)").ToArray())])).ToList();
        var map = new RepoMap([new RepoMapProject("Core", "src/Core/Core.csproj", "net10.0", [], files)]);
        var text = RepoMapRenderer.Render(map, null, null, budget);
        Assert.True(text.Length <= budget, $"{text.Length} > {budget}");
        Assert.Contains("omitted", text);
    }

    [Fact]
    public void Degrades_to_type_names_when_members_do_not_fit()
    {
        var files = Enumerable.Range(0, 60).Select(i => new RepoMapFile($"src/Core/File{i}.cs", [T($"Type{i}", "void A(int x)", "void B(int y)")])).ToList();
        var map = new RepoMap([new RepoMapProject("Core", "src/Core/Core.csproj", "net10.0", [], files)]);
        var text = RepoMapRenderer.Render(map, null, null, 5000);
        Assert.Contains("File59.cs", text);   // the tail is kept as names only
        Assert.DoesNotContain("      void A(int x)\n      void B(int y)\n  src/Core/File59.cs", text);
    }

    [Fact]
    public void Path_filter_restricts_files_and_reports_no_match()
    {
        var text = RepoMapRenderer.Render(Sample(), "src/App", null, 6000);
        Assert.Contains("Program", text);
        Assert.DoesNotContain("OrderService", text);
        Assert.Contains("No projects or files match", RepoMapRenderer.Render(Sample(), "nope", null, 6000));
    }

    [Fact]
    public void Path_may_name_a_project_file_and_uses_forward_or_back_slashes()
    {
        Assert.Contains("OrderService", RepoMapRenderer.Render(Sample(), "src\\Core\\Core.csproj", null, 6000));
        Assert.Contains("Invoice", RepoMapRenderer.Render(Sample(), "src/Core/", null, 6000));
    }

    [Fact]
    public async Task Handler_validates_budget_and_passes_failures_through()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new GetRepoMapQuery(MaxChars: 10))).IsFailure);
        Assert.True((await h.Mediator.Send(new GetRepoMapQuery(Path: "a\0b"))).IsFailure);
    }
}

internal sealed class EmptyRepoMapSource : Ass.Application.Abstractions.IRepoMapSource
{
    public Task<Ass.Domain.Common.Result<RepoMap>> GetAsync(CancellationToken ct) => Task.FromResult(Ass.Domain.Common.Result<RepoMap>.Ok(new RepoMap([])));
}

public class RepoMapBudgetTests
{
    private static RepoMapType T(string name, params string[] members) => new(name, $"public class {name}", members);

    [Fact]
    public void Omitted_count_and_rank_order_are_kept_when_the_budget_runs_out()
    {
        var files = Enumerable.Range(0, 400).Select(i => new RepoMapFile($"src/Core/File{i:000}.cs", [T($"Type{i:000}", "void Method(int a)")])).ToList();
        var map = new RepoMap([new RepoMapProject("Core", "src/Core/Core.csproj", "net10.0", [], files)]);
        var text = RepoMapRenderer.Render(map, null, null, 2000);
        Assert.True(text.Length <= 2000);
        var shown = text.Split('\n').Count(l => l.StartsWith("  src/Core/File", StringComparison.Ordinal));
        Assert.InRange(shown, 1, 399);
        Assert.Contains($"[{400 - shown} more file(s) omitted", text);
        // equal rank: files come in path order, the first ones in detail
        Assert.Contains("  src/Core/File000.cs\n    public class Type000\n      void Method(int a)\n  src/Core/File001.cs", text);
    }

    [Fact]
    public void A_small_file_still_fits_after_a_large_one_was_skipped()
    {
        var big = new RepoMapFile("src/Core/Big.cs", Enumerable.Range(0, 60).Select(i => T($"VeryLongTypeNameNumber{i}")).ToList());
        var small = new RepoMapFile("src/Core/Small.cs", [T("Small")]);
        var map = new RepoMap([new RepoMapProject("Core", "src/Core/Core.csproj", "net10.0", [], [big, small])]);
        var text = RepoMapRenderer.Render(map, null, null, 600);
        Assert.DoesNotContain("Big.cs", text);       // ranked first (more types) but too large even in the short form
        Assert.Contains("  src/Core/Small.cs\n    public class Small", text);
        Assert.Contains("[1 more file(s) omitted", text);
    }

    [Fact]
    public void Score_is_zero_without_focus_words()
    {
        var f = new RepoMapFile("src/Core/Orders.cs", [T("OrderService", "void Place()")]);
        Assert.Equal(0, RepoMapRenderer.Score(f, []));
        Assert.Equal(3 + 5 + 0, RepoMapRenderer.Score(f, ["order"]));
    }
}

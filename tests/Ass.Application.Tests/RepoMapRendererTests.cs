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

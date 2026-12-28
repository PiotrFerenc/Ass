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

/// <summary>Solutions whose project headers alone would use up the budget: overview first, files on request.</summary>
public class RepoMapLargeSolutionTests
{
    private static RepoMapType T(string name, params string[] members) => new(name, $"public class {name}", members);

    /// <summary>Projects Shop.Module00, 01, ...: each has files with one type per number, and references ten others.</summary>
    private static RepoMap Large(int projects = 60, int files = 20) => new(Enumerable.Range(0, projects).Select(p => new RepoMapProject($"Shop.Module{p:00}",
        $"src/Shop.Module{p:00}/Shop.Module{p:00}.csproj", p == 7 ? "netstandard2.0" : "net10.0", Enumerable.Range(0, 10).Select(r => $"Shop.Module{r:00}").ToList(),
        Enumerable.Range(0, files + p % 5).Select(f => new RepoMapFile($"src/Shop.Module{p:00}/Part{f:00}.cs", [T($"M{p:00}Service{f:00}", "void Run(int a)", "void Stop()")])).ToList())).ToList());

    [Fact]
    public void Without_path_and_focus_every_project_is_listed_with_its_size()
    {
        var text = RepoMapRenderer.Render(Large(), null, null, 6000);
        Assert.True(text.Length <= 6000);
        Assert.Contains("Target framework net10.0 unless noted", text);
        Assert.Contains("\nsrc/Shop.Module07/Shop.Module07.csproj netstandard2.0 22 files, 22 types", text);
        Assert.All(Enumerable.Range(0, 60), p => Assert.Contains($"\nsrc/Shop.Module{p:00}/", text));
        Assert.DoesNotContain("omitted", text);
        Assert.Contains("'focus'", text);
    }

    [Fact]
    public void Overview_shortens_long_reference_lists_and_drops_them_when_there_is_no_room()
    {
        Assert.Contains("types -> Shop.Module00, Shop.Module01, Shop.Module02, Shop.Module03, +6", RepoMapRenderer.Render(Large(20), null, null, 6000));
        Assert.DoesNotContain("->", RepoMapRenderer.Render(Large(), null, null, 6000));
    }

    [Fact]
    public void Overview_that_does_not_fit_keeps_the_largest_projects_and_counts_the_rest()
    {
        var text = RepoMapRenderer.Render(Large(300), null, null, 6000);
        var shown = text.Split('\n').Count(l => l.StartsWith("src/", StringComparison.Ordinal));
        Assert.InRange(shown, 60, 299);
        Assert.Contains($"[{300 - shown} smaller project(s) omitted", text);
        Assert.Contains("Module04/", text);          // 24 files
        Assert.DoesNotContain("Module295/", text);   // 20 files
    }

    [Fact]
    public void Focus_spends_the_budget_on_matching_files_and_names_the_other_projects_in_one_line()
    {
        var text = RepoMapRenderer.Render(Large(), null, "M42Service", 6000);
        Assert.StartsWith("Repo map: 60 project(s)", text);
        Assert.Contains("(22 matching file(s))\n# Shop.Module42 (src/Shop.Module42/Shop.Module42.csproj) net10.0 -> Shop.Module00", text);
        Assert.All(Enumerable.Range(0, 22), f => Assert.Contains($"M42Service{f:00}\n      void Run(int a)", text));
        Assert.DoesNotContain("M41Service", text);
        Assert.Contains("[59 project(s) without a shown file: Shop.Module00, ", text);
        Assert.DoesNotContain("file(s) omitted", text);
    }

    [Fact]
    public void Focus_that_matches_in_every_project_keeps_the_headers_to_their_share()
    {
        var text = RepoMapRenderer.Render(Large(), null, "service00", 6000);
        var lines = text.Split('\n');
        Assert.InRange(lines.Where(l => l.StartsWith("# ", StringComparison.Ordinal) && l.Contains(".csproj")).Sum(l => l.Length + 1), 1, 2000);
        Assert.InRange(lines.Count(l => l.StartsWith("  src/", StringComparison.Ordinal)), 25, 60);
        Assert.Contains("more file(s) omitted", text);
    }

    [Fact]
    public void Focus_that_matches_nothing_says_so_and_gives_the_overview()
    {
        var text = RepoMapRenderer.Render(Large(), null, "zebra", 6000);
        Assert.Contains("focus: zebra (matches nothing)", text);
        Assert.Contains("Overview only", text);
    }

    [Fact]
    public void Path_lists_files_even_when_it_covers_many_projects()
    {
        // the projects take turns instead of the first one using up the budget
        var all = RepoMapRenderer.Render(Large(), "src", null, 6000);
        Assert.All(Enumerable.Range(0, 20), p => Assert.Contains($"  src/Shop.Module{p:00}/Part00.cs", all));
        var one = RepoMapRenderer.Render(Large(), "src/Shop.Module12/Shop.Module12.csproj", null, 6000);
        Assert.Contains("1 project(s), 22 file(s)", one);
        Assert.DoesNotContain("omitted", one);
    }

    [Fact]
    public void Many_tiny_projects_that_fit_completely_are_shown_completely()
    {
        var text = RepoMapRenderer.Render(Large(12, 1), null, null, 6000);
        Assert.DoesNotContain("Overview only", text);
        Assert.Contains("  src/Shop.Module11/Part00.cs", text);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(700)]
    [InlineData(2000)]
    [InlineData(6000)]
    [InlineData(30000)]
    public void No_form_exceeds_the_budget(int budget)
    {
        foreach (var projects in new[] { 3, 12, 60, 300 })
        foreach (var focus in new[] { null, "service", "M02Service01", "zebra", string.Join(' ', Enumerable.Range(0, 200).Select(i => $"word{i}")) })
        foreach (var path in new[] { null, "src", "src/Shop.Module01" })
        {
            var text = RepoMapRenderer.Render(Large(projects), path, focus, budget);
            Assert.True(text.Length <= budget, $"{projects}/{focus}/{path}: {text.Length} > {budget}");
            if (focus is null or "service" or "M02Service01") Assert.DoesNotContain("[map truncated", text);
        }
    }
}

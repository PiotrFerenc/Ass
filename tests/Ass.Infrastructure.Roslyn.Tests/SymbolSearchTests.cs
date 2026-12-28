using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>Searches over a solution with a multi-targeted project, tests and generated code: what is counted, in which order, and what the filters mean.</summary>
public sealed class SymbolSearchTests
{
    private const string OrderSource = """
        namespace Shop;

        /// <summary>Doc comments are not part of the source shown.</summary>
        public partial class Order
        {
            public int OrderId { get; }
            private int _orderCount, _other;
            public Order() { }
            public void Place(int a, string b)
            {
            }
        }

        public interface IOrder { }
        public enum OrderState { Open, Closed }
        """;

    private static (string, string)[] CoreDocuments(string extra) =>
    [
        ("/mem/src/Core/Order.cs", OrderSource),
        ("/mem/src/Core/obj/Order.g.cs", "namespace Shop; public partial class Order { public void OrderGenerated() { } } public class OrderAaa { }"),
        (extra, "namespace Shop; public partial class Order { }"),
    ];

    /// <summary>Core is loaded twice, once per target framework; each target has a file of its own, and App and the tests use different targets.</summary>
    private static readonly Solution Shop = InMemorySolution.Create(
        new InMemoryProject("Core(net8.0)", "/mem/src/Core/Core.csproj", CoreDocuments("/mem/src/Core/A.net8.cs")),
        new InMemoryProject("Core(net10.0)", "/mem/src/Core/Core.csproj", CoreDocuments("/mem/src/Core/Z.net10.cs")),
        new InMemoryProject("App", "/mem/src/App/App.csproj",
            ("/mem/src/App/Sub/Use.cs", "namespace App; class Use { object A = new Shop.Order(); void Order() { new Shop.Order().Place(1, \"\"); } }"),
            ("/mem/src/App/Other.cs", "namespace App; class Other { Shop.Order F; }")) { References = ["Core(net10.0)"] },
        new InMemoryProject("Core.Tests", "/mem/tests/Core.Tests/Core.Tests.csproj",
            ("/mem/tests/Core.Tests/OrderTests.cs", "namespace Tests; class Order { } class OrderATests { void Run() { new Shop.Order().Place(1, \"\"); } }")) { References = ["Core(net8.0)"] });

    private static RoslynCodeNavigation Nav(Solution? solution = null) =>
        new(new StubWorkspace(solution ?? Shop), new TestRoot(InMemorySolution.Root), NullLogger<RoslynCodeNavigation>.Instance);

    private static async Task<SymbolMatches> Search(string name, string? kind = null, string? path = null, bool code = false)
    {
        var r = await Nav().SearchSymbolsAsync(new SymbolSearch([name], kind, path, code), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        return Assert.Single(r.Value);
    }

    private static string[] Names(SymbolMatches m) => [.. m.Hits.Select(h => (h.Symbol.ContainingSymbol + "." + h.Symbol.Name).TrimStart('.'))];

    [Fact]
    public async Task The_finder_itself_returns_a_declaration_once_per_target_framework()
    {
        // The reason for removing duplicates; when Roslyn stops doing this, that code can go.
        var found = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(Shop, "OrderState", SymbolFilter.TypeAndMember);
        Assert.Equal(2, found.Count());
    }

    [Fact]
    public async Task Declarations_of_a_multi_targeted_project_are_listed_once()
    {
        Assert.Equal(1, (await Search("OrderState")).Total);
        var orders = await Search("Order", kind: "class", path: "src/Core/Core.csproj");
        Assert.Equal(["Shop.Order", "Shop.OrderAaa"], Names(orders));   // also although the targets do not share every part of Order
        Assert.Equal([new PathCount("src/Core/Core.csproj", 2)], orders.Where.Projects);

        var plain = await Nav().FindSymbolsAsync("OrderState", default);
        Assert.Single(plain.Value);
    }

    [Fact]
    public async Task Order_is_exact_then_prefix_then_rest_with_types_production_and_written_code_first()
    {
        var names = Names(await Search("Order"));
        // exact: types before members, production before tests
        Assert.Equal(["Shop.Order", "Tests.Order", "App.Use.Order"], names.Take(3));
        // prefix: written code before generated code, types before members, production before tests
        Assert.Equal(["Shop.OrderState", "Tests.OrderATests", "Shop.Order.OrderId", "Shop.OrderAaa", "Shop.Order.OrderGenerated"], names.Skip(3).Take(5));
        Assert.Contains("Shop.IOrder", names.Skip(8));
    }

    [Theory]
    [InlineData("type", 6)]
    [InlineData("interface", 1)]
    [InlineData("enum", 1)]
    [InlineData("property", 1)]
    [InlineData("field", 1)]
    [InlineData("event", 0)]
    public async Task Kind_limits_the_matches(string kind, int expected)
    {
        var m = await Search("Order", kind);
        Assert.Equal(expected, m.Total);
        Assert.Equal((await Search("Order")).Total, m.Unfiltered);
    }

    [Theory]
    [InlineData("src/App", 1)]
    [InlineData("src/App/", 1)]
    [InlineData("src/App/Sub/Use.cs", 1)]
    [InlineData("src/App/Other.cs", 0)]
    [InlineData("src/App/App.csproj", 1)]
    [InlineData("tests", 2)]
    public async Task Path_is_a_directory_a_file_or_a_project(string path, int expected) => Assert.Equal(expected, (await Search("Order", path: path)).Total);

    [Theory]
    [InlineData("src/Ap")]              // a prefix of a name is no directory
    [InlineData("src/App/No.csproj")]
    public async Task Path_without_code_is_an_error_and_not_an_empty_result(string path)
    {
        Assert.Equal("symbol.path_not_in_workspace", (await Nav().SearchSymbolsAsync(new SymbolSearch(["Order"], Path: path), default)).Error!.Code);
        Assert.Equal("symbol.path_not_in_workspace", (await Nav().FindReferencesAsync(new SymbolRef(null, null, null, "Shop.Order"), path, default)).Error!.Code);
    }

    [Fact]
    public async Task Without_a_match_in_scope_the_places_outside_are_reported()
    {
        var m = await Search("OrderState", path: "src/App");
        Assert.Equal((0, 1), (m.Total, m.Unfiltered));
        Assert.Equal("src/Core/Core.csproj", Assert.Single(m.Where.Projects).Path);
    }

    [Fact]
    public async Task Every_name_gets_its_own_entry_in_the_order_given()
    {
        var r = await Nav().SearchSymbolsAsync(new SymbolSearch(["Place", "Nope", "Order.Place"]), default);
        Assert.Equal([("Place", 1), ("Nope", 0), ("Order.Place", 1)], r.Value.Select(m => (m.Name, m.Total)));
    }

    [Fact]
    public async Task Code_is_the_whole_declaration_with_its_real_line_numbers()
    {
        var type = (await Search("Order", "class", "src/Core/Order.cs", code: true)).Hits[0].Code!;
        Assert.Equal(("src/Core/Order.cs", 4, 12), (type.Path, type.StartLine, type.EndLine));
        Assert.Equal("public partial class Order", type.Lines[0]);
        Assert.Equal(9, type.Lines.Count);

        var field = (await Search("_orderCount", code: true)).Hits[0].Code!;
        Assert.Equal("    private int _orderCount, _other;", Assert.Single(field.Lines));

        // nothing is called exactly "OrderSt": only the best guess is shown
        Assert.Equal("public enum OrderState { Open, Closed }", (await Search("OrderSt", code: true)).Hits[0].Code!.Lines[0]);
        Assert.All((await Search("Order")).Hits, h => Assert.Null(h.Code));
    }

    [Fact]
    public async Task Code_of_long_declarations_is_cut_and_the_number_of_snippets_is_limited()
    {
        var body = string.Join("\n", Enumerable.Range(0, 100).Select(i => $"    int F{i};"));
        var solution = InMemorySolution.Create(new InMemoryProject("P", "/mem/P/P.csproj",
            [.. Enumerable.Range(0, 8).Select(i => ($"/mem/P/F{i}.cs", $"namespace N{i};\nclass Big\n{{\n{body}\n}}"))]));
        var r = await Nav(solution).SearchSymbolsAsync(new SymbolSearch(["Big", "F7"], IncludeCode: true), default);
        var big = r.Value[0].Hits.Select(h => h.Code).OfType<SourceSnippet>().ToList();
        Assert.All(big, s => Assert.Equal((2, 104, RoslynCodeNavigation.MaxSnippetLines), (s.StartLine, s.EndLine, s.Lines.Count)));
        // the names take turns, but F7 of the first file lies inside the first Big and would only repeat it
        Assert.Equal(RoslynCodeNavigation.MaxSnippets, r.Value.Sum(m => m.Hits.Count(h => h.Code is not null)));
        Assert.Null(r.Value[1].Hits[0].Code);
    }

    [Fact]
    public async Task References_from_all_target_frameworks_are_found_once()
    {
        var r = await Nav().FindReferencesAsync(new SymbolRef(null, null, null, "Shop.Order"), null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(4, r.Value.Total);
        Assert.Equal([new PathCount("src/App/App.csproj", 3), new PathCount("tests/Core.Tests/Core.Tests.csproj", 1)], r.Value.Where.Projects);
        // any prefix is spread: projects take turns, and the files inside a project do
        Assert.Equal(["src/App/Other.cs", "tests/Core.Tests/OrderTests.cs", "src/App/Sub/Use.cs", "src/App/Sub/Use.cs"], r.Value.Items.Select(i => i.Location.Path));
    }

    [Fact]
    public async Task References_can_be_limited_to_a_place()
    {
        var place = new SymbolRef(null, null, null, "Shop.Order.Place");
        Assert.Equal(1, (await Nav().FindReferencesAsync(place, "tests", default)).Value.Total);
        var app = (await Nav().FindReferencesAsync(new SymbolRef(null, null, null, "Shop.Order"), "src/App/App.csproj", default)).Value;
        Assert.Equal((3, 4), (app.Total, app.Unfiltered));
        // all in one project: its directories say more
        Assert.Equal([new PathCount("src/App/Sub", 2), new PathCount("src/App", 1)], app.Where.Places);
        var none = (await Nav().FindReferencesAsync(place, "src/App/Other.cs", default)).Value;
        Assert.Equal((0, 2, 2), (none.Total, none.Unfiltered, none.Where.Projects.Count));
    }

    [Fact]
    public async Task Repo_map_shows_a_multi_targeted_project_once_with_the_files_of_all_targets()
    {
        var map = await new RoslynRepoMap(new StubWorkspace(Shop), new TestRoot(InMemorySolution.Root), NullLogger<RoslynRepoMap>.Instance).GetAsync(default);
        Assert.Equal(["App", "Core", "Core.Tests"], map.Value.Projects.Select(p => p.Name));
        Assert.Equal(["src/Core/A.net8.cs", "src/Core/Order.cs", "src/Core/Z.net10.cs"], map.Value.Projects[1].Files.Select(f => f.Path));
        Assert.Equal(["Core"], map.Value.Projects[0].References);
    }
}

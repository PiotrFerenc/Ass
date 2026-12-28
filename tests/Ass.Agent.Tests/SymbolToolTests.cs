using Ass.Agent.Tools;
using Ass.Application.Models;

namespace Ass.Agent.Tests;

/// <summary>Text of find_symbols and find_references: complete when small, otherwise counts first and a fair choice after them.</summary>
public class SymbolToolTests
{
    private const int SubAgentLimit = 6_000;

    private static SymbolHit Hit(string name, int i, SourceSnippet? code = null) =>
        new(new SymbolInfo($"{name}{i}", "Method", "Shop.Orders.OrderService", $"public void OrderService.{name}{i}(int a)", new SourceLocation($"src/Orders/{name}{i}.cs", 5, 17, 5, 20)), code);

    private static SymbolMatches Matches(string name, int total) => new(name, total, total, Enumerable.Range(0, Math.Min(total, 100)).Select(i => Hit(name, i)).ToList(),
        new(Enumerable.Range(0, 40).Select(i => new PathCount($"src/Project{i:00}/Project{i:00}.csproj", total / 40)).ToList(), []));

    private static ReferenceList References(int total, int files = 20) => new("Shop.Order", total, total,
        Enumerable.Range(0, Math.Min(total, 200)).Select(i => new ReferenceInfo(new SourceLocation($"src/F{i % files:00}.cs", i + 1, 9, i + 1, 14), $"    var order{i} = new Order(customer, basket);")).ToList(),
        new([new("src/A/A.csproj", total - 1), new("src/B/B.csproj", 1)], []));

    [Fact]
    public async Task Small_results_are_a_plain_list_and_arguments_reach_the_port()
    {
        using var host = new ToolHost();
        Assert.Equal("Class Foo in Ns at Foo.cs:3:14\n    public class Foo", await host.Call("find_symbols", ("query", "Foo"), ("kind", "class"), ("path", "src"), ("include_code", true)));
        Assert.Equal(("class", "src", true), (host.Nav.LastSearch!.Kind, host.Nav.LastSearch.Path, host.Nav.LastSearch.IncludeCode));
        Assert.Equal("A.cs:5:2: new Foo();", await host.Call("find_references", ("qualified_name", "Ns.Foo"), ("within", "src")));
        Assert.Equal("src", host.Nav.LastWithin);
    }

    [Fact]
    public void A_broad_name_does_not_hide_the_others()
    {
        var text = ToolOutput.SymbolSearch([Matches("Get", 4000), new("Nope", 0, 0, [], Distribution.Empty), Matches("Place", 3)], new([]));
        Assert.True(text.Length <= SubAgentLimit, $"{text.Length}");
        Assert.StartsWith("Get: 4000 matches, the best ", text);
        Assert.Contains("In src/Project00/Project00.csproj 100, ", text);
        Assert.Contains("35 more with 3500", text);
        Assert.Contains("\nNo symbols found for 'Nope'.\nPlace: 3 matches\nMethod Place0 in ", text);
        Assert.Contains("Place2(int a)", text);
        Assert.InRange(text.Split("Method Get").Length - 1, 20, 99);
        Assert.DoesNotContain("Get0(int a)", text);   // room for more matches instead of signatures
    }

    [Fact]
    public void Ten_broad_names_share_the_space()
    {
        var text = ToolOutput.SymbolSearch(Enumerable.Range(0, 10).Select(i => Matches($"Name{i}X", 500)).ToList(), new([]));
        Assert.True(text.Length <= SubAgentLimit, $"{text.Length}");
        Assert.All(Enumerable.Range(0, 10), i => Assert.Contains($"Method Name{i}X0 in", text));
    }

    [Fact]
    public void No_match_behind_a_filter_says_where_the_name_exists()
    {
        var text = ToolOutput.SymbolSearch([new("Foo", 0, 2, [], new([new("src/A/A.csproj", 2)], []))], new([], "method", "src/B"));
        Assert.Equal("No symbols found for 'Foo' with kind=method in src/B; without the filter 2: src/A/A.csproj 2", text);
    }

    [Fact]
    public void Source_follows_the_list_with_line_numbers_and_the_offset_to_continue_from()
    {
        var code = new SourceSnippet("src/Orders/Big0.cs", 5, 90, Enumerable.Range(5, 40).Select(i => $"line {i}").ToList());
        var text = ToolOutput.SymbolSearch([new("Big", 1, 1, [Hit("Big", 0, code)], Distribution.Empty)], new([], IncludeCode: true));
        Assert.Contains("\n\nsrc/Orders/Big0.cs:5-90\n5\tline 5\n6\tline 6\n", text);
        Assert.EndsWith("44\tline 44\n[cut: 46 more lines; continue with read_file offset_line=45]", text);
    }

    [Fact]
    public void Source_never_exceeds_the_output_limit()
    {
        var code = new SourceSnippet("src/Big.cs", 1, 40, Enumerable.Repeat(new string('x', 200), 40).ToList());
        var text = ToolOutput.SymbolSearch([new("Big", 100, 100, Enumerable.Range(0, 100).Select(i => Hit("Big", i, i < 5 ? code : null)).ToList(), Distribution.Empty)], new([], IncludeCode: true));
        Assert.True(text.Length <= ToolOutput.MaxChars, $"{text.Length}");
        Assert.DoesNotContain("output truncated", text);
        Assert.Contains("continue with read_file offset_line=", text);
        Assert.True(text.IndexOf("\n1\txxx", StringComparison.Ordinal) < 3000);   // a sub-agent still sees source
    }

    [Fact]
    public void Medium_reference_lists_are_complete_after_a_summary()
    {
        var text = ToolOutput.References(References(100), null);
        Assert.StartsWith("100 references of Shop.Order: src/A/A.csproj 99, src/B/B.csproj 1\nsrc/F00.cs:1:9: var order0", text);
        Assert.Equal(101, text.Split('\n').Length);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(5000)]
    public void Many_references_are_counted_and_sampled(int total)
    {
        var text = ToolOutput.References(References(total), "src");
        Assert.True(text.Length <= SubAgentLimit, $"{text.Length}");
        Assert.StartsWith($"{total} references of Shop.Order in src: src/A/A.csproj {total - 1}, src/B/B.csproj 1\nSample of ", text);
        Assert.All(Enumerable.Range(0, 20), f => Assert.Contains($"\nsrc/F{f:00}.cs:", text));
        Assert.Contains("within=", text);
    }

    [Fact]
    public void No_reference_in_the_place_says_where_they_are()
    {
        var none = new ReferenceList("Shop.Order", 0, 7, [], new([new("src/A/A.csproj", 7)], []));
        Assert.Equal("No references of Shop.Order in src/B; elsewhere 7: src/A/A.csproj 7", ToolOutput.References(none, "src/B"));
    }
}

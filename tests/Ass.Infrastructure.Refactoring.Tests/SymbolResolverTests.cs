using Ass.Application.Models;
using Ass.Infrastructure.Refactoring.Internal;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>
/// Pins what the refactoring resolver returns for a qualified name: which symbol, from which project, which error.
/// Any change to how a name is looked up has to keep every one of these.
/// </summary>
public sealed class SymbolResolverTests
{
    private static readonly TestRoot Root = new("/mem");

    private static Task<Domain.Common.Result<ISymbol>> Resolve(Solution solution, string name, CancellationToken ct = default) =>
        SymbolResolver.ResolveAsync(new OperationContext(new FixedLease(solution), Root), new SymbolRef(null, null, null, name), ct);

    [Fact]
    public async Task Source_type_by_plain_name_comes_from_the_declaring_project_only()
    {
        var solution = ResolverSolution.Create();
        var r = await Resolve(solution, "Lib.Widget");
        Assert.True(r.IsSuccess);
        Assert.Equal("Lib.Widget", r.Value.ToDisplayString());
        Assert.Same((await solution.ProjectNamed("Lib").GetCompilationAsync())!.Assembly, r.Value.ContainingAssembly);
        // App and Other mention "Lib" too; asking them whether they declare it would compile them. The first
        // declaring project answered, so they were never asked.
        Assert.Equal(["Lib"], solution.Compiled());
    }

    [Fact]
    public async Task Metadata_style_nested_name_resolves_to_the_source_type()
    {
        var r = await Resolve(ResolverSolution.Create(), "Lib.Widget+Inner");
        Assert.True(r.IsSuccess);
        Assert.Equal("Lib.Widget.Inner", r.Value.ToDisplayString());
    }

    [Fact]
    public async Task Generic_type_resolves_by_arity_name_only()
    {
        var solution = ResolverSolution.Create();
        var r = await Resolve(solution, "Lib.Box`1");
        Assert.True(r.IsSuccess);
        Assert.Equal("Lib.Box<T>", r.Value.ToDisplayString());
        Assert.Equal("symbol.not_found", (await Resolve(solution, "Lib.Box")).Error!.Code);
    }

    [Fact]
    public async Task Member_resolves_by_qualified_name()
    {
        var r = await Resolve(ResolverSolution.Create(), "Lib.Widget.Run");
        Assert.True(r.IsSuccess);
        Assert.Equal("Lib.Widget.Run()", r.Value.ToDisplayString());
    }

    [Fact]
    public async Task Overloaded_member_is_ambiguous()
    {
        var r = await Resolve(ResolverSolution.Create(), "Lib.Widget.Over");
        Assert.Equal("symbol.ambiguous", r.Error!.Code);
        Assert.Equal("'Lib.Widget.Over' has 2 overloads; use path+line+column.", r.Error.Message);
    }

    [Fact]
    public async Task Metadata_only_type_comes_from_the_first_project_and_stops_there()
    {
        var solution = ResolverSolution.Create();
        var r = await Resolve(solution, "System.Text.StringBuilder");
        Assert.True(r.IsSuccess);
        Assert.Equal("System.Text.StringBuilder", r.Value.ToDisplayString());
        Assert.Equal(["Lib"], solution.Compiled());
        var again = await Resolve(solution, "System.Text.StringBuilder");
        Assert.Same(r.Value, again.Value);
    }

    [Fact]
    public async Task Metadata_only_member_resolves_and_its_overloads_are_ambiguous()
    {
        var solution = ResolverSolution.Create();
        var r = await Resolve(solution, "System.Text.StringBuilder.Clear");
        Assert.True(r.IsSuccess);
        Assert.Equal("System.Text.StringBuilder.Clear()", r.Value.ToDisplayString());
        Assert.Equal("symbol.ambiguous", (await Resolve(solution, "System.Text.StringBuilder.Append")).Error!.Code);
    }

    [Fact]
    public async Task Name_declared_in_two_projects_resolves_to_the_first_project()
    {
        var solution = ResolverSolution.Create();
        var r = await Resolve(solution, "Lib.Dup");
        Assert.True(r.IsSuccess);
        Assert.Equal("Lib", r.Value.ContainingAssembly.Name);
    }

    [Fact]
    public async Task Type_seen_only_through_a_later_project_is_found_there()
    {
        var r = await Resolve(ResolverSolution.Create(), "Lib.Lonely");
        Assert.True(r.IsSuccess);
        Assert.Equal("Other", r.Value.ContainingAssembly.Name);
    }

    [Theory]
    [InlineData("Lib.Nope")]
    [InlineData("Lib.Widget+Nope")]
    [InlineData("Lib.Widget.Nope")]
    [InlineData("Nope`1")]
    public async Task Miss_fails_with_not_found(string name)
    {
        var r = await Resolve(ResolverSolution.Create(), name);
        Assert.Equal("symbol.not_found", r.Error!.Code);
        Assert.Equal("Symbol could not be resolved.", r.Error.Message);
    }

    [Theory]
    [InlineData("Gen.Made")]
    [InlineData("Gen.Made+Nested")]
    public async Task Type_declared_only_by_a_source_generator_resolves(string name)
    {
        // The reason a miss cannot be answered from the declaration index: the index covers documents, and this type
        // is in none. Only the compilation, which runs the generators, knows it.
        var solution = ResolverSolution.Create(new GeneratorReference(new MadeTypeGenerator().AsSourceGenerator()));
        var r = await Resolve(solution, name);
        Assert.True(r.IsSuccess);
        Assert.Equal("Other", r.Value.ContainingAssembly.Name);
    }

    [Fact]
    public async Task Cancelled_lookup_throws_and_compiles_nothing()
    {
        var solution = ResolverSolution.Create();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(solution, "Lib.Widget+Nope", cts.Token));
        Assert.Empty(solution.Compiled());
    }

    [Fact]
    public async Task Miss_asks_every_project_once_and_a_repeat_asks_none()
    {
        var solution = ResolverSolution.Create();
        var first = await Resolve(solution, "Lib.Nope");
        Assert.Equal(["Lib", "App", "Other"], solution.Compiled());
        Assert.Equal(1, SymbolResolver.LookupsIn(solution));

        var second = await Resolve(solution, "Lib.Nope");
        Assert.Equal(first.Error, second.Error);
        Assert.Equal(1, SymbolResolver.LookupsIn(solution));
    }

    [Fact]
    public async Task Repeated_hit_is_answered_without_a_lookup()
    {
        var solution = ResolverSolution.Create();
        var first = await Resolve(solution, "Lib.Widget+Inner");
        var second = await Resolve(solution, "Lib.Widget+Inner");
        Assert.Same(first.Value, second.Value);
        Assert.Equal(1, SymbolResolver.LookupsIn(solution));
    }

    [Fact]
    public async Task Answer_of_one_snapshot_is_not_used_for_the_next()
    {
        var solution = ResolverSolution.Create();
        Assert.Equal("symbol.not_found", (await Resolve(solution, "Lib.Fresh")).Error!.Code);

        var doc = solution.ProjectNamed("Lib").Documents.Single();
        var changed = solution.WithDocumentText(doc.Id, Microsoft.CodeAnalysis.Text.SourceText.From(ResolverSolution.LibSource + "\npublic class Fresh { }\n"));
        var r = await Resolve(changed, "Lib.Fresh");
        Assert.True(r.IsSuccess);
        Assert.Equal("Lib.Fresh", r.Value.ToDisplayString());
        // and the old snapshot still answers as before
        Assert.Equal("symbol.not_found", (await Resolve(solution, "Lib.Fresh")).Error!.Code);
    }

    [Fact]
    public async Task Cancelled_lookup_is_not_remembered()
    {
        var solution = ResolverSolution.Create();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(solution, "Lib.Widget", cts.Token));
        Assert.Equal(0, SymbolResolver.LookupsIn(solution));
        Assert.True((await Resolve(solution, "Lib.Widget")).IsSuccess);
    }

    [Fact]
    public async Task Repeated_ambiguity_is_answered_without_a_lookup()
    {
        var solution = ResolverSolution.Create();
        var first = await Resolve(solution, "Lib.Widget.Over");
        var second = await Resolve(solution, "Lib.Widget.Over");
        Assert.Equal("symbol.ambiguous", second.Error!.Code);
        Assert.Equal(first.Error, second.Error);
        Assert.Equal(1, SymbolResolver.LookupsIn(solution));
    }
}

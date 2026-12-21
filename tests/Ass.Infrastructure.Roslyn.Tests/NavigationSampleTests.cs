using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>How a symbol is found from a position in a file, and what is answered when the position names nothing.</summary>
[Collection(NavigationSample.Collection)]
public sealed class SymbolAtPositionTests(NavigationSample sample)
{
    private readonly RoslynCodeNavigation _nav = sample.Nav;

    [Fact]
    public async Task LineWithoutColumn_TakesTheFirstIdentifierThatIsASymbol()
    {
        // "IShape s = new Circle(2);": IShape comes first
        var line = sample.Find("App/Program.cs", "new Circle").Line;
        var r = await _nav.GoToDefinitionAsync(new SymbolRef("App/Program.cs", line, null, null), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(("IShape", "Interface", "Lib/Shapes.cs"), (r.Value.Name, r.Value.Kind, r.Value.Location!.Path));

        // "return s.Area();": the keyword is skipped, the local is the first symbol; it is defined one line up
        var use = sample.Find("App/Program.cs", "return s.Area()").Line;
        var local = await _nav.GoToDefinitionAsync(new SymbolRef("App/Program.cs", use, null, null), default);
        Assert.Equal(("s", "Local", line), (local.Value.Name, local.Value.Kind, local.Value.Location!.Line));
    }

    [Fact]
    public async Task LineWithoutAnySymbol_Fails_NamingTheLine()
    {
        var brace = sample.Find("App/Program.cs", "{").Line;
        var r = await _nav.GoToDefinitionAsync(new SymbolRef("App/Program.cs", brace, null, null), default);
        Assert.Equal(Domain.Common.Error.Of("symbol.not_found", $"No symbol on App/Program.cs:{brace}."), r.Error);
    }

    [Fact]
    public async Task ColumnThatPointsAtNothing_Fails_NamingThePosition()
    {
        var r = await _nav.GoToDefinitionAsync(new SymbolRef("App/Program.cs", 2, 1, null), default); // the blank line after the usings
        Assert.Equal(Domain.Common.Error.Of("symbol.not_found", "No symbol at App/Program.cs:2:1."), r.Error);
    }

    [Fact]
    public async Task ColumnPastTheEndOfTheLine_IsTakenAsTheEndOfTheLine()
    {
        // "public class Circle : ShapeBase" ends in the base type's name
        var line = sample.Find("Lib/Shapes.cs", "class Circle").Line;
        var r = await _nav.GoToDefinitionAsync(new SymbolRef("Lib/Shapes.cs", line, 5000, null), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal("ShapeBase", r.Value.Name);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(100_000)]
    public async Task LineOutsideTheFile_Fails_WithTheValidRange(int line)
    {
        var r = await _nav.GoToDefinitionAsync(new SymbolRef("Lib/Shapes.cs", line, 1, null), default);
        Assert.Equal("symbol.bad_position", r.Error!.Code);
        Assert.Equal($"Line {line} is out of range (1..{sample.LineCount("Lib/Shapes.cs")}).", r.Error.Message);
    }

    [Theory]
    [InlineData("Lib/NotThere.cs")]
    [InlineData("Lib/Lib.csproj")]
    public async Task FileThatIsNoDocumentOfTheWorkspace_Fails(string path)
    {
        var r = await _nav.GoToDefinitionAsync(new SymbolRef(path, 1, 1, null), default);
        Assert.Equal(Domain.Common.Error.Of("symbol.file_not_in_workspace", $"'{path}' is not part of the loaded workspace."), r.Error);
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData(null, 3, 4, "  ")]
    [InlineData("Lib/Shapes.cs", null, 4, null)] // a path alone does not name a symbol
    public async Task ReferenceThatNamesNothing_Fails_InEveryOperation(string? path, int? line, int? column, string? name)
    {
        var reference = new SymbolRef(path, line, column, name);
        Domain.Common.Error?[] errors =
        [
            (await _nav.GoToDefinitionAsync(reference, default)).Error,
            (await _nav.FindReferencesAsync(reference, default)).Error,
            (await _nav.GetTypeHierarchyAsync(reference, default)).Error,
            (await _nav.FindImplementationsAsync(reference, default)).Error,
            (await _nav.GetCallHierarchyAsync(reference, 1, true, default)).Error,
            (await _nav.GetSymbolDetailsAsync(reference, default)).Error,
        ];
        Assert.All(errors, e => Assert.Equal(Domain.Common.Error.Of("symbol.bad_reference", "Provide either path+line(+column) or a qualified name."), e));
    }

    [Fact]
    public async Task PositionWins_OverAQualifiedNameGivenWithIt()
    {
        var at = sample.At("Lib/Shapes.cs", "ShapeBase : IShape");
        var r = await _nav.GoToDefinitionAsync(at with { QualifiedName = "Lib.Circle" }, default);
        Assert.Equal("ShapeBase", r.Value.Name);
    }

    [Fact]
    public async Task SymbolFromAReferencedAssembly_IsDescribed_WithoutALocation()
    {
        var r = await _nav.GoToDefinitionAsync(NavigationSample.Named("System.Text.StringBuilder"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(("StringBuilder", "Class", "System.Text"), (r.Value.Name, r.Value.Kind, r.Value.ContainingSymbol));
        Assert.Null(r.Value.Location);

        var details = await _nav.GetSymbolDetailsAsync(NavigationSample.Named("System.Text.StringBuilder"), default);
        Assert.Null(details.Value.Location);
        Assert.Equal("System.Text", details.Value.Namespace);
        Assert.False(string.IsNullOrEmpty(details.Value.Assembly));
        Assert.NotEqual("Lib", details.Value.Assembly);
    }
}

/// <summary>Lists have limits; a list that was cut ends with an entry that says how much is missing.</summary>
[Collection(NavigationSample.Collection)]
public sealed class NavigationLimitTests(NavigationSample sample)
{
    private readonly RoslynCodeNavigation _nav = sample.Nav;

    [Fact]
    public async Task FindSymbols_StopsAtTheLimit_AndSaysSo()
    {
        var r = await _nav.FindSymbolsAsync(" Zq ", default); // the query is trimmed
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(Mapping.MaxSymbols + 1, r.Value.Count);
        Assert.Equal(Enumerable.Range(0, Mapping.MaxSymbols).Select(i => $"Zq{i:000}"), r.Value.Take(Mapping.MaxSymbols).Select(s => s.Name));
        var marker = r.Value[^1];
        Assert.Equal(TruncationMarker.Kind, marker.Kind);
        Assert.Equal(TruncationMarker.Message(Mapping.MaxSymbols, NavigationSample.BulkMethods), marker.Signature);
        Assert.Null(marker.Location);
    }

    [Fact]
    public async Task FindSymbols_PutsExactNamesFirst_AndTypesBeforeMembers()
    {
        var r = await _nav.FindSymbolsAsync("tile", default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(
            [("Tile", "Class", "Lib"), ("Tile", "Method", "Lib.TileFactory"), ("TileFactory", "Class", "Lib"), ("TileSize", "Property", "Lib.TileFactory")],
            r.Value.Select(s => (s.Name, s.Kind, s.ContainingSymbol)));
        Assert.Equal("public Tile TileFactory.Tile()", r.Value[1].Signature);
        Assert.DoesNotContain(r.Value, s => s.Kind == TruncationMarker.Kind);
    }

    [Fact]
    public async Task FindReferences_StopsAtTheLimit_AndSaysSo()
    {
        var r = await _nav.FindReferencesAsync(NavigationSample.Named("Lib.Bulk.Hit"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(Mapping.MaxReferences + 1, r.Value.Count);
        Assert.All(r.Value.Take(Mapping.MaxReferences), x =>
        {
            Assert.Equal("Lib/Bulk.cs", x.Location.Path);
            Assert.Matches(@"^public static int Zq\d{3}\(\) => Hit\(\);$", x.LineText); // the whole line, without its indentation
        });
        var marker = r.Value[^1];
        Assert.Equal(new SourceLocation("", 0, 0, 0, 0), marker.Location);
        Assert.Equal(TruncationMarker.Message(Mapping.MaxReferences, NavigationSample.BulkMethods), marker.LineText);
    }

    [Fact]
    public async Task FindReferences_PointsAtTheReferenceItself()
    {
        var r = await _nav.FindReferencesAsync(NavigationSample.Named("Lib.Chain.Level"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        var (line, column) = sample.Find("Lib/Calls.cs", "Level + Level");
        Assert.Equal(
            [new SourceLocation("Lib/Calls.cs", line, column, line, column + 5), new SourceLocation("Lib/Calls.cs", line, column + 8, line, column + 13)],
            r.Value.Select(x => x.Location).OrderBy(l => l.Column));
    }

    [Fact]
    public async Task TypeHierarchy_StopsAtTheLimitOfDerivedTypes_AndSaysSo()
    {
        var r = await _nav.GetTypeHierarchyAsync(NavigationSample.Named("Lib.ZBase"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal("self: ZBase", r.Value[0].Signature);
        var derived = r.Value.Skip(1).Take(Mapping.MaxSymbols).ToList();
        Assert.Equal(Enumerable.Range(0, Mapping.MaxSymbols).Select(i => $"derived: ZDerived{i:000}"), derived.Select(s => s.Signature));
        Assert.Equal(Mapping.TruncatedSymbol(Mapping.MaxSymbols, NavigationSample.DerivedClasses), r.Value[^1]);
        Assert.Equal(Mapping.MaxSymbols + 2, r.Value.Count);
    }

    [Fact]
    public async Task FindImplementations_StopsAtTheLimit_AndSaysSo()
    {
        var r = await _nav.FindImplementationsAsync(NavigationSample.Named("Lib.ZBase"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(Mapping.MaxSymbols + 1, r.Value.Count);
        Assert.Equal("ZDerived000", r.Value[0].Name);
        Assert.Equal(Mapping.TruncatedSymbol(Mapping.MaxSymbols, NavigationSample.DerivedClasses), r.Value[^1]);
    }

    [Fact]
    public async Task TypeMembers_StopAtTheLimit_AndTheTotalSaysHowManyThereAre()
    {
        var r = await _nav.GetTypeMembersAsync("Lib.Bulk", false, false, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(300, r.Value.Members.Count);
        Assert.Equal(NavigationSample.BulkMethods + 1, r.Value.Total); // and Hit()
        Assert.Equal("public static int Bulk.Hit()", r.Value.Members[0].Signature);
        Assert.Equal("public static int Bulk.Zq298()", r.Value.Members[^1].Signature);
    }
}

/// <summary>Base types, interfaces, derived types, implementations and overrides.</summary>
[Collection(NavigationSample.Collection)]
public sealed class InheritanceNavigationTests(NavigationSample sample)
{
    private readonly RoslynCodeNavigation _nav = sample.Nav;

    private static string[] Signatures(IEnumerable<SymbolInfo> symbols) => [.. symbols.Select(s => s.Signature!)];

    [Fact]
    public async Task TypeHierarchy_ListsSelfThenBasesThenInterfaces_NearestFirst()
    {
        var r = await _nav.GetTypeHierarchyAsync(NavigationSample.Named("Lib.Unit"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        // System.Object is left out; a sealed class has nothing derived
        Assert.Equal(["self: Unit", "base: Square", "interface: INamedShape", "interface: IShape"], Signatures(r.Value));
        Assert.All(r.Value, s => Assert.Equal("Lib", s.ContainingSymbol));
        Assert.Equal("Lib/Kinds.cs", r.Value[0].Location!.Path);
    }

    [Fact]
    public async Task TypeHierarchy_OfAMember_IsThatOfItsType()
    {
        var r = await _nav.GetTypeHierarchyAsync(sample.At("Lib/Shapes.cs", "Area() => 3.14"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(["self: Circle", "base: ShapeBase", "interface: IShape"], Signatures(r.Value));
    }

    [Fact]
    public async Task TypeHierarchy_OfAnInterface_ListsDerivedInterfacesAndImplementations_Once()
    {
        var r = await _nav.GetTypeHierarchyAsync(NavigationSample.Named("Lib.IShape"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(["self: IShape", "derived: Circle", "derived: INamedShape", "derived: ShapeBase", "derived: Square", "derived: Unit"], Signatures(r.Value));
    }

    [Fact]
    public async Task TypeHierarchy_OfSomethingThatIsNoTypeAndHasNone_Fails()
    {
        var r = await _nav.GetTypeHierarchyAsync(sample.At("Lib/Shapes.cs", "Lib;"), default); // the namespace
        Assert.Equal(Domain.Common.Error.Of("symbol.not_a_type", "'Lib' is not a type."), r.Error);
    }

    [Fact]
    public async Task FindImplementations_OfAnInterface_ListsImplementingTypesAndDerivedInterfaces_NotItself()
    {
        var r = await _nav.FindImplementationsAsync(NavigationSample.Named("Lib.IShape"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(["Circle", "INamedShape", "ShapeBase", "Square", "Unit"], r.Value.Select(s => s.Name));
        Assert.Equal("Interface", r.Value[1].Kind);
    }

    [Fact]
    public async Task FindImplementations_OfASealedClass_IsEmpty_NotAnError()
    {
        var r = await _nav.FindImplementationsAsync(NavigationSample.Named("Lib.Unit"), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Empty(r.Value);
    }

    [Fact]
    public async Task FindImplementations_OfAVirtualMethod_ListsOverrides_AndOfAnInterfaceProperty_ItsImplementation()
    {
        var overrides = await _nav.FindImplementationsAsync(NavigationSample.Named("Lib.Square.Area"), default);
        Assert.True(overrides.IsSuccess, overrides.Error?.ToString());
        Assert.Equal(("Area", "Lib.Unit"), (Assert.Single(overrides.Value).Name, overrides.Value[0].ContainingSymbol));

        var property = await _nav.FindImplementationsAsync(NavigationSample.Named("Lib.INamedShape.Label"), default);
        Assert.True(property.IsSuccess, property.Error?.ToString());
        Assert.Equal(("Label", "Property", "Lib.Square"), (Assert.Single(property.Value).Name, property.Value[0].Kind, property.Value[0].ContainingSymbol));

        // an override has overrides of its own to look for: none here, and that is an answer
        var leaf = await _nav.FindImplementationsAsync(NavigationSample.Named("Lib.Unit.Area"), default);
        Assert.True(leaf.IsSuccess, leaf.Error?.ToString());
        Assert.Empty(leaf.Value);
    }

    [Theory]
    [InlineData("Lib.Documented.Tag", "'Tag' (Field) cannot have implementations.")]
    [InlineData("Lib.Documented.Count", "'Count' is not an interface, abstract or virtual member, so it has no implementations or overrides.")]
    [InlineData("Lib.Documented.Changed", "'Changed' is not an interface, abstract or virtual member, so it has no implementations or overrides.")]
    public async Task FindImplementations_OfWhatCannotBeOverridden_Fails(string name, string message)
    {
        var r = await _nav.FindImplementationsAsync(NavigationSample.Named(name), default);
        Assert.Equal(Domain.Common.Error.Of("symbol.not_overridable", message), r.Error);
    }
}

/// <summary>Callers and callees: how deep the search goes and what counts as a call.</summary>
[Collection(NavigationSample.Collection)]
public sealed class CallHierarchyDepthTests(NavigationSample sample)
{
    private readonly RoslynCodeNavigation _nav = sample.Nav;

    private static string[] Shape(CallHierarchy h) => [.. h.Entries.Select(e => $"{e.Depth} {e.Direction} {e.Symbol}")];

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(50, 3)]
    public async Task Depth_IsKeptBetweenOneAndThree(int asked, int used)
    {
        // A -> B -> C -> D -> E
        string[] callers = ["1 caller Lib.Chain.D()", "2 caller Lib.Chain.C()", "3 caller Lib.Chain.B()"];
        var up = await _nav.GetCallHierarchyAsync(NavigationSample.Named("Lib.Chain.E"), asked, false, default);
        Assert.True(up.IsSuccess, up.Error?.ToString());
        Assert.Equal(callers.Take(used), Shape(up.Value));
        Assert.Equal("Lib.Chain.E()", up.Value.Root);
        Assert.Equal(used, up.Value.Total);

        string[] callees = ["1 callee Lib.Chain.B()", "2 callee Lib.Chain.C()", "3 callee Lib.Chain.D()"];
        var down = await _nav.GetCallHierarchyAsync(NavigationSample.Named("Lib.Chain.A"), asked, true, default);
        Assert.True(down.IsSuccess, down.Error?.ToString());
        Assert.Equal(callees.Take(used), Shape(down.Value)); // nothing calls A
    }

    [Fact]
    public async Task Callers_ComeBeforeCallees_EachWithTheCallSite()
    {
        var r = await _nav.GetCallHierarchyAsync(NavigationSample.Named("Lib.Chain.C"), 1, true, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(["1 caller Lib.Chain.B()", "1 callee Lib.Chain.D()"], Shape(r.Value));
        var inB = sample.Find("Lib/Calls.cs", "B() => C()");
        Assert.Equal(("Lib/Calls.cs", inB.Line), (r.Value.Entries[0].Location!.Path, r.Value.Entries[0].Location!.Line));
        var inC = sample.Find("Lib/Calls.cs", "C() => D()");
        Assert.Equal(new SourceLocation("Lib/Calls.cs", inC.Line, inC.Column + 7, inC.Line, inC.Column + 10), r.Value.Entries[1].Location);
    }

    [Fact]
    public async Task Callees_AreConstructorsAndMethods_EachOnce_LocalFunctionsSeenThrough()
    {
        var r = await _nav.GetCallHierarchyAsync(NavigationSample.Named("Lib.Calls.Root"), 3, true, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(
        [
            "1 caller Lib.Calls.Root()",            // it calls itself
            "1 callee Lib.Circle.Circle(double)",   // new Circle(1)
            "1 callee Lib.Square.Square()",         // new()
            "1 callee Lib.Calls.Leaf()",            // called twice, listed once
            "1 callee Lib.Calls.Root()",            // the recursion is listed but not followed
            "1 callee Lib.Util.Twice(int)",         // called inside the local function, which itself is not listed
        ], Shape(r.Value));
        Assert.Equal(r.Value.Entries.Count, r.Value.Total);
    }

    [Fact]
    public async Task Property_HasCallers_Too()
    {
        var r = await _nav.GetCallHierarchyAsync(NavigationSample.Named("Lib.Chain.Level"), 1, true, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(["1 caller Lib.Chain.ReadsLevel()"], Shape(r.Value));
        Assert.Equal("Lib.Chain.Level", r.Value.Root);
    }

    [Theory]
    [InlineData("Lib.Documented.Tag", "'Tag' (Field) is not a method or property.")]
    [InlineData("Lib.Documented.Changed", "'Changed' (Event) is not a method or property.")]
    public async Task OtherSymbols_HaveNoCallHierarchy(string name, string message)
    {
        var r = await _nav.GetCallHierarchyAsync(NavigationSample.Named(name), 1, true, default);
        Assert.Equal(Domain.Common.Error.Of("symbol.not_a_method", message), r.Error);
    }
}

/// <summary>What get_symbol_info and get_type_members say about each kind of symbol.</summary>
[Collection(NavigationSample.Collection)]
public sealed class SymbolDescriptionTests(NavigationSample sample)
{
    private readonly RoslynCodeNavigation _nav = sample.Nav;

    private async Task<SymbolDetails> DetailsAsync(string name)
    {
        var r = await _nav.GetSymbolDetailsAsync(NavigationSample.Named(name), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        return r.Value;
    }

    [Theory]
    [InlineData("Lib.Documented", "Class", "sealed")]
    [InlineData("Lib.ShapeBase", "Class", "abstract")]
    [InlineData("Lib.Util", "Class", "static")]
    [InlineData("Lib.Person", "Class", "record")]
    [InlineData("Lib.Point", "Struct", "readonly,record")]   // a struct is not called sealed
    [InlineData("Lib.Color", "Enum", "")]                    // nor is an enum
    [InlineData("Lib.IShape", "Interface", "abstract")]
    [InlineData("Lib.Documented.Max", "Field", "static,const")]
    [InlineData("Lib.Documented.Tag", "Field", "static,readonly")]
    [InlineData("Lib.Documented.WaitAsync", "Method", "async")]
    [InlineData("Lib.Square.Area", "Method", "virtual")]
    [InlineData("Lib.ShapeBase.Area", "Method", "abstract")]
    [InlineData("Lib.Unit.Area", "Method", "override")]
    [InlineData("Lib.Util.Twice", "Method", "static")]
    [InlineData("Lib.Documented.Count", "Property", "")]
    [InlineData("Lib.Documented.Changed", "Event", "")]
    public async Task KindAndModifiers(string name, string kind, string modifiers)
    {
        var d = await DetailsAsync(name);
        Assert.Equal(kind, d.Kind);
        Assert.Equal(modifiers, string.Join(",", d.Modifiers));
    }

    [Theory]
    [InlineData("Lib.Documented", "Wraps a Lib.Circle; never null. Uses fast math.")] // cref, langword and inline elements become plain text
    [InlineData("Lib.Documented.Scale", "Scales by factor.")]                          // paramref gives the parameter's name
    [InlineData("Lib.Documented.Remarked", null)]                                      // documented, but without a summary
    [InlineData("Lib.Documented.Blank", null)]                                         // a summary of nothing but spaces
    [InlineData("Lib.Documented.WaitAsync", null)]                                     // not documented at all
    public async Task Summary_IsThePlainTextOfTheDocComment(string name, string? summary) =>
        Assert.Equal(summary, (await DetailsAsync(name)).Summary);

    [Fact]
    public async Task Summary_IsCutAfter600Characters()
    {
        var summary = (await DetailsAsync("Lib.Documented.Long")).Summary;
        Assert.Equal(NavigationSample.LongSummary[..600] + "...", summary);
    }

    [Fact]
    public async Task Signature_ShowsAccessibilityModifiersTypesAndConstantValues()
    {
        Assert.Equal("public const int Documented.Max = 3", (await DetailsAsync("Lib.Documented.Max")).Signature);
        // Parameter names and default values are part of the signature: the model needs them to write a call.
        Assert.Equal("public double Documented.Scale(double factor = 1.5)", (await DetailsAsync("Lib.Documented.Scale")).Signature);
        Assert.Equal("public abstract double ShapeBase.Area()", (await DetailsAsync("Lib.ShapeBase.Area")).Signature);
        Assert.Equal("public int Documented.Count", (await DetailsAsync("Lib.Documented.Count")).Signature);
        Assert.Equal("public static readonly string Documented.Tag", (await DetailsAsync("Lib.Documented.Tag")).Signature);
    }

    [Fact]
    public async Task Type_IsDescribedWithAttributesNamespaceAndAssembly()
    {
        var d = await DetailsAsync("Lib.Documented");
        Assert.Equal(("Documented", "Public", "Lib", "Lib", null), (d.Name, d.Accessibility, d.Namespace, d.Assembly, d.ContainingType));
        Assert.Equal(["System.ObsoleteAttribute(\"use Circle\")"], d.Attributes);
        Assert.Equal("Lib/Kinds.cs", d.Location!.Path);
        Assert.Equal(sample.Find("Lib/Kinds.cs", "class Documented").Line, d.Location.Line);

        var secret = await DetailsAsync("Lib.Documented._secret");
        Assert.Equal(("Private", "Lib.Documented"), (secret.Accessibility, secret.ContainingType));
        Assert.Empty(secret.Attributes);
    }

    [Fact]
    public async Task NestedType_NamesItsContainer_AndATypeOutsideAnyNamespaceHasNone()
    {
        var nested = await DetailsAsync("Lib.Documented.Nested");
        Assert.Equal(("Lib.Documented", "Lib"), (nested.ContainingType, nested.Namespace));

        var global = await DetailsAsync("NoNamespace");
        Assert.Null(global.Namespace);
        Assert.Null(global.ContainingType);
        Assert.Equal("Lib/Global.cs", global.Location!.Path);
    }

    [Fact]
    public async Task TypeMembers_AreGroupedByKind_ThenByName_WithoutAccessorsAndBackingFields()
    {
        var r = await _nav.GetTypeMembersAsync("Lib.Documented", false, false, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(("Lib.Documented", "Class", "Lib"), (r.Value.TypeName, r.Value.Kind, r.Value.Assembly));
        Assert.Equal(
        [
            "Constructor public Documented.Documented()", // the implicit one counts: it can be called
            "Field public const int Documented.Max = 3",
            "Field public static readonly string Documented.Tag",
            "Property public int Documented.Count",
            "Event public EventHandler? Documented.Changed",
            "Method public void Documented.Blank()",
            "Method public void Documented.Long()",
            "Method public void Documented.Remarked()",
            "Method public double Documented.Scale(double factor = 1.5)",
            "Method public Task Documented.WaitAsync()",
            "NamedType Documented.Nested",
        ], r.Value.Members.Select(m => $"{m.Kind} {m.Signature}"));
        Assert.All(r.Value.Members, m => Assert.Equal(("Public", "Lib.Documented"), (m.Accessibility, m.DeclaringType)));
        Assert.Equal(r.Value.Members.Count, r.Value.Total);

        var all = await _nav.GetTypeMembersAsync("Lib.Documented", false, true, default);
        var secret = Assert.Single(all.Value.Members, m => m.Accessibility == "Private");
        Assert.Equal("Field private int Documented._secret", $"{secret.Kind} {secret.Signature}");
        Assert.Equal(r.Value.Total + 1, all.Value.Total);
    }

    [Fact]
    public async Task TypeMembers_Inherited_ComeFromBaseClasses_WithoutTheirConstructors()
    {
        var own = await _nav.GetTypeMembersAsync("Lib.Unit", false, false, default);
        Assert.Equal(["Constructor", "Method"], own.Value.Members.Select(m => m.Kind));

        var inherited = await _nav.GetTypeMembersAsync("Lib.Unit", true, false, default);
        Assert.True(inherited.IsSuccess, inherited.Error?.ToString());
        Assert.Equal(
        [
            ("Constructor", "Lib.Unit"),
            ("Property", "Lib.Square"),
            ("Method", "Lib.Unit"), ("Method", "Lib.Square"), // Area, declared by both: "public override ..." sorts before "public virtual ..."
        ], inherited.Value.Members.Select(m => (m.Kind, m.DeclaringType)));
    }

    [Fact]
    public async Task TypeMembers_OfAnInterface_Inherited_IncludeItsBaseInterfaces()
    {
        var own = await _nav.GetTypeMembersAsync("Lib.INamedShape", false, false, default);
        Assert.Equal("Interface", own.Value.Kind);
        Assert.Equal(["string INamedShape.Label"], own.Value.Members.Select(m => m.Signature));

        var inherited = await _nav.GetTypeMembersAsync("Lib.INamedShape", true, false, default);
        Assert.Equal([("Property", "Lib.INamedShape"), ("Method", "Lib.IShape")], inherited.Value.Members.Select(m => (m.Kind, m.DeclaringType)));
    }

    [Fact]
    public async Task TypeMembers_OfAMember_Fails()
    {
        var r = await _nav.GetTypeMembersAsync("Lib.Circle.Area", false, false, default);
        Assert.Equal(Domain.Common.Error.Of("symbol.not_a_type", "'Lib.Circle.Area' is not a type."), r.Error);
    }
}

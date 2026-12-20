using Ass.Application.Models;

namespace Ass.Infrastructure.Refactoring.Tests;

public class GeneratorTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private async Task<string> ApplyAsync(Domain.Common.Result<RefactoringPreview> p, string file)
    {
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var before = _f.Read(file);
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.NotEqual(before, _f.Read(file));
        return _f.Read(file);
    }

    private static SymbolRef Q(string name) => new(null, null, null, name);

    // ------------------------------------------------------------ implement interface
    [Fact]
    public async Task ImplementInterface_AddsBaseAndStubs_PreviewIsReadOnly()
    {
        const string src = "using System;\nnamespace N;\npublic interface IShop\n{\n    string Name { get; }\n    int Count(string filter, int max = 5);\n    event EventHandler Changed;\n    T Get<T>(int id) where T : class;\n}\npublic class Shop\n{\n    public string Name => \"x\";\n}\n";
        _f.Write("A.cs", src);
        var p = await _f.Generators.PreviewImplementInterfaceAsync(Q("N.Shop"), "IShop", false, default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Equal(src, _f.Read("A.cs"));
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("public class Shop : IShop", text);
        Assert.Contains("public int Count(string filter, int max = 5)", text);
        Assert.Contains("throw new NotImplementedException();", text);
        Assert.Contains("public event EventHandler Changed;", text);
        Assert.Contains("public T Get<T>(int id) where T : class", text);
    }

    [Fact]
    public async Task ImplementInterface_Explicit_AndGenericInterface()
    {
        _f.Write("A.cs", "using System;\nnamespace N;\npublic class Foo\n{\n}\n");
        var p = await _f.Generators.PreviewImplementInterfaceAsync(Q("N.Foo"), "IComparable<Foo>", true, default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("public class Foo : IComparable<Foo>", text);
    }

    [Fact]
    public async Task ImplementInterface_AlreadyImplemented_Fails()
    {
        _f.Write("A.cs", "namespace N;\npublic interface I { void M(); }\npublic class C : I { public void M() { } }\n");
        var p = await _f.Generators.PreviewImplementInterfaceAsync(Q("N.C"), "I", false, default);
        Assert.True(p.IsFailure);
        Assert.Equal("refactoring.no_changes", p.Error!.Code);
    }

    [Fact]
    public async Task ImplementInterface_UnknownInterface_Fails()
    {
        _f.Write("A.cs", "namespace N;\npublic class C { }\n");
        var p = await _f.Generators.PreviewImplementInterfaceAsync(Q("N.C"), "INope", false, default);
        Assert.True(p.IsFailure);
        Assert.Equal("symbol.not_found", p.Error!.Code);
    }

    // ------------------------------------------------------------ constructor
    [Fact]
    public async Task GenerateConstructor_UsesUninitializedMembers_WithNullChecks()
    {
        _f.Write("A.cs", "using System.Collections.Generic;\nnamespace N;\npublic class Order\n{\n    private readonly string _name;\n    private int _count;\n    private readonly List<int> _items = new();\n\n    public string Title { get; set; }\n    public int Qty { get; }\n    public void Go() { }\n}\n");
        var p = await _f.Generators.PreviewGenerateConstructorAsync(Q("N.Order"), null, true, default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("public Order(string name, int count, string title, int qty)", text);
        Assert.Contains("ArgumentNullException.ThrowIfNull(name);", text.Replace("System.", ""));
        Assert.DoesNotContain("ThrowIfNull(count)", text);
        Assert.Contains("_name = name;", text);
        Assert.DoesNotContain("_items = items", text);
        Assert.True(text.IndexOf("_items", StringComparison.Ordinal) < text.IndexOf("public Order(", StringComparison.Ordinal));
        Assert.True(text.IndexOf("public Order(", StringComparison.Ordinal) < text.IndexOf("public void Go", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateConstructor_ExplicitMembers_AndUnknownMember()
    {
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n    public int A { get; set; }\n    public int B { get; set; }\n}\n");
        var bad = await _f.Generators.PreviewGenerateConstructorAsync(Q("N.C"), ["Z"], false, default);
        Assert.Equal("refactoring.member_not_found", bad.Error!.Code);
        var p = await _f.Generators.PreviewGenerateConstructorAsync(Q("N.C"), ["B"], false, default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("public C(int b)", text);
        Assert.Contains("B = b;", text);
    }

    [Fact]
    public async Task GenerateConstructor_ErrorsThatWereAlreadyThere_DoNotRejectTheResult()
    {
        _f.Write("Broken.cs", "namespace N;\npublic class Broken { int x = \"text\"; }\n");
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n    public int B { get; set; }\n}\n");
        var p = await _f.Generators.PreviewGenerateConstructorAsync(Q("N.C"), ["B"], false, default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("public C(int b)", text);
    }

    [Fact]
    public async Task GenerateConstructor_SameSignatureExists_IsRejected()
    {
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n    public int A { get; set; }\n    public C(int a) { A = a; }\n}\n");
        var p = await _f.Generators.PreviewGenerateConstructorAsync(Q("N.C"), null, false, default);
        Assert.True(p.IsFailure);
        Assert.Equal("refactoring.invalid_result", p.Error!.Code);
    }

    // ------------------------------------------------------------ null checks
    private const string Svc = "using System;\nnamespace N;\npublic class Svc\n{\n    public string Run(string a, int b, string? c, object d)\n    {\n        var x = 1;\n        return a + x;\n    }\n\n    public int Len(string s) => s.Length;\n\n    public void Done(object o)\n    {\n        ArgumentNullException.ThrowIfNull(o);\n    }\n\n    public Svc(IDisposable dep) { }\n}\n";

    [Fact]
    public async Task AddNullChecks_ByLine_GuardsOnlyNonNullableReferences()
    {
        _f.Write("A.cs", Svc.Replace("string? c", "string c").Replace("#", ""));
        var p = await _f.Generators.PreviewAddNullChecksAsync("A.cs", 7, null, null, default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("        ArgumentNullException.ThrowIfNull(a);\n        ArgumentNullException.ThrowIfNull(c);\n        ArgumentNullException.ThrowIfNull(d);\n\n        var x = 1;", text);
        Assert.DoesNotContain("ThrowIfNull(b)", text);
    }

    [Fact]
    public async Task AddNullChecks_ExpressionBody_BecomesBlock()
    {
        _f.Write("A.cs", Svc);
        var p = await _f.Generators.PreviewAddNullChecksAsync("A.cs", null, "Len", null, default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("public int Len(string s)\n    {\n        ArgumentNullException.ThrowIfNull(s);\n\n        return s.Length;\n    }", text);
    }

    [Fact]
    public async Task AddNullChecks_Constructor_ByTypeName()
    {
        _f.Write("A.cs", Svc);
        var p = await _f.Generators.PreviewAddNullChecksAsync("A.cs", null, "Svc", null, default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("ArgumentNullException.ThrowIfNull(dep);", text);
    }

    [Fact]
    public async Task AddNullChecks_AlreadyGuarded_NoChange_AndAmbiguousName()
    {
        _f.Write("A.cs", Svc);
        var done = await _f.Generators.PreviewAddNullChecksAsync("A.cs", null, "Done", null, default);
        Assert.Equal("refactoring.no_changes", done.Error!.Code);
        _f.Write("B.cs", "namespace N;\npublic class T\n{\n    public void M(string a) { }\n    public void M(object a) { }\n}\n");
        var amb = await _f.Generators.PreviewAddNullChecksAsync("B.cs", null, "M", null, default);
        Assert.Equal("symbol.ambiguous", amb.Error!.Code);
        var missing = await _f.Generators.PreviewAddNullChecksAsync("B.cs", 99, null, null, default);
        Assert.True(missing.IsFailure);
    }

    // ------------------------------------------------------------ primary constructor
    [Fact]
    public async Task PrimaryConstructor_ConvertsAssignmentsAndBaseCall()
    {
        _f.Write("A.cs", "namespace N;\npublic class Base(int id) { }\npublic class Svc : Base, System.IDisposable\n{\n    private readonly string _name;\n    public int Count { get; }\n    private int _other;\n\n    public Svc(string name, int count, int id) : base(id)\n    {\n        _name = name;\n        this.Count = count;\n    }\n\n    public void Dispose() { }\n    public string N() => _name + Count + _other;\n}\n");
        var p = await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.Svc"), default);
        var text = await ApplyAsync(p, "A.cs");
        Assert.Contains("public class Svc(string name, int count, int id) : Base(id), System.IDisposable\n{", text);
        Assert.Contains("private readonly string _name = name;", text);
        Assert.Contains("public int Count { get; } = count;", text);
        Assert.Contains("private int _other;", text);
        Assert.DoesNotContain("public Svc(", text);
    }

    [Theory]
    [InlineData("    private readonly string _n;\n    public C(string n) { if (n == null) throw new System.ArgumentNullException(nameof(n)); _n = n; }\n", "not a simple")]
    [InlineData("    private readonly string _n;\n    public C(string n) { _n = n; }\n    public C() : this(\"\") { }\n", "2 constructors")]
    [InlineData("    private readonly string n;\n    public C(string n) { this.n = n; }\n", "shadow")]
    [InlineData("    private string _n;\n    private C(string n) { _n = n; }\n", "not public")]
    [InlineData("    public C() { }\n    public string M() => \"\";\n    private string _n;\n    public C(int q) { }\n", "2 constructors")]
    public async Task PrimaryConstructor_UnsupportedShapes_AreRejectedWithReason(string body, string reason)
    {
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n" + body + "}\n");
        var p = await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.C"), default);
        Assert.True(p.IsFailure);
        Assert.Contains(reason, p.Error!.Message);
    }

    [Fact]
    public async Task PrimaryConstructor_PropertyWithBody_IsRejected()
    {
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n    private int _v;\n    public int V { get => _v; set => _v = value; }\n    public C(int v) { V = v; }\n}\n");
        var p = await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.C"), default);
        Assert.True(p.IsFailure);
        Assert.Contains("not an auto-property", p.Error!.Message);
    }
}

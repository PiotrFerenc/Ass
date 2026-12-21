using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis.CSharp;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>
/// The generators on C# shapes beyond the plain class: generic, nested and struct targets, every kind of interface
/// member, parameter modifiers and defaults, and the cases each generator refuses. Generated code is compiled.
/// </summary>
public class GeneratorShapeTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private static SymbolRef Q(string name) => new(null, null, null, name);

    /// <summary>Applies the preview and returns A.cs; the result has to compile.</summary>
    private async Task<string> ApplyAsync(Result<RefactoringPreview> p)
    {
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        CompileCheck.AssertCompiles(_f);
        return _f.Read("A.cs");
    }

    private async Task AssertRefusedAsync(Task<Result<RefactoringPreview>> preview, string code, string messagePart)
    {
        var before = _f.Read("A.cs");
        var p = await preview;
        Assert.True(p.IsFailure, "expected a refusal");
        Assert.Equal(code, p.Error!.Code);
        Assert.Contains(messagePart, p.Error.Message);
        Assert.Equal(before, _f.Read("A.cs"));
    }

    // ------------------------------------------------------------ implement interface
    private const string Everything =
        "using System;\nnamespace N;\npublic enum Color { Red, Green }\npublic struct Pt { }\npublic interface IBase { void BaseM(); }\n" +
        "public interface IAll : IBase\n{\n" +
        "    string Name { get; set; }\n" +
        "    int Id { get; init; }\n" +
        "    int this[int i, string k] { get; }\n" +
        "    ref int Slot { get; }\n" +
        "    event EventHandler Changed;\n" +
        "    ref readonly int Peek(ref int a, out string b, in long c, params object[] rest);\n" +
        "    void Defaults(string s = \"x\", string n = null, Color c = Color.Green, Pt p = default, char ch = 'q', bool flag = true, long big = 5L, int? maybe = null);\n" +
        "    T Make<T, U>(U @event) where T : struct, IComparable<T> where U : class, IBase, new();\n" +
        "    void NotNull<T>(T v) where T : notnull;\n" +
        "    void Rr(ref readonly int x);\n" +
        "    static int Helper() => 1;\n" +
        "    void Dim() { }\n" +
        "}\n";

    [Fact]
    public async Task ImplementInterface_Implicit_StubsEveryKindOfMember_AndKeepsModifiersDefaultsAndConstraints()
    {
        _f.Write("A.cs", Everything + "public class Impl : IDisposable\n{\n    public void Dispose() { }\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewImplementInterfaceAsync(Q("N.Impl"), "IAll", false, default));

        Assert.Contains("public class Impl : IDisposable, IAll\n{\n    public void Dispose() { }\n\n    public string Name {", text);
        Assert.Contains("    public string Name { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public int Id { get => throw new NotImplementedException(); init => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public int this[int i, string k] { get => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public ref int Slot { get => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public event EventHandler Changed;\n", text);
        Assert.Contains("    public ref readonly int Peek(ref int a, out string b, in long c, params object[] rest) { throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public void Defaults(string s = \"x\", string n = null, Color c = (N.Color)1, Pt p = default, char ch = 'q', bool flag = true, long big = 5, int? maybe = default) { throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public T Make<T, U>(U @event) where T : struct, IComparable<T> where U : class, IBase, new() { throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public void NotNull<T>(T v) where T : notnull { throw new NotImplementedException(); }\n", text);
        Assert.Contains("    public void Rr(ref readonly int x) { throw new NotImplementedException(); }\n", text);
        // the member of the inherited interface comes along; static and default-implemented members need no stub
        Assert.Contains("    public void BaseM() { throw new NotImplementedException(); }\n}\n", text);
        var added = text[text.IndexOf("public class Impl", StringComparison.Ordinal)..];
        Assert.DoesNotContain("Helper", added);
        Assert.DoesNotContain("Dim", added);
    }

    [Fact]
    public async Task ImplementInterface_Explicit_QualifiesEveryMember_WithoutAccessibilityDefaultsOrConstraints()
    {
        _f.Write("A.cs", Everything + "public class Impl\n{\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewImplementInterfaceAsync(Q("N.Impl"), "IAll", true, default));

        Assert.Contains("public class Impl : IAll\n{\n    string IAll.Name { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    int IAll.Id { get => throw new NotImplementedException(); init => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    int IAll.this[int i, string k] { get => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    ref int IAll.Slot { get => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    event EventHandler IAll.Changed { add => throw new NotImplementedException(); remove => throw new NotImplementedException(); }\n", text);
        Assert.Contains("    ref readonly int IAll.Peek(ref int a, out string b, in long c, params object[] rest) { throw new NotImplementedException(); }\n", text);
        Assert.Contains("    void IAll.Defaults(string s, string n, Color c, Pt p, char ch, bool flag, long big, int? maybe) { throw new NotImplementedException(); }\n", text);
        Assert.Contains("    T IAll.Make<T, U>(U @event) { throw new NotImplementedException(); }\n", text);
        Assert.Contains("    void IBase.BaseM() { throw new NotImplementedException(); }\n}\n", text);
        Assert.DoesNotContain("public", text[text.IndexOf("public class Impl", StringComparison.Ordinal)..]["public class Impl".Length..]);
    }

    [Fact]
    public async Task ImplementInterface_ExplicitGenericInterface_ImplementsTheNonGenericBaseToo()
    {
        // both GetEnumerator methods share a signature; explicitly implemented they do not collide
        _f.Write("A.cs", "using System.Collections.Generic;\nnamespace N;\npublic class Impl\n{\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewImplementInterfaceAsync(Q("N.Impl"), "IEnumerable<int>", true, default));
        Assert.Contains("public class Impl : IEnumerable<int>\n{", text);
        Assert.Contains("IEnumerator<int> IEnumerable<int>.GetEnumerator() { throw new System.NotImplementedException(); }", text);
        Assert.Contains("System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { throw new System.NotImplementedException(); }", text);
    }

    [Fact]
    public async Task ImplementInterface_GenericClassWithPrimaryConstructorAndConstraint_BaseListGoesBeforeWhere()
    {
        _f.Write("A.cs", "using System;\nnamespace N;\npublic interface IBox<T> { T Value { get; } }\npublic class Box<T>(T v) where T : class\n{\n    private T _v = v;\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewImplementInterfaceAsync(Q("N.Box`1"), "IBox<T>", false, default));
        Assert.EndsWith("public class Box<T>(T v) : IBox<T> where T : class\n{\n    private T _v = v;\n\n    public T Value { get => throw new NotImplementedException(); }\n}\n", text);
    }

    [Fact]
    public async Task ImplementInterface_AlreadyDeclaredOnAStruct_AddsOnlyTheMissingMember()
    {
        _f.Write("A.cs", "namespace N;\npublic interface I { void A(); void B(); }\npublic struct S : I\n{\n    public void A() { }\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewImplementInterfaceAsync(Q("N.S"), "I", false, default));
        Assert.EndsWith("public struct S : I\n{\n    public void A() { }\n\n    public void B() { throw new System.NotImplementedException(); }\n}\n", text);
    }

    [Fact]
    public async Task ImplementInterface_NestedType_QualifiedInterfaceName_KeepsCommentsAndIndentation()
    {
        _f.Write("A.cs", "namespace N;\npublic class Outer\n{\n    public class Inner\n    {\n        // keep\n        public int X;\n    }\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewImplementInterfaceAsync(Q("N.Outer+Inner"), " System.IDisposable ", false, default));
        Assert.Equal(
            "namespace N;\npublic class Outer\n{\n    public class Inner : System.IDisposable\n    {\n        // keep\n        public int X;\n\n" +
            "        public void Dispose() { throw new System.NotImplementedException(); }\n    }\n}\n", text);
    }

    [Fact]
    public async Task ImplementInterface_TargetGivenByAMemberPosition_UsesTheContainingType_AndKeepsCrlf()
    {
        _f.Write("A.cs", "namespace N;\r\npublic interface I { void M(); }\r\npublic class E\r\n{\r\n    public int Field;\r\n}\r\n");
        var text = await ApplyAsync(await _f.Generators.PreviewImplementInterfaceAsync(new SymbolRef("A.cs", 5, 16, null), "I", false, default));
        Assert.Equal("namespace N;\r\npublic interface I { void M(); }\r\npublic class E : I\r\n{\r\n    public int Field;\r\n\r\n    public void M() { throw new System.NotImplementedException(); }\r\n}\r\n", text);
    }

    [Theory]
    [InlineData("public interface I { static abstract int Make(); }\npublic class C { }\n", "I", "refactoring.unsupported", "static abstract")]
    [InlineData("public class C { }\n", "I<", "refactoring.invalid_name", "not a valid type name")]
    [InlineData("public class Other { }\npublic class C { }\n", "Other", "symbol.not_found", "Interface 'Other' was not found")]
    [InlineData("public interface I { void M(); }\npublic record C(int X) { }\n", "I", "refactoring.unsupported", "Records")]
    [InlineData("public interface I { void M(); }\npublic enum C { A }\n", "I", "refactoring.unsupported", "class or struct")]
    [InlineData("public interface I { void M(); }\npublic static class C { }\n", "I", "refactoring.unsupported", "Static classes")]
    [InlineData("public interface I { void M(); }\npublic partial class C { }\npublic partial class C { }\n", "I", "refactoring.unsupported", "Partial types")]
    [InlineData("public interface I { void M(); }\npublic class C;\n", "I", "refactoring.unsupported", "no body")]
    public async Task ImplementInterface_Refusals(string source, string interfaceName, string code, string messagePart)
    {
        _f.Write("A.cs", "namespace N;\n" + source);
        await AssertRefusedAsync(_f.Generators.PreviewImplementInterfaceAsync(Q("N.C"), interfaceName, false, default), code, messagePart);
    }

    [Fact]
    public async Task ImplementInterface_UnknownTarget_IsNotFound()
    {
        _f.Write("A.cs", "namespace N;\npublic interface I { void M(); }\n");
        await AssertRefusedAsync(_f.Generators.PreviewImplementInterfaceAsync(Q("N.Missing"), "I", false, default), "symbol.not_found", "resolved");
    }

    // ------------------------------------------------------------ constructor
    [Fact]
    public async Task GenerateConstructor_GenericStruct_SkipsConstAndStatic_EscapesKeywords_AndQualifiesClashingNames()
    {
        _f.Write("A.cs", "namespace N;\npublic struct Box<T>\n{\n    private readonly T _value;\n    private int count;\n    private string _class;\n    public const int Max = 3;\n    public static int Shared;\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewGenerateConstructorAsync(Q("N.Box`1"), null, true, default));
        Assert.Equal(
            "namespace N;\npublic struct Box<T>\n{\n    private readonly T _value;\n    private int count;\n    private string _class;\n    public const int Max = 3;\n    public static int Shared;\n\n" +
            "    public Box(T value, int count, string @class)\n    {\n        System.ArgumentNullException.ThrowIfNull(@class);\n        _value = value;\n        this.count = count;\n        _class = @class;\n    }\n}\n", text);
    }

    [Fact]
    public async Task GenerateConstructor_AbstractClassWithPropertiesOnly_IsProtected_GoesFirst_AndTakesOnlyAssignableAutoProperties()
    {
        _f.Write("A.cs", "namespace N;\npublic abstract class Shape\n{\n    /// <summary>Doc.</summary>\n    [System.Obsolete]\n    public string Name { get; }\n    public abstract int Sides { get; }\n" +
                         "    public required int Req { get; set; }\n    public static int S { get; set; }\n    public int Calc => 1;\n    public int Init { get; init; }\n    public void M() { }\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewGenerateConstructorAsync(Q("N.Shape"), null, false, default));
        Assert.StartsWith(
            "namespace N;\npublic abstract class Shape\n{\n    protected Shape(string name, int init)\n    {\n        Name = name;\n        Init = init;\n    }\n\n" +
            "    /// <summary>Doc.</summary>\n    [System.Obsolete]\n    public string Name { get; }\n    public abstract int Sides { get; }\n", text);
    }

    [Fact]
    public async Task GenerateConstructor_NestedClassWithAnotherConstructor_GoesAfterTheFields_NullableIsNotGuarded()
    {
        _f.Write("A.cs", "namespace N;\npublic class Outer\n{\n    private class Inner\n    {\n        private readonly System.Collections.Generic.List<string> _items;\n        private string? _note;\n        public Inner() { }\n    }\n}\n");
        var p = await _f.Generators.PreviewGenerateConstructorAsync(Q("N.Outer+Inner"), null, true, default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        Assert.Equal(
            "namespace N;\npublic class Outer\n{\n    private class Inner\n    {\n        private readonly System.Collections.Generic.List<string> _items;\n        private string? _note;\n\n" +
            "        public Inner(System.Collections.Generic.List<string> items, string? note)\n        {\n            System.ArgumentNullException.ThrowIfNull(items);\n            _items = items;\n            _note = note;\n        }\n" +
            "        public Inner() { }\n    }\n}\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task GenerateConstructor_NamedMembers_MayBeInitialised_AreTrimmedAndDeduplicated_InTheGivenOrder()
    {
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n    public int B { get; set; } = 1;\n    int _a, _c;\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewGenerateConstructorAsync(Q("N.C"), [" _c ", "B", "_c"], false, default));
        Assert.EndsWith("    int _a, _c;\n\n    public C(int c, int b)\n    {\n        _c = c;\n        B = b;\n    }\n}\n", text);
    }

    [Fact]
    public async Task GenerateConstructor_FieldNamedWithUnderscoresOnly_KeepsItsNameAsTheParameter()
    {
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n    private int _;\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewGenerateConstructorAsync(Q("N.C"), null, false, default));
        Assert.EndsWith("    private int _;\n\n    public C(int _)\n    {\n        this._ = _;\n    }\n}\n", text);
    }

    [Theory]
    [InlineData("public class C(int a)\n{\n    public int B { get; set; }\n}\n", "refactoring.unsupported", "primary constructor")]
    [InlineData("public class C\n{\n    public int B { get; set; } = 1;\n    public const int K = 1;\n    public static int S;\n    public int E => 1;\n}\n", "refactoring.no_members", "no uninitialized")]
    [InlineData("public class C\n{\n    private string _name;\n    public string Name { get; set; }\n}\n", "refactoring.name_conflict", "same parameter name")]
    [InlineData("public class Base { public Base(int id) { } }\npublic class C : Base\n{\n    private string _name;\n    public C(int id) : base(id) { }\n}\n", "refactoring.invalid_result", "CS7036")]
    [InlineData("public record C { public int A { get; set; } }\n", "refactoring.unsupported", "Records")]
    [InlineData("public interface C { int A { get; set; } }\n", "refactoring.unsupported", "class or struct")]
    public async Task GenerateConstructor_Refusals(string source, string code, string messagePart)
    {
        _f.Write("A.cs", "namespace N;\n" + source);
        await AssertRefusedAsync(_f.Generators.PreviewGenerateConstructorAsync(Q("N.C"), null, false, default), code, messagePart);
    }

    // ------------------------------------------------------------ null checks
    private const string Svc =
        "namespace N;\npublic abstract class Svc\n{\n" +
        "    public abstract void Abs(string a);\n" +                                                                                         // 4
        "    public void Mods(string a, out string b, ref string c, in string d, params string[] rest) { b = a; }\n" +                         // 5
        "    public void Exp(string a) => System.Console.WriteLine(a);\n" +                                                                    // 6
        "    public Svc(string s) => System.Console.WriteLine(s);\n" +                                                                         // 7
        "    public T Gen<T, U>(T a, U b) where U : class => a;\n" +                                                                           // 8
        "    public void Kw(string @class, string @event)\n    {\n        if (@class is null) throw new System.ArgumentNullException(nameof(@class));\n    }\n" + // 9-12
        "    public void Checked(string a, string b, string c, string d, string e)\n    {\n        _ = a ?? throw new System.Exception();\n        if (null == b) return;\n" +
        "        if (c != null) { }\n        if (d is not null) { }\n        System.ArgumentException.ThrowIfNullOrEmpty(e);\n    }\n" +       // 13-20
        "    public void Empty(object o)\n    {\n    }\n" +                                                                                    // 21-23
        "    public class Nested\n    {\n        public void Exp(object o) { }\n    }\n}\n";                                                   // 24-27

    private async Task<string> NullChecksAsync(int? line, string? method, string? type) =>
        await ApplyAsync(await _f.Generators.PreviewAddNullChecksAsync("A.cs", line, method, type, default));

    [Fact]
    public async Task AddNullChecks_ParameterModifiers_OutIsSkipped_RefInAndParamsAreGuarded()
    {
        _f.Write("A.cs", Svc);
        var text = await NullChecksAsync(5, null, null);
        Assert.Contains(
            "    public void Mods(string a, out string b, ref string c, in string d, params string[] rest)\n    {\n" +
            "        System.ArgumentNullException.ThrowIfNull(a);\n        System.ArgumentNullException.ThrowIfNull(c);\n" +
            "        System.ArgumentNullException.ThrowIfNull(d);\n        System.ArgumentNullException.ThrowIfNull(rest);\n\n        b = a;\n    }\n", text);
        Assert.DoesNotContain("ThrowIfNull(b)", text);
    }

    [Fact]
    public async Task AddNullChecks_ExpressionBodiedVoidMethodAndConstructor_BecomeBlocksWithoutReturn()
    {
        _f.Write("A.cs", Svc);
        // 'Exp' exists in Svc and in Svc.Nested: the type name picks one
        var text = await NullChecksAsync(null, " Exp ", " Svc ");
        Assert.Contains("    public void Exp(string a)\n    {\n        System.ArgumentNullException.ThrowIfNull(a);\n\n        System.Console.WriteLine(a);\n    }\n", text);
        Assert.Contains("        public void Exp(object o) { }\n", text);

        text = await NullChecksAsync(null, "Svc", null);
        Assert.Contains("    public Svc(string s)\n    {\n        System.ArgumentNullException.ThrowIfNull(s);\n\n        System.Console.WriteLine(s);\n    }\n", text);
    }

    [Fact]
    public async Task AddNullChecks_TypeParameters_OnlyThoseConstrainedToClassAreGuarded()
    {
        _f.Write("A.cs", Svc);
        var text = await NullChecksAsync(null, "Gen", null);
        Assert.Contains("    public T Gen<T, U>(T a, U b) where U : class\n    {\n        System.ArgumentNullException.ThrowIfNull(b);\n\n        return a;\n    }\n", text);
        Assert.DoesNotContain("ThrowIfNull(a)", text);
    }

    [Fact]
    public async Task AddNullChecks_KeywordNamedParameters_AreEscaped_AndAnExistingGuardIsNotRepeated()
    {
        _f.Write("A.cs", Svc);
        var text = await NullChecksAsync(null, "Kw", null);
        Assert.Contains("    {\n        System.ArgumentNullException.ThrowIfNull(@event);\n\n        if (@class is null) throw new System.ArgumentNullException(nameof(@class));\n    }\n", text);
        Assert.DoesNotContain("ThrowIfNull(@class)", text);
    }

    [Fact]
    public async Task AddNullChecks_EmptyBody_GetsTheGuardWithoutABlankLine_AndALineInANestedTypePicksItsMethod()
    {
        _f.Write("A.cs", Svc);
        var text = await NullChecksAsync(22, null, null);
        Assert.Contains("    public void Empty(object o)\n    {\n        System.ArgumentNullException.ThrowIfNull(o);\n    }\n", text);

        var line = text.Split('\n').ToList().FindIndex(l => l.Contains("public void Exp(object o) { }", StringComparison.Ordinal)) + 1;
        text = await NullChecksAsync(line, null, null);
        Assert.Contains("        public void Exp(object o)\n        {\n            System.ArgumentNullException.ThrowIfNull(o);\n        }\n", text);
        Assert.Contains("    public void Exp(string a) => System.Console.WriteLine(a);\n", text);
    }

    [Theory]
    [InlineData(null, "Abs", null, "refactoring.unsupported", "no body")]
    [InlineData(null, "Checked", null, "refactoring.no_changes", "already guarded")]
    [InlineData(null, "Exp", null, "symbol.ambiguous", "lines 6, 26")]
    [InlineData(null, "Exp", "Other", "symbol.not_found", "'Exp'")]
    [InlineData(null, "Nope", null, "symbol.not_found", "'Nope'")]
    [InlineData(null, " ", null, "refactoring.invalid_target", "line or a method name")]
    [InlineData(null, null, "Svc", "refactoring.invalid_target", "line or a method name")]
    [InlineData(0, null, null, "symbol.invalid_position", "Line 0")]
    [InlineData(999, null, null, "symbol.invalid_position", "Line 999")]
    [InlineData(1, null, null, "symbol.not_found", "line 1")]
    public async Task AddNullChecks_Refusals(int? line, string? method, string? type, string code, string messagePart)
    {
        _f.Write("A.cs", Svc);
        await AssertRefusedAsync(_f.Generators.PreviewAddNullChecksAsync("A.cs", line, method, type, default), code, messagePart);
    }

    // ------------------------------------------------------------ primary constructor
    [Fact]
    public async Task PrimaryConstructor_GenericClass_KeepsDefaultsDocAndConstraint_InitialisesSeveralVariablesOfOneField()
    {
        _f.Write("A.cs",
            "namespace N;\n/// <summary>Box.</summary>\npublic class Box<T> where T : class\n{\n    private readonly int _a, _b;\n    public T Value { get; private set; }\n\n" +
            "    public Box(T value, int a = 1, int b = 2)\n    {\n        Value = value;\n        _a = a;\n        this._b = b;\n    }\n\n    public int Sum() => _a + _b;\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.Box`1"), default));
        Assert.Equal(
            "namespace N;\n/// <summary>Box.</summary>\npublic class Box<T>(T value, int a = 1, int b = 2) where T : class\n{\n" +
            "    private readonly int _a = a, _b = b;\n    public T Value { get; private set; } = value;\n\n    public int Sum() => _a + _b;\n}\n", text);
    }

    [Fact]
    public async Task PrimaryConstructor_AbstractClassWithProtectedConstructor_IsConverted_DerivedClassStillCompiles()
    {
        _f.Write("A.cs", "namespace N;\npublic abstract class Shape\n{\n    public string Name { get; }\n    protected Shape(string name)\n    {\n        Name = name;\n    }\n}\npublic class Sq : Shape { public Sq() : base(\"sq\") { } }\n");
        var text = await ApplyAsync(await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.Shape"), default));
        Assert.Contains("public abstract class Shape(string name)\n{\n    public string Name { get; } = name;\n}\npublic class Sq : Shape { public Sq() : base(\"sq\") { } }\n", text);
    }

    [Fact]
    public async Task PrimaryConstructor_GenericBaseWithArguments_MovesThemToTheBaseType_UnassignedParametersStay()
    {
        _f.Write("A.cs", "namespace N;\npublic class Base<T>\n{\n    public Base(T id, string n) { }\n}\npublic class C : Base<int>\n{\n    private readonly string _n;\n    public C(string n, int id, int unused) : base(id, n)\n    {\n        _n = n;\n    }\n}\n");
        var text = await ApplyAsync(await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.C"), default));
        Assert.EndsWith("public class C(string n, int id, int unused) : Base<int>(id, n)\n{\n    private readonly string _n = n;\n}\n", text);
    }

    [Fact]
    public async Task PrimaryConstructor_NestedClassInACrlfFile_KeepsLineEndingsAndIndentation()
    {
        _f.Write("A.cs", "namespace N;\r\npublic class Outer\r\n{\r\n    public class Inner\r\n    {\r\n        private readonly int _a;\r\n        public Inner(int a)\r\n        {\r\n            _a = a;\r\n        }\r\n    }\r\n}\r\n");
        var text = await ApplyAsync(await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.Outer+Inner"), default));
        Assert.Equal("namespace N;\r\npublic class Outer\r\n{\r\n    public class Inner(int a)\r\n    {\r\n        private readonly int _a = a;\r\n    }\r\n}\r\n", text);
    }

    [Theory]
    [InlineData("public class C(int a)\n{\n}\n", "already has a primary constructor")]
    [InlineData("public class C\n{\n    static C() { }\n}\n", "no explicit instance constructor")]
    [InlineData("public class C\n{\n    int _a;\n    [System.Obsolete]\n    public C(int a) { _a = a; }\n}\n", "attributes")]
    [InlineData("public class C\n{\n    int _a;\n    /// <summary>x</summary>\n    public C(int a) { _a = a; }\n}\n", "XML documentation comment")]
    [InlineData("public class C\n{\n    int _a;\n    public C(int a) => _a = a;\n}\n", "no block body")]
    [InlineData("public class C\n{\n    int _a;\n    public C(ref int a) { _a = a; }\n}\n", "ref/out/in")]
    [InlineData("public class C\n{\n    int _a;\n    public C(in int a) { _a = a; }\n}\n", "ref/out/in")]
    [InlineData("public class C\n{\n    static int _a;\n    public C(int a) { _a = a; }\n}\n", "line 5 is not an assignment of a constructor parameter")]
    [InlineData("public class B { protected int _a; }\npublic class C : B\n{\n    public C(int a) { _a = a; }\n}\n", "line 5 is not an assignment of a constructor parameter")]
    [InlineData("public class C\n{\n    string _a;\n    public C(string a) { _a = a.Trim(); }\n}\n", "line 5 is not an assignment of a constructor parameter")]
    [InlineData("public class C\n{\n    string _a;\n    public C(string a) { _a = \"x\"; }\n}\n", "line 5 is not an assignment of a constructor parameter")]
    [InlineData("public class C\n{\n    public event System.Action E;\n    public C(System.Action e) { E = e; }\n}\n", "line 5 is not an assignment of a constructor parameter")]
    [InlineData("public class C\n{\n    int _a;\n    public C(int a) { _a += a; }\n}\n", "line 5 is not a simple")]
    [InlineData("public class C\n{\n    int _a;\n    public C(int a, int b) { _a = a; _a = b; }\n}\n", "'_a' is assigned more than once")]
    [InlineData("public class C\n{\n    int _a = 1;\n    public C(int a) { _a = a; }\n}\n", "Field '_a' already has an initializer")]
    [InlineData("public class C\n{\n    public int A { get; } = 1;\n    public C(int a) { A = a; }\n}\n", "Property 'A' already has an initializer")]
    [InlineData("public abstract class C\n{\n    public abstract int A { get; set; }\n    protected C(int a) { A = a; }\n}\n", "Property 'A' cannot be initialised")]
    [InlineData("public abstract class C\n{\n    int _a;\n    protected internal C(int a) { _a = a; }\n}\n", "not public")]
    [InlineData("public class C\n{\n    int _a;\n    protected C(int a) { _a = a; }\n}\n", "not public")]
    [InlineData("public struct C\n{\n    int _a;\n    public C(int a) { _a = a; }\n}\n", "must be a class")]
    [InlineData("public record C\n{\n    int _a;\n    public C(int a) { _a = a; }\n}\n", "Records are not supported")]
    [InlineData("public class Thing { }\npublic class C\n{\n    int _a;\n    public C(int Thing) { _a = Thing; }\n}\n", "'Thing' has the same name as 'N.Thing'")]
    [InlineData("public class C\n{\n    int _a;\n    int Size() => 1;\n    public C(int Size) { _a = Size; }\n}\n", "'Size' has the same name as 'N.C.Size()'")]
    public async Task PrimaryConstructor_Refusals_NameTheReason(string source, string reason)
    {
        _f.Write("A.cs", "namespace N;\n" + source);
        await AssertRefusedAsync(_f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.C"), default), "refactoring.unsupported", reason);
    }

    [Fact]
    public async Task PrimaryConstructor_ProjectOnAnOlderLanguageVersion_IsRefused()
    {
        _f.Workspace.ParseOptions = new CSharpParseOptions(LanguageVersion.CSharp11);
        _f.Write("A.cs", "namespace N;\npublic class C\n{\n    int _a;\n    public C(int a) { _a = a; }\n}\n");
        await AssertRefusedAsync(_f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.C"), default), "refactoring.unsupported", "C# 12");

        _f.Workspace.ParseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var p = await _f.Generators.PreviewConvertToPrimaryConstructorAsync(Q("N.C"), default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Contains("+public class C(int a)", p.Value.Diffs[0].UnifiedDiff);
    }
}

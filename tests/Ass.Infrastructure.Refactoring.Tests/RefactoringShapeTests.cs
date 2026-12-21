using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>
/// Rename, change signature, extract method, organize usings and code fixes on shapes the basic tests do not meet,
/// and the refusal of each. A successful result is compiled; a refusal must leave the files alone.
/// </summary>
public class RefactoringShapeTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private static SymbolRef Q(string name) => new(null, null, null, name);

    private async Task<string> ApplyAsync(Result<RefactoringPreview> p, string file = "A.cs")
    {
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        CompileCheck.AssertCompiles(_f);
        return _f.Read(file);
    }

    private async Task AssertRefusedAsync(Task<Result<RefactoringPreview>> preview, string code, string? messagePart = null)
    {
        var before = _f.Read("A.cs");
        var p = await preview;
        Assert.True(p.IsFailure, "expected a refusal");
        Assert.Equal(code, p.Error!.Code);
        if (messagePart is not null) Assert.Contains(messagePart, p.Error.Message);
        Assert.Equal(before, _f.Read("A.cs"));
    }

    // ------------------------------------------------------------ rename and symbol references
    [Fact]
    public async Task Rename_FieldToTheNameOfAParameter_QualifiesTheFieldWhereItWouldBeShadowed()
    {
        _f.Write("A.cs", "class C\n{\n    int a;\n    int M(int b) => a + b;\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 3, 9, null), "b", default));
        Assert.Equal("class C\n{\n    int b;\n    int M(int b) => this.b + b;\n}\n", text);
    }

    [Fact]
    public async Task Rename_ToAKeyword_EscapesIt_AndAColumnPastTheLineEndStillFindsTheSymbolThere()
    {
        _f.Write("A.cs", "class A { }\nclass Bee\n{\n    A a;\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewRenameAsync(Q("A"), "class", default));
        Assert.Equal("class @class { }\nclass Bee\n{\n    @class a;\n}\n", text);

        text = await ApplyAsync(await _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 2, 500, null), "Wasp", default));
        Assert.Equal("class @class { }\nclass Wasp\n{\n    @class a;\n}\n", text);
    }

    [Fact]
    public async Task SymbolReference_ThatPointsAtNothing_IsRefusedWithItsOwnCode()
    {
        _f.Write("A.cs", "class A { }\n\n");
        async Task<string?> Code(SymbolRef r) => (await _f.Refactoring.PreviewRenameAsync(r, "B", default)).Error?.Code;

        Assert.Equal("symbol.not_found", await Code(new SymbolRef(null, null, null, null)));
        Assert.Equal("symbol.not_found", await Code(new SymbolRef("A.cs", null, null, "  ")));       // a path alone is not a position
        Assert.Equal("symbol.not_found", await Code(new SymbolRef(null, 1, 7, null)));               // nor is a line alone
        Assert.Equal("symbol.not_found", await Code(new SymbolRef("A.cs", 2, 1, null)));             // an empty line
        Assert.Equal("symbol.not_found", await Code(Q("Missing.Type")));
        Assert.Equal("symbol.invalid_position", await Code(new SymbolRef("A.cs", 0, 1, null)));
        Assert.Equal("symbol.invalid_position", await Code(new SymbolRef("A.cs", 99, 1, null)));
        Assert.Equal("file.not_in_workspace", await Code(new SymbolRef("Zzz.cs", 1, 7, null)));
        Assert.Equal("refactoring.invalid_name", (await _f.Refactoring.PreviewRenameAsync(Q("A"), "1B", default)).Error?.Code);
        Assert.Equal("class A { }\n\n", _f.Read("A.cs"));
    }

    // ------------------------------------------------------------ change signature
    [Fact]
    public async Task ChangeSignature_NewParameterInTheMiddle_LaterArgumentsBecomeNamed()
    {
        _f.Write("A.cs", "class C\n{\n    public int F(int a, string b) => a;\n    int G() => F(1, \"x\") + F(b: \"y\", a: 2);\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewChangeSignatureAsync(Q("C.F"), "public int F(int a, bool flag = false, string b = \"\")", default));
        Assert.Contains("    public int F(int a, bool flag = false, string b = \"\") => a;\n", text);
        Assert.Contains("int G() => F(1, b:\"x\") + F(2, b:\"y\");", text.Replace("b: ", "b:"));
    }

    [Fact]
    public async Task ChangeSignature_RemovedParameter_DropsItsArgument_PositionalOrNamed()
    {
        _f.Write("A.cs", "class C\n{\n    public int F(int a, string b) => a;\n    int G() => F(1, \"x\") + F(b: \"y\", a: 2);\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewChangeSignatureAsync(Q("C.F"), "public int F(int a)", default));
        Assert.Equal("class C\n{\n    public int F(int a) => a;\n    int G() => F(1) + F(2);\n}\n", text);
    }

    [Fact]
    public async Task ChangeSignature_RefAndOutArguments_KeepTheirModifiersWhenReordered()
    {
        _f.Write("A.cs", "class C\n{\n    public int F(ref int a, out string b) { b = \"\"; return a; }\n    int G() { var x = 1; return F(ref x, out var s) + F(ref x, out _); }\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewChangeSignatureAsync(Q("C.F"), "public int F(out string b, ref int a)", default));
        Assert.Equal("class C\n{\n    public int F(out string b, ref int a) { b = \"\"; return a; }\n    int G() { var x = 1; return F(out var s, ref x) + F(out _, ref x); }\n}\n", text);
    }

    [Fact]
    public async Task ChangeSignature_GenericMethod_ExplicitTypeArgumentsConditionalAccessAndInferredCallsAreRewritten()
    {
        _f.Write("A.cs", "class C\n{\n    public T F<T>(int a, T b) => b;\n    string G(C c) => c?.F<string>(1, \"x\") + F(2, 3);\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewChangeSignatureAsync(Q("C.F"), "public T F<T>(T b, int a)", default));
        Assert.Equal("class C\n{\n    public T F<T>(T b, int a) => b;\n    string G(C c) => c?.F<string>(\"x\", 1) + F(3, 2);\n}\n", text);
    }

    [Fact]
    public async Task ChangeSignature_StaticMethodCalledThroughItsType_OtherMethodsWithTheSameShapeAreLeftAlone()
    {
        _f.Write("A.cs", "class A\n{\n    public static int S(int a, string b) => a;\n    public int F(int a, string b) => a;\n}\nclass B : A\n{\n    int G() => A.S(1, \"x\") + base.F(2, \"y\");\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewChangeSignatureAsync(Q("A.S"), "public static int S(string b, int a)", default));
        Assert.Equal("class A\n{\n    public static int S(string b, int a) => a;\n    public int F(int a, string b) => a;\n}\nclass B : A\n{\n    int G() => A.S(\"x\", 1) + base.F(2, \"y\");\n}\n", text);
    }

    [Fact]
    public async Task ChangeSignature_ReturnTypeAndNameofReference_NameofIsNoObstacle_UnreferencedMethodOnlyChangesItsDeclaration()
    {
        _f.Write("A.cs", "class C\n{\n    public int F(int a, string b) => a;\n    string N() => nameof(F);\n    long G() => this.F(1, \"x\");\n    public int Lonely(int a, string b) => a;\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewChangeSignatureAsync(Q("C.F"), "public long F(string b, int a)", default));
        Assert.Equal("class C\n{\n    public long F(string b, int a) => a;\n    string N() => nameof(F);\n    long G() => this.F(\"x\", 1);\n    public int Lonely(int a, string b) => a;\n}\n", text);

        // a trailing semicolon in the given signature is tolerated
        text = await ApplyAsync(await _f.Refactoring.PreviewChangeSignatureAsync(Q("C.Lonely"), "public int Lonely(string b, int a);", default));
        Assert.Contains("    public int Lonely(string b, int a) => a;\n", text);
    }

    [Theory]
    [InlineData("C.P", "public int P(int a)", "refactoring.unsupported", "not an ordinary method")]
    [InlineData("C..ctor", "public C(int a, int b = 0)", "refactoring.unsupported", "not an ordinary method")]
    [InlineData("C.F", "public int F(int a", "refactoring.invalid_signature", "could not be parsed")]
    [InlineData("C.F", "int F;", "refactoring.invalid_signature", "could not be parsed")]
    [InlineData("C.F", "public int Other(int a, params int[] rest)", "refactoring.unsupported", "keep the method name")]
    [InlineData("C.F", "public int F(int a, int a)", "refactoring.invalid_signature", "Duplicate parameter names")]
    [InlineData("C.F", "public int F(int a, int extra, params int[] rest)", "refactoring.invalid_signature", "'extra' needs a default value")]
    [InlineData("C.F", "public int F(params int[] rest)", "refactoring.unsupported", "A.cs:6")]          // F(1, 2, 3): more arguments than parameters
    [InlineData("C.H", "public int H(string b, int a)", "refactoring.unsupported", "A.cs:7")]            // H(a: 1, "x"): positional after named
    [InlineData("C.Missing", "public int Missing()", "symbol.not_found", null)]
    public async Task ChangeSignature_Refusals_ChangeNothing(string symbol, string signature, string code, string? messagePart)
    {
        _f.Write("A.cs",
            "class C\n{\n    public int P { get; set; }\n    public C(int a) { }\n    public int F(int a, params int[] rest) => a;\n" +
            "    int G() => F(1, 2, 3);\n    int G2() => H(a: 1, \"x\");\n    public int H(int a, string b) => a;\n}\n");
        var reference = symbol == "C..ctor" ? new SymbolRef("A.cs", 4, 12, null) : Q(symbol);
        await AssertRefusedAsync(_f.Refactoring.PreviewChangeSignatureAsync(reference, signature, default), code, messagePart);
    }

    // ------------------------------------------------------------ extract method
    [Fact]
    public async Task ExtractMethod_FromAStaticMethod_IsStatic_AndAReassignedLocalIsPassedInAndAssignedBack()
    {
        _f.Write("A.cs", "class C\n{\n    static int M(int a)\n    {\n        var x = 0;\n        x = a + x;\n        return x;\n    }\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 6, 6, "Add", default));
        Assert.Equal(
            "class C\n{\n    static int M(int a)\n    {\n        var x = 0;\n        x = Add(a, x);\n        return x;\n    }\n\n" +
            "    private static int Add(int a, int x)\n    {\n        x = a + x;\n        return x;\n    }\n}\n", text);
    }

    [Fact]
    public async Task ExtractMethod_InsideALoopBody_UsesTheLoopVariableAsAnArgument()
    {
        _f.Write("A.cs", "class C\n{\n    static int M(int[] xs)\n    {\n        var sum = 0;\n        foreach (var x in xs)\n        {\n            sum += x;\n        }\n        return sum;\n    }\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 8, 8, "Add", default));
        Assert.Contains("        foreach (var x in xs)\n        {\n            sum = Add(sum, x);\n        }\n", text);
        Assert.Contains("    private static int Add(int sum, int x)\n    {\n        sum += x;\n        return sum;\n    }\n", text);
    }

    [Fact]
    public async Task ExtractMethod_RefParameter_IsReadAndWrittenBackThroughTheResult()
    {
        _f.Write("A.cs", "class C\n{\n    static void M(ref int total)\n    {\n        total = total + 1;\n    }\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 5, 5, "Inc", default));
        Assert.Contains("        total = Inc(total);\n", text);
        Assert.Contains("    private static int Inc(int total)\n    {\n        total = total + 1;\n        return total;\n    }\n", text);
    }

    [Fact]
    public async Task ExtractMethod_ReturnInsideALambda_IsNotAReturnOfTheSelection_AndTheDeclaredTypeIsKept()
    {
        _f.Write("A.cs", "using System;\nclass C\n{\n    static int M(int a)\n    {\n        Func<int, int> f = v => { return v + a; };\n        return f(1);\n    }\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 6, 6, "Make", default));
        Assert.Contains("        var f = Make(a);\n        return f(1);\n", text);
        Assert.Contains("    private static Func<int, int> Make(int a)\n    {\n        Func<int, int> f = v => { return v + a; };\n        return f;\n    }\n", text);
    }

    [Fact]
    public async Task ExtractMethod_NullableAnnotations_SurviveInParameterAndReturnType()
    {
        _f.Write("A.cs", "#nullable enable\nclass C\n{\n    static void M(string? s)\n    {\n        var u = s;\n        System.Console.WriteLine(u);\n    }\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 6, 6, "Init", default));
        Assert.Contains("        var u = Init(s);\n", text);
        Assert.Contains("    private static string? Init(string? s)\n    {\n        var u = s;\n        return u;\n    }\n", text);
    }

    [Fact]
    public async Task ExtractMethod_InACrlfFile_WritesCrlfEverywhere()
    {
        _f.Write("A.cs", "class C\r\n{\r\n    static void M()\r\n    {\r\n        System.Console.WriteLine(1);\r\n        System.Console.WriteLine(2);\r\n    }\r\n}\r\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 5, 5, "One", default));
        Assert.Equal(
            "class C\r\n{\r\n    static void M()\r\n    {\r\n        One();\r\n        System.Console.WriteLine(2);\r\n    }\r\n\r\n" +
            "    private static void One()\r\n    {\r\n        System.Console.WriteLine(1);\r\n    }\r\n}\r\n", text);
    }

    [Fact]
    public async Task ExtractMethod_FromAnIteratorMethod_WorksWhenTheSelectionHasNoYield()
    {
        _f.Write("A.cs", "using System.Collections.Generic;\nclass C\n{\n    static IEnumerable<int> M()\n    {\n        var x = 1;\n        yield return x;\n    }\n}\n");
        var text = await ApplyAsync(await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 6, 6, "One", default));
        Assert.Contains("        var x = One();\n        yield return x;\n", text);
        Assert.Contains("    private static int One()\n    {\n        var x = 1;\n        return x;\n    }\n", text);
    }

    private const string Flow =
        "using System.Collections.Generic;\nusing System.Threading.Tasks;\nclass C\n{\n" +
        "    void Taken() { }\n" +                                                             // 5
        "    C()\n    {\n        System.Console.WriteLine(0);\n    }\n" +                        // 6-9
        "    int P\n    {\n        get\n        {\n            System.Console.WriteLine(0);\n            return 1;\n        }\n    }\n" + // 10-17
        "    async Task<IEnumerable<int>> M(int[] xs)\n    {\n" +                                // 18-19
        "        var x = 1;\n" +                                                                 // 20
        "        var y = 2;\n" +                                                                 // 21
        "        var anon = new { A = 1 };\n" +                                                  // 22
        "        System.Console.WriteLine(anon.A);\n" +                                          // 23
        "        System.Console.WriteLine(\n            x + y);\n" +                             // 24-25
        "        foreach (var v in xs)\n        {\n" +                                           // 26-27
        "            if (v == 0) break;\n" +                                                     // 28
        "            if (v == 1) continue;\n" +                                                  // 29
        "        }\n" +                                                                          // 30
        "        await Task.Yield();\n" +                                                        // 31
        "        if (x == 3) goto done;\n" +                                                     // 32
        "        done: ;\n        return xs;\n" +                                                  // 33-34
        "    }\n" +                                                                              // 35
        "    IEnumerable<int> It()\n    {\n        yield return 1;\n    }\n}\n";                 // 36-39

    [Theory]
    [InlineData(20, 20, "1x", "refactoring.invalid_name", "not a valid identifier")]
    [InlineData(0, 1, "X", "refactoring.invalid_range", "out of bounds")]
    [InlineData(21, 20, "X", "refactoring.invalid_range", "out of bounds")]
    [InlineData(20, 999, "X", "refactoring.invalid_range", "out of bounds")]
    [InlineData(24, 24, "X", "refactoring.invalid_range", "whole statements")]             // half of a two-line statement
    [InlineData(1, 1, "X", "refactoring.invalid_range", "whole statements")]                // a using directive
    [InlineData(8, 8, "X", "refactoring.unsupported", "inside a method")]                   // constructor body
    [InlineData(14, 14, "X", "refactoring.unsupported", "inside a method")]                 // property accessor
    [InlineData(20, 20, "Taken", "refactoring.name_conflict", "'Taken' already exists in 'C'")]
    [InlineData(20, 21, "X", "refactoring.unsupported", "More than one variable")]
    [InlineData(23, 23, "X", "refactoring.unsupported", "Type of 'anon' cannot be expressed")]
    [InlineData(28, 28, "X", "refactoring.unsupported", "return/yield/break/continue/goto/await")]
    [InlineData(29, 29, "X", "refactoring.unsupported", "return/yield/break/continue/goto/await")]
    [InlineData(31, 31, "X", "refactoring.unsupported", "return/yield/break/continue/goto/await")]
    [InlineData(32, 32, "X", "refactoring.unsupported", "return/yield/break/continue/goto/await")]
    [InlineData(34, 34, "X", "refactoring.unsupported", "return/yield/break/continue/goto/await")]
    [InlineData(38, 38, "X", "refactoring.unsupported", "return/yield/break/continue/goto/await")]
    public async Task ExtractMethod_Refusals_ChangeNothing(int start, int end, string name, string code, string messagePart)
    {
        _f.Write("A.cs", Flow);
        await AssertRefusedAsync(_f.Refactoring.PreviewExtractMethodAsync("A.cs", start, end, name, default), code, messagePart);
    }

    // ------------------------------------------------------------ organize usings
    private async Task<string> OrganizeAsync(string source)
    {
        _f.Write("A.cs", source);
        return await ApplyAsync(await _f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default));
    }

    [Fact]
    public async Task OrganizeUsings_NamespacesFirst_ThenStatic_ThenAliases_DuplicatesOnce()
    {
        var text = await OrganizeAsync(
            "using static System.Math;\nusing IO = System.IO;\nusing System.Text;\nusing System;\nusing System.Text;\nusing Con = System.Console;\n\n" +
            "class C { StringBuilder s; object o = Console.Out; double d = Abs(1.0); IO.Stream st; object c = Con.Out; }\n");
        Assert.StartsWith("using System;\nusing System.Text;\nusing static System.Math;\nusing Con = System.Console;\nusing IO = System.IO;\n\nclass C", text);
    }

    [Fact]
    public async Task OrganizeUsings_HeaderComment_StaysAtTheTopWhenTheFirstDirectiveMoves()
    {
        var text = await OrganizeAsync("// Licensed to X.\nusing System.Text;\nusing System.Linq;\nusing System;\n\nclass C { StringBuilder s; object o = Console.Out; }\n");
        Assert.Equal("// Licensed to X.\nusing System;\nusing System.Text;\n\nclass C { StringBuilder s; object o = Console.Out; }\n", text);
    }

    [Fact]
    public async Task OrganizeUsings_InsideAFileScopedNamespace_AreSortedAndPruned()
    {
        var text = await OrganizeAsync("namespace N;\n\nusing System.Text;\nusing System.Linq;\nusing System;\n\nclass C { StringBuilder s; object o = Console.Out; }\n");
        Assert.Equal("namespace N;\n\nusing System;\nusing System.Text;\n\nclass C { StringBuilder s; object o = Console.Out; }\n", text);
    }

    [Fact]
    public async Task OrganizeUsings_InsideBlockNamespaces_EachLevelIsOrganizedOnItsOwn_InACrlfFile()
    {
        var text = await OrganizeAsync(
            ("using System.Linq;\nnamespace N\n{\n    using System.Text;\n    using System.Collections;\n    using System;\n\n    class C { StringBuilder s; object o = Console.Out; }\n" +
             "    namespace Inner\n    {\n        using System.Linq;\n        using System.IO;\n        class D { TextWriter w; }\n    }\n}\n").Replace("\n", "\r\n"));
        Assert.Equal(
            ("namespace N\n{\n    using System;\n    using System.Text;\n\n    class C { StringBuilder s; object o = Console.Out; }\n" +
             "    namespace Inner\n    {\n        using System.IO;\n        class D { TextWriter w; }\n    }\n}\n").Replace("\n", "\r\n"), text);
    }

    [Fact]
    public async Task OrganizeUsings_AlreadyOrganized_OrNoUsingsAtAll_IsNoChanges()
    {
        _f.Write("A.cs", "using System;\nusing System.Text;\n\nclass C { StringBuilder s; object o = Console.Out; }\n");
        await AssertRefusedAsync(_f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default), "refactoring.no_changes");
        _f.Write("A.cs", "class C { }\n");
        await AssertRefusedAsync(_f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default), "refactoring.no_changes");
    }

    // ------------------------------------------------------------ code fixes
    [Fact]
    public async Task CodeFix_DiagnosticOfASyntaxTreeAnalyzer_IsFound_AndTheFirstVariantOfAGroupedFixIsApplied()
    {
        _f.Workspace.Analyzers = [new CommentAnalyzer()];
        _f.Write("A.cs", "class Foo\n{\n    // FIXME later\n    int x;\n}\n");
        var p = await _f.Refactoring.PreviewApplyCodeFixAsync("A.cs", CommentAnalyzer.FixmeId, 3, default);
        var text = await ApplyAsync(p);
        Assert.Equal("class Foo\n{\n    // resolved\n    int x;\n}\n", text);
    }

    [Fact]
    public async Task CodeFix_ProviderThatOffersNothing_LineOutOfRange_AndDiagnosticOnAnotherLine_AreRefused()
    {
        _f.Workspace.Analyzers = [new CommentAnalyzer()];
        _f.Write("A.cs", "class Foo\n{\n    // HACK around it\n    int x;\n}\n");
        await AssertRefusedAsync(_f.Refactoring.PreviewApplyCodeFixAsync("A.cs", CommentAnalyzer.HackId, 3, default), "refactoring.no_codefix", "TST004");
        await AssertRefusedAsync(_f.Refactoring.PreviewApplyCodeFixAsync("A.cs", CommentAnalyzer.HackId, 4, default), "refactoring.no_diagnostic", "line 4");
        await AssertRefusedAsync(_f.Refactoring.PreviewApplyCodeFixAsync("A.cs", CommentAnalyzer.HackId, 0, default), "refactoring.invalid_range");
        await AssertRefusedAsync(_f.Refactoring.PreviewApplyCodeFixAsync("A.cs", CommentAnalyzer.HackId, 99, default), "refactoring.invalid_range");
    }
}

using System.Text;
using Ass.Application.Models;

namespace Ass.Infrastructure.Refactoring.Tests;

public class RefactoringTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    [Fact]
    public async Task Rename_AcrossFiles_PreviewDoesNotTouchDisk_ApplyWrites()
    {
        _f.Write("A.cs", "namespace N;\npublic class Foo\n{\n    public void Bar() { }\n}\n");
        _f.Write("B.cs", "namespace N;\npublic class User\n{\n    public void M() { new Foo().Bar(); }\n}\n");
        var beforeA = _f.Read("A.cs"); var beforeB = _f.Read("B.cs");

        var preview = await _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 4, 17, null), "Baz", default);
        Assert.True(preview.IsSuccess, preview.Error?.ToString());
        Assert.Equal(2, preview.Value.Diffs.Count);
        Assert.Contains(preview.Value.Diffs, d => d.Path == "B.cs" && d.UnifiedDiff.Contains("+    public void M() { new Foo().Baz(); }"));
        Assert.Equal(beforeA, _f.Read("A.cs"));
        Assert.Equal(beforeB, _f.Read("B.cs"));

        var applied = await _f.Refactoring.ApplyAsync(preview.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.Contains("Baz", _f.Read("A.cs"));
        Assert.Contains("Foo().Baz()", _f.Read("B.cs"));
        Assert.Equal(2, _f.Workspace.Notified.Count);
        Assert.False((await _f.Refactoring.ApplyAsync(preview.Value.PreviewId, default)).IsSuccess);
    }

    [Fact]
    public async Task Rename_ByQualifiedName_Works()
    {
        _f.Write("A.cs", "namespace N;\npublic class Foo { }\n");
        var p = await _f.Refactoring.PreviewRenameAsync(new SymbolRef(null, null, null, "N.Foo"), "Qux", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Contains("+public class Qux { }", p.Value.Diffs[0].UnifiedDiff);
    }

    [Fact]
    public async Task Rename_InvalidName_Fails()
    {
        _f.Write("A.cs", "class Foo { }\n");
        var p = await _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 1, 8, null), "1bad", default);
        Assert.Equal("refactoring.invalid_name", p.Error?.Code);
    }

    [Fact]
    public async Task OrganizeUsings_SortsAndRemovesUnused()
    {
        _f.Write("A.cs", "using System.Linq;\nusing System.Collections.Generic;\nusing System;\n\nclass C { List<int> L = new(); }\n");
        var p = await _f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.StartsWith("using System.Collections.Generic;\n\nclass C", _f.Read("A.cs"));
    }

    [Fact]
    public async Task OrganizeUsings_SortsOrdinalSystemFirst()
    {
        _f.Write("A.cs", "using Zeta.X;\nusing System.Collections.Generic;\nusing System;\n\nnamespace Zeta.X { class Z { } }\nclass C { List<int> L = new(); object o = Console.Out; Z z; }\n");
        var p = await _f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        var text = _f.Read("A.cs");
        Assert.True(text.IndexOf("using System;", StringComparison.Ordinal) < text.IndexOf("using System.Collections.Generic;", StringComparison.Ordinal));
        Assert.True(text.IndexOf("using System.Collections.Generic;", StringComparison.Ordinal) < text.IndexOf("using Zeta.X;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExtractMethod_WithParameterAndReturn()
    {
        _f.Write("A.cs",
            "class C\n{\n    int M(int a)\n    {\n        var x = a * 2;\n        var y = x + 1;\n        return y;\n    }\n}\n");
        var p = await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 5, 6, "Compute", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        var text = _f.Read("A.cs");
        Assert.Contains("Compute(a)", text);
        Assert.Contains("private int Compute(int a)", text);
        Assert.Contains("return y;", text);
    }

    [Fact]
    public async Task ExtractMethod_VoidNoArgs()
    {
        _f.Write("A.cs", "class C\n{\n    void M()\n    {\n        System.Console.WriteLine(1);\n        System.Console.WriteLine(2);\n    }\n}\n");
        var p = await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 5, 5, "Print", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Contains("+        Print();", p.Value.Diffs[0].UnifiedDiff);
        Assert.Contains("+    private void Print()", p.Value.Diffs[0].UnifiedDiff);
    }

    [Fact]
    public async Task ExtractMethod_ReturnInside_Fails()
    {
        _f.Write("A.cs", "class C\n{\n    int M()\n    {\n        return 1;\n    }\n}\n");
        var p = await _f.Refactoring.PreviewExtractMethodAsync("A.cs", 5, 5, "X", default);
        Assert.Equal("refactoring.unsupported", p.Error?.Code);
    }

    [Fact]
    public async Task ChangeSignature_ReordersAndUpdatesCallSites()
    {
        _f.Write("A.cs", "class C\n{\n    public int F(int a, string b) => a;\n    void G() { F(1, \"x\"); F(b: \"y\", a: 2); }\n}\n");
        var p = await _f.Refactoring.PreviewChangeSignatureAsync(new SymbolRef("A.cs", 3, 16, null), "public int F(string b, int a)", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        var text = _f.Read("A.cs");
        Assert.Contains("F(string b, int a)", text);
        Assert.Contains("F(\"x\", 1)", text);
        Assert.Contains("F(\"y\", 2)", text);
    }

    [Fact]
    public async Task ChangeSignature_DeclarationAndCallSitesInDifferentFiles_BothAreRewritten()
    {
        _f.Write("A.cs", "public class C\n{\n    public int F(int a, string b) => a;\n}\n");
        _f.Write("B.cs", "class U\n{\n    int M() => new C().F(1, \"x\");\n}\n");
        var p = await _f.Refactoring.PreviewChangeSignatureAsync(new SymbolRef("A.cs", 3, 16, null), "public int F(string b, int a)", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Equal(2, p.Value.Diffs.Count);
        await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.Contains("F(string b, int a)", _f.Read("A.cs"));
        Assert.Contains("F(\"x\", 1)", _f.Read("B.cs"));
    }

    [Fact]
    public async Task ChangeSignature_MethodGroupUse_FailsInsteadOfBreakingTheBuild()
    {
        _f.Write("A.cs", "public class C\n{\n    public int F(int a, string b) => a;\n}\n");
        _f.Write("B.cs", "using System;\nclass U\n{\n    Func<int, string, int> f = new C().F;\n}\n");
        var p = await _f.Refactoring.PreviewChangeSignatureAsync(new SymbolRef("A.cs", 3, 16, null), "public int F(string b, int a)", default);
        Assert.Equal("refactoring.unsupported", p.Error?.Code);
        Assert.Contains("B.cs", p.Error!.Message);
    }

    [Fact]
    public async Task ChangeSignature_ExtensionMethod_IsRejected()
    {
        _f.Write("A.cs", "public static class E\n{\n    public static int F(this string s, int a) => a;\n}\n");
        var p = await _f.Refactoring.PreviewChangeSignatureAsync(new SymbolRef("A.cs", 3, 23, null), "public static int F(this string s, int a, int z = 0)", default);
        Assert.Equal("refactoring.unsupported", p.Error?.Code);
    }

    [Fact]
    public async Task ChangeSignature_NewParamNeedsDefault()
    {
        _f.Write("A.cs", "class C\n{\n    public int F(int a) => a;\n}\n");
        var p = await _f.Refactoring.PreviewChangeSignatureAsync(new SymbolRef("A.cs", 3, 16, null), "public int F(int a, int z)", default);
        Assert.Equal("refactoring.invalid_signature", p.Error?.Code);
    }

    [Fact]
    public async Task Stale_FileChangedAfterPreview_IsRejected()
    {
        var path = _f.Write("A.cs", "class Foo { }\n");
        var p = await _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 1, 8, null), "Bar", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        File.AppendAllText(path, "// edit\n");
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.Equal("refactoring.stale", applied.Error?.Code);
        Assert.DoesNotContain("Bar", _f.Read("A.cs"));
    }

    [Fact]
    public async Task Apply_PreservesBomAndCrlf()
    {
        _f.Write("A.cs", "class Foo\r\n{\r\n}\r\n", new UTF8Encoding(true));
        var p = await _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 1, 8, null), "Bar", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        var bytes = File.ReadAllBytes(Path.Combine(_f.Dir, "A.cs"));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes[3..]);
        Assert.Equal("class Bar\r\n{\r\n}\r\n", text);
    }

    [Fact]
    public async Task A_file_in_another_encoding_keeps_it_and_the_letters_the_rename_does_not_touch()
    {
        var windows1250 = CodePagesEncodingProvider.Instance.GetEncoding(1250)!;
        const string source = "class Foo { string S = \"Zażółć gęślą jaźń\"; }\n";
        var path = _f.Write("A.cs", source, windows1250);
        _f.Workspace.KeepsReportedTexts = true;
        Task<Ass.Domain.Common.Result<RefactoringPreview>> Rename(string name) => _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 1, 8, null), name, default);

        // Roslyn read the file with another code page: refused, and the workspace gets the right text for the next attempt.
        Assert.Equal("refactoring.stale", (await Rename("Bar")).Error?.Code);
        Assert.Equal((path, source), Assert.Single(_f.Workspace.Notified));
        var preview = await Rename("Bar");
        Assert.Contains("Zażółć gęślą jaźń", Assert.Single(preview.Value.Diffs).UnifiedDiff);
        Assert.True((await _f.Refactoring.ApplyAsync(preview.Value.PreviewId, default)).IsSuccess);
        Assert.Equal(windows1250.GetBytes(source.Replace("Foo", "Bar")), File.ReadAllBytes(path));

        // A name with a letter the encoding lacks is refused, not written as '?'.
        var greek = await Rename("Λ");
        var before = File.ReadAllBytes(path);
        Assert.Equal("file.not_encodable", (await _f.Refactoring.ApplyAsync(greek.Value.PreviewId, default)).Error?.Code);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task A_file_in_an_unknown_encoding_is_not_rewritten()
    {
        var path = _f.Write("A.cs", "class Foo { }\n");
        byte[] bytes = [.. Encoding.ASCII.GetBytes("class Foo { } // "), 0xE9, 0x01, (byte)'\n'];
        File.WriteAllBytes(path, bytes);
        var p = await _f.Refactoring.PreviewRenameAsync(new SymbolRef("A.cs", 1, 8, null), "Bar", default);
        Assert.Equal("file.binary", (await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).Error?.Code);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task UnknownPreviewId_Fails()
    {
        var r = await _f.Refactoring.ApplyAsync("nope", default);
        Assert.Equal("refactoring.unknown_preview", r.Error?.Code);
    }

    [Fact]
    public async Task PathOutsideRoot_Fails()
    {
        var p = await _f.Refactoring.PreviewOrganizeUsingsAsync("../evil.cs", default);
        Assert.Equal("path.outside_root", p.Error?.Code);
    }

    [Fact]
    public async Task CodeFix_FromProjectAnalyzer()
    {
        _f.Workspace.Analyzers = [new TestAnalyzer()];
        _f.Write("A.cs", "class Foo { }\n");
        var p = await _f.Refactoring.PreviewApplyCodeFixAsync("A.cs", TestAnalyzer.Id, 1, default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.Contains("Fixed", _f.Read("A.cs"));
    }

    [Fact]
    public async Task CodeFix_SecondUse_FindsTheProviderAgain()
    {
        // The providers of an analyzer assembly are discovered once and reused: a later fix must still find them.
        _f.Workspace.Analyzers = [new TestAnalyzer()];
        foreach (var file in new[] { "A.cs", "B.cs" })
        {
            _f.Write(file, "class Foo" + file[0] + " { }\n");
            var p = await _f.Refactoring.PreviewApplyCodeFixAsync(file, TestAnalyzer.Id, 1, default);
            Assert.True(p.IsSuccess, p.Error?.ToString());
            await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
            Assert.Contains("Fixed", _f.Read(file));
        }
    }

    [Fact]
    public async Task CodeFix_DiagnosticOnAnotherLine_IsNotFound()
    {
        _f.Workspace.Analyzers = [new TestAnalyzer()];
        _f.Write("A.cs", "class Foo { }\nclass Bar { int x; }\n");
        var p = await _f.Refactoring.PreviewApplyCodeFixAsync("A.cs", TestAnalyzer.Id, 2, default);
        Assert.Equal("refactoring.no_diagnostic", p.Error?.Code);
    }

    [Fact]
    public async Task CodeFix_DiagnosticReportedAtCompilationEnd_IsStillFound()
    {
        // Not visible through the line-scoped lookup: only the full pass sees it. Found, but nothing can fix it.
        _f.Workspace.Analyzers = [new CompilationEndAnalyzer()];
        _f.Write("A.cs", "class Foo { }\n");
        var p = await _f.Refactoring.PreviewApplyCodeFixAsync("A.cs", CompilationEndAnalyzer.Id, 1, default);
        Assert.Equal("refactoring.no_codefix", p.Error?.Code);
    }

    [Fact]
    public async Task CodeFix_NoProvider_Fails()
    {
        _f.Write("A.cs", "class Foo { int x = \"s\"; }\n");
        var p = await _f.Refactoring.PreviewApplyCodeFixAsync("A.cs", "CS0029", 1, default);
        Assert.Equal("refactoring.no_codefix", p.Error?.Code);
    }
}

using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>Member edits on every kind of member, on nested and same-named types, and what they refuse.</summary>
public class SyntaxEditorShapeTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private const string Source =
        "namespace N\n{\n" +
        "    public class Order\n    {\n" +
        "        /// <summary>Total.</summary>\n" +
        "        public int Total() => 1;\n" +
        "        public int Id { get; set; }\n" +
        "        private int _a, _b;\n" +
        "        private int _c;\n" +
        "        public event System.Action Changed;\n" +
        "        public event System.Action Custom { add { } remove { } }\n" +
        "        public Order() { }\n" +
        "        public enum Kind { A }\n" +
        "        public delegate void Handler();\n" +
        "        public int this[int i] => i;\n" +
        "        public class Line { public int Total() => 2; }\n" +
        "    }\n\n" +
        "    public class Invoice\n    {\n" +
        "        public int Total() => 3;\n" +
        "        public class Line { }\n" +
        "    }\n" +
        "    public record Rec(int X);\n" +
        "    public class Empty\n    {\n    }\n" +
        "}\n";

    /// <summary>Applies the preview; returns the lines that were removed and the lines that were added.</summary>
    private async Task<(string[] Removed, string[] Added)> ApplyAsync(Result<RefactoringPreview> p)
    {
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var applied = await _f.Syntax.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        CompileCheck.AssertCompiles(_f);
        var before = Source.Split('\n');
        var after = _f.Read("A.cs").Split('\n');
        return (before.Except(after).ToArray(), after.Except(before).ToArray());
    }

    private async Task AssertRefusedAsync(Task<Result<RefactoringPreview>> preview, string code, string messagePart)
    {
        var p = await preview;
        Assert.True(p.IsFailure, "expected a refusal");
        Assert.Equal(code, p.Error!.Code);
        Assert.Contains(messagePart, p.Error.Message);
        Assert.Equal(Source, _f.Read("A.cs"));
    }

    [Fact]
    public async Task Replace_QualifiedByType_PicksThatTypesMember_AndKeepsItsDocCommentWhenTheNewSourceHasNone()
    {
        _f.Write("A.cs", Source);
        var (removed, added) = await ApplyAsync(await _f.Syntax.PreviewReplaceMemberAsync("A.cs", "Order.Total", "\n    public int Total() => 10;", default));
        Assert.Equal(["        public int Total() => 1;"], removed);
        Assert.Equal(["        public int Total() => 10;"], added);
        Assert.Contains("        /// <summary>Total.</summary>\n        public int Total() => 10;\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task Replace_WithSourceThatBringsItsOwnDocComment_UsesIt_AndIndentsAMultiLineBody()
    {
        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewReplaceMemberAsync("A.cs", "Invoice.Total", "/// <summary>New.</summary>\npublic long Total()\n{\n    return 30;\n}", default);
        var (removed, added) = await ApplyAsync(p);
        Assert.Equal(["        public int Total() => 3;"], removed);
        Assert.Equal(["        /// <summary>New.</summary>", "        public long Total()", "        {", "            return 30;", "        }"], added);
        Assert.Contains("    public class Invoice\n    {\n        /// <summary>New.</summary>\n        public long Total()\n        {\n            return 30;\n        }\n        public class Line { }\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task Replace_Property_ByItsPlainName()
    {
        _f.Write("A.cs", Source);
        var (removed, added) = await ApplyAsync(await _f.Syntax.PreviewReplaceMemberAsync("A.cs", "Id", "public long Id { get; init; }", default));
        Assert.Equal(["        public int Id { get; set; }"], removed);
        Assert.Equal(["        public long Id { get; init; }"], added);
    }

    [Theory]
    [InlineData("_c", "        private int _c;")]
    [InlineData("Changed", "        public event System.Action Changed;")]
    [InlineData("Custom", "        public event System.Action Custom { add { } remove { } }")]
    [InlineData("Order", "        public Order() { }")]
    [InlineData("Kind", "        public enum Kind { A }")]
    [InlineData("Handler", "        public delegate void Handler();")]
    [InlineData("Line", "        public class Line { public int Total() => 2; }")]
    public async Task Remove_EveryNamedKindOfMember_RemovesExactlyItsLine(string member, string line)
    {
        _f.Write("A.cs", Source);
        var (removed, added) = await ApplyAsync(await _f.Syntax.PreviewRemoveMemberAsync("A.cs", "Order", member, default));
        Assert.Equal([line], removed);
        Assert.Empty(added);
    }

    [Fact]
    public async Task Remove_MemberWithDocComment_TakesTheCommentAlong_AndANestedTypeIsAddressedByItsQualifiedName()
    {
        _f.Write("A.cs", Source);
        var (removed, added) = await ApplyAsync(await _f.Syntax.PreviewRemoveMemberAsync("A.cs", "Order", "Total", default));
        Assert.Equal(["        /// <summary>Total.</summary>", "        public int Total() => 1;"], removed);
        Assert.Empty(added);

        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewRemoveMemberAsync("A.cs", "Order.Line", "Total", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Syntax.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        Assert.Contains("        public class Line { }\n    }\n\n    public class Invoice", _f.Read("A.cs"));
        Assert.Contains("        public int Total() => 1;\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task Insert_IntoAnEmptyType_AndIntoANestedTypeNamedByItsOuterType()
    {
        _f.Write("A.cs", Source);
        var (removed, added) = await ApplyAsync(await _f.Syntax.PreviewInsertMemberAsync("A.cs", "Empty", "public int X { get; set; }", default));
        Assert.Empty(removed);
        Assert.Equal(["        public int X { get; set; }"], added);
        Assert.Contains("    public class Empty\n    {\n        public int X { get; set; }\n    }\n}\n", _f.Read("A.cs"));

        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewInsertMemberAsync("A.cs", "Invoice.Line", "public int Qty;", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Syntax.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        CompileCheck.AssertCompiles(_f);
        var text = _f.Read("A.cs");
        Assert.Contains("public int Qty;", text[text.IndexOf("public class Invoice", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("public int Qty;", text[..text.IndexOf("public class Invoice", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task Insert_IntoACrlfFile_KeepsCrlf_AndSeparatesTheNewMemberWithABlankLine()
    {
        _f.Write("A.cs", "class C\r\n{\r\n    int A;\r\n}\r\n");
        var p = await _f.Syntax.PreviewInsertMemberAsync("A.cs", "C", "void M()\n{\n}", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Syntax.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        Assert.Equal("class C\r\n{\r\n    int A;\r\n\r\n    void M()\r\n    {\r\n    }\r\n}\r\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task Refusals_NameTheProblem_AndChangeNothing()
    {
        _f.Write("A.cs", Source);
        // which member
        await AssertRefusedAsync(_f.Syntax.PreviewReplaceMemberAsync("A.cs", "Total", "public int Total() => 10;", default), "syntax.ambiguous", "matches 3 declarations");
        await AssertRefusedAsync(_f.Syntax.PreviewReplaceMemberAsync("A.cs", "Nope", "int Nope;", default), "syntax.member_not_found", "'Nope'");
        await AssertRefusedAsync(_f.Syntax.PreviewReplaceMemberAsync("A.cs", "Invoice.Id", "int Id;", default), "syntax.member_not_found", "'Invoice.Id'");
        await AssertRefusedAsync(_f.Syntax.PreviewRemoveMemberAsync("A.cs", "Invoice", "Id", default), "syntax.member_not_found", "'Id'");
        await AssertRefusedAsync(_f.Syntax.PreviewReplaceMemberAsync("A.cs", "_a", "private int _a;", default), "syntax.unsupported", "several variables");
        await AssertRefusedAsync(_f.Syntax.PreviewRemoveMemberAsync("A.cs", "Order", "_b", default), "syntax.unsupported", "several variables");
        // which type
        await AssertRefusedAsync(_f.Syntax.PreviewRemoveMemberAsync("A.cs", "Line", "Total", default), "syntax.ambiguous", "Type 'Line' matches 2 declarations");
        await AssertRefusedAsync(_f.Syntax.PreviewInsertMemberAsync("A.cs", "Line", "int X;", default), "syntax.ambiguous", "Type 'Line' matches 2 declarations");
        await AssertRefusedAsync(_f.Syntax.PreviewRemoveMemberAsync("A.cs", "Nope", "Total", default), "syntax.type_not_found", "'Nope'");
        await AssertRefusedAsync(_f.Syntax.PreviewInsertMemberAsync("A.cs", "Order.Nope", "int X;", default), "syntax.type_not_found", "'Order.Nope'");
        await AssertRefusedAsync(_f.Syntax.PreviewInsertMemberAsync("A.cs", "Rec", "public int Y => 1;", default), "syntax.unsupported", "'Rec' has no body");
        // what source
        await AssertRefusedAsync(_f.Syntax.PreviewReplaceMemberAsync("A.cs", "_c", "", default), "syntax.invalid_source", "could not be parsed");
        await AssertRefusedAsync(_f.Syntax.PreviewReplaceMemberAsync("A.cs", "_c", "private int _c; private int _d;", default), "syntax.invalid_source", "could not be parsed");
        await AssertRefusedAsync(_f.Syntax.PreviewInsertMemberAsync("A.cs", "Empty", "public void M( {", default), "syntax.invalid_source", "could not be parsed");
    }
}

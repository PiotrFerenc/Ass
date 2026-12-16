namespace Ass.Infrastructure.Refactoring.Tests;

public class SyntaxEditorTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private const string Source =
        "namespace N\n{\n    public class C\n    {\n        // keep me\n        public int A() => 1;\n\n        public int B() => 2;\n    }\n}\n";

    [Fact]
    public async Task Replace_Member_PreservesIndentAndNeighbours()
    {
        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewReplaceMemberAsync("A.cs", "B", "public int B() => 42;", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Equal(Source, _f.Read("A.cs"));
        Assert.True((await _f.Syntax.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        var text = _f.Read("A.cs");
        Assert.Contains("        public int B() => 42;", text);
        Assert.Contains("// keep me", text);
        Assert.Contains("public int A() => 1;", text);
    }

    [Fact]
    public async Task Insert_Member_AppendsFormatted()
    {
        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewInsertMemberAsync("A.cs", "C", "public int D() { return 4; }", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        await _f.Syntax.ApplyAsync(p.Value.PreviewId, default);
        var text = _f.Read("A.cs");
        Assert.Contains("        public int D()", text);
        Assert.True(text.IndexOf("D()", StringComparison.Ordinal) > text.IndexOf("B()", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Remove_Member_RemovesIt()
    {
        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewRemoveMemberAsync("A.cs", "C", "B", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        await _f.Syntax.ApplyAsync(p.Value.PreviewId, default);
        var text = _f.Read("A.cs");
        Assert.DoesNotContain("B()", text);
        Assert.Contains("A()", text);
    }

    [Fact]
    public async Task Ambiguous_Overloads_Fail()
    {
        _f.Write("A.cs", "class C { void M() { } void M(int x) { } }\n");
        var p = await _f.Syntax.PreviewRemoveMemberAsync("A.cs", "C", "M", default);
        Assert.Equal("syntax.ambiguous", p.Error?.Code);
    }

    [Fact]
    public async Task InvalidSource_Fails()
    {
        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewReplaceMemberAsync("A.cs", "B", "public int B( =>", default);
        Assert.Equal("syntax.invalid_source", p.Error?.Code);
    }

    [Fact]
    public async Task IdsAreSharedBetweenServices()
    {
        _f.Write("A.cs", Source);
        var p = await _f.Syntax.PreviewRemoveMemberAsync("A.cs", "C", "B", default);
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
    }
}

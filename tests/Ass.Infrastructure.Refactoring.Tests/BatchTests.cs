using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>Several entries in one preview: applied together, or not at all.</summary>
public class BatchTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private async Task ApplyAsync(Result<RefactoringPreview> p)
    {
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
    }

    // ---- members

    [Fact]
    public async Task Member_edits_apply_in_order_across_files_with_one_preview()
    {
        _f.Write("A.cs", "class A\n{\n    int One() => 1;\n\n    int Two() => 2;\n}\n");
        _f.Write("B.cs", "class B\n{\n}\n");
        var p = await _f.Syntax.PreviewEditMembersAsync(
        [
            new("replace", "A.cs", Member: "One", Source: "int One() => 11;"),
            new("remove", "A.cs", "A", "Two"),
            new("insert", "A.cs", "A", Source: "int Three() => 3;"),
            new("replace", "A.cs", "A", "Three", "int Three() => 33;"),   // sees the member inserted before
            new("insert", "B.cs", "B", Source: "int X;"),
        ], default);
        await ApplyAsync(p);
        Assert.Equal(["A.cs", "B.cs"], p.Value.Diffs.Select(d => d.Path));
        var a = _f.Read("A.cs");
        Assert.Contains("    int One() => 11;\n", a);
        Assert.Contains("    int Three() => 33;\n", a);
        Assert.DoesNotContain("Two", a);
        Assert.Contains("    int X;\n", _f.Read("B.cs"));
    }

    [Fact]
    public async Task One_refused_member_edit_refuses_all_and_every_refused_one_is_named()
    {
        _f.Write("A.cs", "class A\n{\n    int One() => 1;\n}\n");
        var p = await _f.Syntax.PreviewEditMembersAsync(
            [new("remove", "A.cs", "A", "One"), new("remove", "A.cs", "A", "One"), new("insert", "Zzz.cs", "Z", Source: "int X;")], default);
        Assert.Equal("refactoring.batch_refused", p.Error?.Code);
        Assert.Contains("2 of 3 entries", p.Error!.Message);
        Assert.Contains("entry 2: [syntax.member_not_found]", p.Error.Message);
        Assert.Contains("entry 3: [file.not_in_workspace]", p.Error.Message);
    }

    [Theory]
    [InlineData("M()", "/*0*/")]
    [InlineData("M(int)", "/*1*/")]
    [InlineData("C.M( string , int )", "/*2*/")]
    [InlineData("M(System.Collections.Generic.Dictionary<string,int>)", "/*3*/")]
    [InlineData("M(ref string)", "/*4*/")]
    [InlineData("M(string)", "/*4*/")]
    [InlineData("M((int, string)[])", "/*5*/")]
    [InlineData("C(int)", "/*6*/")]
    public async Task An_overload_is_picked_by_its_parameter_types(string member, string removed)
    {
        string[] markers = ["/*0*/", "/*1*/", "/*2*/", "/*3*/", "/*4*/", "/*5*/", "/*6*/", "/*7*/"];
        _f.Write("A.cs", """
            class C
            {
                void M() { /*0*/ }
                void M(int x) { /*1*/ }
                void M(string a, int b) { /*2*/ }
                void M(System.Collections.Generic.Dictionary<string, int> d) { /*3*/ }
                void M(ref string s) { /*4*/ }
                void M((int, string)[] t) { /*5*/ }
                C(int x) { /*6*/ }
                C() { /*7*/ }
            }

            """);
        await ApplyAsync(await _f.Syntax.PreviewEditMembersAsync([new("remove", "A.cs", Member: member)], default));
        var text = _f.Read("A.cs");
        Assert.Equal(markers.Where(m => m != removed), markers.Where(text.Contains));
        Assert.Equal("syntax.member_not_found", (await _f.Syntax.PreviewEditMembersAsync([new("remove", "A.cs", Member: "M(long)")], default)).Error?.Code);
    }

    // ---- usings

    [Fact]
    public async Task Usings_of_several_files_are_organized_together_and_clean_files_are_left_out()
    {
        _f.Write("A.cs", "using System.Linq;\nusing System;\n\nclass A { object o = Console.Out; }\n");
        _f.Write("B.cs", "using System.Linq;\n\nclass B { }\n");
        _f.Write("C.cs", "class C { }\n");
        var p = await _f.Refactoring.PreviewOrganizeUsingsAsync(["A.cs", "B.cs", "C.cs", "./A.cs"], default);
        await ApplyAsync(p);
        Assert.Equal(["A.cs", "B.cs"], p.Value.Diffs.Select(d => d.Path));
        Assert.StartsWith("using System;\n\nclass A", _f.Read("A.cs"));
        Assert.DoesNotContain("using", _f.Read("B.cs"));
        Assert.Equal("refactoring.batch_refused", (await _f.Refactoring.PreviewOrganizeUsingsAsync(["A.cs", "Zzz.cs"], default)).Error?.Code);
    }

    [Theory]
    [InlineData(WorkspaceScopeKind.Project, "P/A.cs", "P/Sub/B.cs")]
    [InlineData(WorkspaceScopeKind.Solution, "P/A.cs", "Q/C.cs")]
    public async Task Only_files_of_different_projects_need_the_whole_solution(WorkspaceScopeKind expected, params string[] files)
    {
        _f.Write("P/P.csproj", "<Project/>");
        _f.Write("Q/Q.csproj", "<Project/>");
        foreach (var file in files) _f.Write(file, "using System.Linq;\n\nclass " + Path.GetFileNameWithoutExtension(file) + " { }\n");
        await ApplyAsync(await _f.Refactoring.PreviewOrganizeUsingsAsync(files, default));
        Assert.Equal(expected, _f.Workspace.LastScope!.Kind);
    }

    // ---- types

    [Fact]
    public async Task Several_types_move_to_their_own_files_at_once()
    {
        _f.Write("Models.cs", "// header\nusing System;\n\nnamespace N;\n\npublic class A { public B? B; }\n\npublic class B { }\n\npublic enum E { X }\n");
        var p = await _f.Refactoring.PreviewMoveTypesToFilesAsync("Models.cs", ["B", "E"], default);
        await ApplyAsync(p);
        Assert.Contains("class A", _f.Read("Models.cs"));
        Assert.DoesNotContain("class B", _f.Read("Models.cs"));
        Assert.DoesNotContain("enum E", _f.Read("Models.cs"));
        Assert.Contains("namespace N;\n\npublic class B { }", _f.Read("B.cs"));
        Assert.Contains("namespace N;\n\npublic enum E { X }", _f.Read("E.cs"));
    }

    [Fact]
    public async Task A_type_must_stay_and_a_refused_type_moves_nothing()
    {
        _f.Write("Models.cs", "class A { }\nclass B { }\npartial class P { }\n");
        var refused = await _f.Refactoring.PreviewMoveTypesToFilesAsync("Models.cs", ["A", "P", "Q"], default);
        Assert.Equal("refactoring.batch_refused", refused.Error?.Code);
        Assert.Contains("entry 2: [refactoring.unsupported]", refused.Error!.Message);
        Assert.Contains("entry 3: [refactoring.type_not_found]", refused.Error.Message);
        _f.Write("Two.cs", "class X { }\nclass Y { }\n");
        var all = await _f.Refactoring.PreviewMoveTypesToFilesAsync("Two.cs", ["X", "Y"], default);
        Assert.Equal("refactoring.unsupported", all.Error?.Code);
        Assert.Contains("every type", all.Error!.Message);
    }

    // ---- code fixes

    [Fact]
    public async Task A_code_fix_without_a_line_fixes_every_occurrence_in_the_file_only()
    {
        _f.Workspace.Analyzers = [new OldCommentAnalyzer()];
        _f.Write("A.cs", "// OLD\nclass A\n{\n    // OLD\n    int x; // OLD\n}\n");
        _f.Write("B.cs", "// OLD\nclass B { }\n");
        var p = await _f.Refactoring.PreviewApplyCodeFixAsync("A.cs", OldCommentAnalyzer.Id, null, default);
        await ApplyAsync(p);
        Assert.Contains("3 occurrence(s) found", p.Value.Description);
        Assert.Equal(3, _f.Read("A.cs").Split("// NEWER").Length - 1);
        Assert.DoesNotContain("OLD", _f.Read("A.cs"));
        Assert.Contains("OLD", _f.Read("B.cs"));
    }

    [Fact]
    public async Task A_code_fix_for_a_project_leaves_other_projects_and_build_output_alone()
    {
        _f.Workspace.Analyzers = [new OldCommentAnalyzer()];
        _f.Workspace.MultiProject = true;
        foreach (var file in new[] { "P/A.cs", "P/B.cs", "P/obj/G.cs", "Q/C.cs" }) _f.Write(file, "// OLD\nclass " + Path.GetFileNameWithoutExtension(file) + " { }\n");
        var p = await _f.Refactoring.PreviewApplyCodeFixAsync("P/P.csproj", OldCommentAnalyzer.Id, null, default);
        await ApplyAsync(p);
        Assert.Equal(["P/A.cs", "P/B.cs"], p.Value.Diffs.Select(d => d.Path));
        Assert.Contains("OLD", _f.Read("Q/C.cs"));
        Assert.Equal("file.not_in_workspace", (await _f.Refactoring.PreviewApplyCodeFixAsync("Z/Z.csproj", OldCommentAnalyzer.Id, null, default)).Error?.Code);
    }

    [Theory]
    [InlineData(CommentAnalyzer.FixmeId, "refactoring.no_fix_all")]      // its fix handles one occurrence at a time
    [InlineData(CommentAnalyzer.HackId, "refactoring.no_codefix")]
    [InlineData("TST999", "refactoring.no_diagnostic")]
    public async Task A_fix_that_cannot_be_applied_everywhere_says_why(string id, string code)
    {
        _f.Workspace.Analyzers = [new CommentAnalyzer()];
        _f.Write("A.cs", "// FIXME\n// HACK\nclass A { }\n");
        Assert.Equal(code, (await _f.Refactoring.PreviewApplyCodeFixAsync("A.cs", id, null, default)).Error?.Code);
    }

    // ---- renames

    private static SymbolRename Q(string name, string newName) => new(new SymbolRef(null, null, null, name), newName);

    [Fact]
    public async Task Several_symbols_are_renamed_by_their_current_names_and_positions()
    {
        _f.Write("A.cs", "namespace N;\nclass Foo { public int Count; public void Run(int count) { var local = count; Count = local; } }\nrecord Point(int Px);\n");
        _f.Write("B.cs", "namespace N;\nclass Uses { int x = new Foo().Count + new Point(1).Px; }\n");
        await ApplyAsync(await _f.Refactoring.PreviewRenameAsync(
        [
            Q("N.Foo", "LongerName"),
            Q("N.Foo.Count", "Total"),
            new(new SymbolRef("A.cs", 2, 66, null), "value"),     // the local, behind two names that got longer
            Q("N.Point.Px", "Left"),
        ], default));
        Assert.Equal("namespace N;\nclass LongerName { public int Total; public void Run(int count) { var value = count; Total = value; } }\nrecord Point(int Left);\n", _f.Read("A.cs"));
        Assert.Contains("new LongerName().Total + new Point(1).Left", _f.Read("B.cs"));
    }

    [Fact]
    public async Task Names_can_be_passed_on_but_not_swapped_and_must_not_clash()
    {
        _f.Write("A.cs", "class A { }\nclass B { A? a; }\nclass C { B? b; }\n");
        async Task<string?> Code(params SymbolRename[] r) => (await _f.Refactoring.PreviewRenameAsync(r, default)).Error?.Code;
        Assert.Equal("refactoring.unsupported", await Code(Q("A", "B"), Q("B", "A")));
        Assert.Equal("refactoring.batch_refused", await Code(Q("A", "X"), Q("A", "Y")));
        Assert.Equal("refactoring.batch_refused", await Code(Q("A", "X"), Q("B", "1")));
        Assert.NotNull(await Code(Q("A", "X"), Q("B", "X")));
        await ApplyAsync(await _f.Refactoring.PreviewRenameAsync([Q("A", "B"), Q("B", "D")], default));
        Assert.Equal("class B { }\nclass D { B? a; }\nclass C { D? b; }\n", _f.Read("A.cs"));
    }

    // ---- several previews applied together

    [Fact]
    public async Task Several_previews_are_applied_together_or_not_at_all()
    {
        _f.Write("A.cs", "class A { }\n");
        _f.Write("B.cs", "class B { }\n");
        async Task<string> Insert(string type, string source) => (await _f.Syntax.PreviewEditMembersAsync([new("insert", type + ".cs", type, Source: source)], default)).Value.PreviewId;
        var (a, b, a2) = (await Insert("A", "int X;"), await Insert("B", "int Y;"), await Insert("A", "int Z;"));

        var clash = await _f.Refactoring.ApplyAsync([a, b, a2, "nope"], default);
        Assert.Equal("refactoring.batch_refused", clash.Error?.Code);
        Assert.Contains($"{a2}: [refactoring.conflict] It changes 'A.cs', and so does {a}", clash.Error!.Message);
        Assert.Contains("nope: [refactoring.unknown_preview]", clash.Error.Message);
        Assert.DoesNotContain("int", _f.Read("A.cs") + _f.Read("B.cs"));

        var applied = await _f.Refactoring.ApplyAsync([a, b], default);
        Assert.Equal(["A.cs", "B.cs"], applied.Value.ChangedFiles);
        Assert.Contains("int X;", _f.Read("A.cs"));
        Assert.Contains("int Y;", _f.Read("B.cs"));
        Assert.Equal("refactoring.unknown_preview", (await _f.Refactoring.ApplyAsync([b], default)).Error?.Code);
        Assert.Equal("refactoring.stale", (await _f.Refactoring.ApplyAsync([a2], default)).Error?.Code);
    }
}

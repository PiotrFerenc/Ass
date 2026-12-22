using System.Text;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>preview_move_file: every successful move is compiled again from disk, so a wrong using shows up as an error.</summary>
public class MoveFileTests : IDisposable
{
    private readonly Fixture _f = new();
    public MoveFileTests() { _f.Workspace.MultiProject = true; _f.Workspace.References.Add(("App", "Lib")); }
    public void Dispose() => _f.Dispose();

    private Task<Result<RefactoringPreview>> Preview(string from, string to, string? ns = null) => _f.Refactoring.PreviewMoveFileAsync(from, to, ns, default);

    private async Task<string> Move(string from, string to, string? ns = null)
    {
        var p = await Preview(from, to, ns);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True(File.Exists(Path.Combine(_f.Dir, from)));     // a preview writes nothing
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.False(File.Exists(Path.Combine(_f.Dir, from)));
        await using var lease = await _f.Workspace.AcquireAsync(Ass.Infrastructure.Roslyn.Workspace.WorkspaceScope.WholeSolution, default);
        foreach (var project in lease.Solution.Projects)
            Assert.Empty((await project.GetCompilationAsync())!.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Select(d => d.ToString()));
        return p.Value.Description;
    }

    [Fact]
    public async Task Namespace_usings_and_qualified_names_follow_the_file_across_projects()
    {
        _f.Write("Lib/Models/Order.cs", "// licence\nnamespace Lib.Models;\n\n/// <summary>An order.</summary>\npublic class Order { public Line? L; }\n");
        _f.Write("Lib/Models/Line.cs", "namespace Lib.Models;\npublic class Line { public Order? O; }\n");
        _f.Write("Lib/Root.cs", "namespace Lib;\npublic class Root { Models.Order? o; }\n");
        _f.Write("App/A.cs", "using System;\nusing Lib.Models;\n\nnamespace App;\n/// <see cref=\"Order\"/>\nclass A { Order? o; Line? l; }\n");
        _f.Write("App/B.cs", "using O = Lib.Models.Order;\nnamespace App;\n/// <see cref=\"Lib.Models.Order\"/>\nclass B { O? a; global::Lib.Models.Order? b; Lib.Models.Line? c; }\n");
        _f.Write("App/C.cs", "namespace App;\nclass C { }\n");

        var description = await Move("Lib/Models/Order.cs", "Lib/Sales/Orders/Order.cs");

        Assert.Contains("Namespace 'Lib.Models' becomes 'Lib.Sales.Orders'.", description);
        Assert.Equal("// licence\nusing Lib.Models;\n\nnamespace Lib.Sales.Orders;\n\n/// <summary>An order.</summary>\npublic class Order { public Line? L; }\n", _f.Read("Lib/Sales/Orders/Order.cs"));
        Assert.Equal("using Lib.Sales.Orders;\n\nnamespace Lib.Models;\npublic class Line { public Order? O; }\n", _f.Read("Lib/Models/Line.cs"));
        Assert.Contains("Lib.Sales.Orders.Order? o;", _f.Read("Lib/Root.cs"));
        Assert.StartsWith("using System;\nusing Lib.Models;\nusing Lib.Sales.Orders;\n\nnamespace App;", _f.Read("App/A.cs"));
        Assert.Equal("using O = Lib.Sales.Orders.Order;\nnamespace App;\n/// <see cref=\"Lib.Sales.Orders.Order\"/>\nclass B { O? a; global::Lib.Sales.Orders.Order? b; Lib.Models.Line? c; }\n", _f.Read("App/B.cs"));
        Assert.Equal("namespace App;\nclass C { }\n", _f.Read("App/C.cs"));
    }

    [Fact]
    public async Task Usings_of_a_namespace_that_disappears_are_replaced_or_removed()
    {
        _f.Write("Lib/Old/T.cs", "namespace Lib.Old\n{\n    public static class T { public static int Twice(this int i) => i * 2; }\n}\n");
        _f.Write("App/Uses.cs", "using Lib.Old;\nnamespace App;\nclass Uses { int x = 3.Twice(); }\n");
        _f.Write("App/Unused.cs", "using Lib.Old;\n\nnamespace App;\nclass Unused { }\n");
        _f.Write("App/Both.cs", "using System;\nusing Lib.Old;\nnamespace App;\nclass Both { int x = T.Twice(1); }\n");
        await Move("Lib/Old/T.cs", "Lib/New/T.cs");
        Assert.StartsWith("namespace Lib.New\n{\n", _f.Read("Lib/New/T.cs"));
        Assert.Equal("using Lib.New;\nnamespace App;\nclass Uses { int x = 3.Twice(); }\n", _f.Read("App/Uses.cs"));
        Assert.Equal("namespace App;\nclass Unused { }\n", _f.Read("App/Unused.cs"));
        Assert.StartsWith("using System;\nusing Lib.New;\nnamespace App;", _f.Read("App/Both.cs"));
    }

    [Fact]
    public async Task Global_usings_are_followed()
    {
        _f.Write("Lib/Old/T.cs", "namespace Lib.Old;\npublic class T { }\n");
        _f.Write("App/Globals.cs", "global using Lib.Old;\n");
        _f.Write("App/U.cs", "namespace App;\nclass U { T? t; }\n");
        await Move("Lib/Old/T.cs", "Lib/New/T.cs");
        Assert.Equal("global using Lib.New;\n", _f.Read("App/Globals.cs"));
        Assert.Equal("namespace App;\nclass U { T? t; }\n", _f.Read("App/U.cs"));
    }

    [Fact]
    public async Task Usings_inside_a_namespace_block_and_line_endings_are_kept()
    {
        _f.Write("Lib/A/T.cs", "namespace Lib.A;\r\npublic class T { }\r\n", new UTF8Encoding(true));
        _f.Write("Lib/A/Stay.cs", "namespace Lib.A;\npublic class Stay { }\n");
        _f.Write("App/U.cs", "namespace App\r\n{\r\n    using Lib.A;\r\n    class U { T? t; Stay? s; }\r\n}\r\n");
        await Move("Lib/A/T.cs", "Lib/B/T.cs");
        Assert.Equal("namespace App\r\n{\r\n    using Lib.A;\r\n    using Lib.B;\r\n    class U { T? t; Stay? s; }\r\n}\r\n", _f.Read("App/U.cs"));
        Assert.Equal("namespace Lib.B;\r\npublic class T { }\r\n", _f.Read("Lib/B/T.cs"));
        Assert.Equal(0xEF, File.ReadAllBytes(Path.Combine(_f.Dir, "Lib/B/T.cs"))[0]);
    }

    [Fact]
    public async Task The_moved_file_keeps_seeing_what_its_old_namespace_showed_it()
    {
        _f.Write("Lib/A/B/T.cs", "using System;\nnamespace Lib.A.B;\npublic class T { Mid? m; Top? t; C.Leaf? l; int n = 1.Ext(); }\n");
        _f.Write("Lib/A/Mid.cs", "namespace Lib.A;\npublic class Mid { }\npublic static class X { public static int Ext(this int i) => i; }\n");
        _f.Write("Lib/Top.cs", "namespace Lib;\npublic class Top { }\n");
        _f.Write("Lib/A/C/Leaf.cs", "namespace Lib.A.C;\npublic class Leaf { }\n");
        await Move("Lib/A/B/T.cs", "Lib/Z/T.cs");
        Assert.Equal("using System;\nusing Lib.A;\nnamespace Lib.Z;\npublic class T { Mid? m; Top? t; Lib.A.C.Leaf? l; int n = 1.Ext(); }\n", _f.Read("Lib/Z/T.cs"));
    }

    [Fact]
    public async Task A_namespace_that_does_not_follow_the_folders_is_kept_unless_one_is_given()
    {
        _f.Write("Lib/Files/T.cs", "namespace Lib;\npublic class T { }\n");
        _f.Write("Lib/plain.cs", "class Plain { }\n");
        Assert.Contains("does not follow the folders", await Move("Lib/Files/T.cs", "Lib/Other/T.cs"));
        Assert.Equal("namespace Lib;\npublic class T { }\n", _f.Read("Lib/Other/T.cs"));
        await Move("Lib/Other/T.cs", "Lib/Third/T2.cs", "Lib.Custom");
        Assert.StartsWith("namespace Lib.Custom;", _f.Read("Lib/Third/T2.cs"));
        Assert.Contains("no namespace", await Move("Lib/plain.cs", "Lib/Sub/plain.cs"));
    }

    [Fact]
    public async Task Refuses_what_it_cannot_do_safely()
    {
        _f.Write("Lib/A/T.cs", "namespace Lib.A;\npublic class T { }\n");
        _f.Write("Lib/A/P1.cs", "namespace Lib.A;\npublic partial class P { }\n");
        _f.Write("Lib/A/P2.cs", "namespace Lib.A;\npublic partial class P { }\n");
        _f.Write("Lib/A/Two.cs", "namespace Lib.A { class Q { } }\nnamespace Lib.C { class R { } }\n");
        _f.Write("Lib/B/Other.cs", "namespace Lib.B;\npublic class T { }\n");
        _f.Write("App/X.cs", "namespace App;\nclass X { }\n");
        async Task Fails(string code, string from, string to, string? ns = null) => Assert.Equal(code, (await Preview(from, to, ns)).Error?.Code);
        await Fails("refactoring.name_conflict", "Lib/A/T.cs", "Lib/B/T.cs");
        await Fails("refactoring.unsupported", "Lib/A/P1.cs", "Lib/B/P1.cs");
        await Fails("refactoring.unsupported", "Lib/A/Two.cs", "Lib/B/Two.cs");
        await Fails("refactoring.unsupported", "Lib/A/T.cs", "App/T.cs");
        await Fails("refactoring.unsupported", "Lib/A/T.cs", "Lib/obj/T.cs");
        await Fails("refactoring.unsupported", "Lib/A/T.cs", "Lib/B/T.txt");
        await Fails("refactoring.target_exists", "Lib/A/T.cs", "Lib/B");
        await Fails("refactoring.target_exists", "Lib/A/T.cs", "Lib/B/Other.cs");
        await Fails("refactoring.no_changes", "Lib/A/T.cs", "Lib/A/T.cs");
        await Fails("refactoring.invalid_name", "Lib/A/T.cs", "Lib/D/T.cs", "Lib.class");
        await Fails("path.outside_root", "Lib/A/T.cs", "../T.cs");
        await Fails("file.not_in_workspace", "Lib/A/None.cs", "Lib/B/None.cs");
    }

    [Fact]
    public async Task Refuses_when_a_name_would_silently_mean_something_else()
    {
        // In Lib.B the simple name Helper is Lib.B.Helper: the code would still compile, with another class behind it.
        _f.Write("Lib/A/T.cs", "namespace Lib.A;\npublic class T { public int V = Helper.V; }\n");
        _f.Write("Lib/A/Helper.cs", "namespace Lib.A;\npublic static class Helper { public static int V = 1; }\n");
        _f.Write("Lib/B/Helper.cs", "namespace Lib.B;\npublic static class Helper { public static int V = 2; }\n");
        var r = await Preview("Lib/A/T.cs", "Lib/B/T.cs");
        Assert.Equal("refactoring.invalid_result", r.Error?.Code);
        Assert.Contains("refer to something else", r.Error!.Message);
    }

    [Fact]
    public async Task A_preview_is_stale_when_the_file_changed()
    {
        _f.Write("Lib/A/T.cs", "namespace Lib.A;\npublic class T { }\n");
        var p = await Preview("Lib/A/T.cs", "Lib/B/T.cs");
        _f.Write("Lib/A/T.cs", "namespace Lib.A;\npublic class T { int x; }\n");
        Assert.Equal("refactoring.stale", (await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).Error?.Code);
        Assert.False(Directory.Exists(Path.Combine(_f.Dir, "Lib/B")));
    }
}

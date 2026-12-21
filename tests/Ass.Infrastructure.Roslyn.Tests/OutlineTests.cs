using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// The outline is built from syntax alone. These tests pin which declarations it shows, under which kind and name,
/// and that it never asks for the workspace.
/// </summary>
public sealed class OutlineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ass-outline-" + Guid.NewGuid().ToString("N"));
    private readonly StubWorkspace _ws = new(new InvalidOperationException("the outline must not load the workspace"));
    private readonly RoslynCodeNavigation _nav;

    public OutlineTests()
    {
        Directory.CreateDirectory(_dir);
        _nav = new RoslynCodeNavigation(_ws, new TestRoot(_dir), NullLogger<RoslynCodeNavigation>.Instance);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<IReadOnlyList<OutlineNode>> OutlineAsync(string source)
    {
        File.WriteAllText(Path.Combine(_dir, "Code.cs"), source);
        var r = await _nav.GetOutlineAsync("Code.cs", default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(0, _ws.Acquired);
        return r.Value;
    }

    [Fact]
    public async Task Declarations_carry_their_last_line_so_coverage_can_be_attributed_to_them()
    {
        var nodes = await OutlineAsync("""
            namespace N;

            /// <summary>Doc comments are not part of the span.</summary>
            public class C(int seed)
            {
                private readonly int _seed = seed;

                [Obsolete]
                public int Twice(int x)
                {
                    return x * 2;
                }

                public int Seed => _seed;

                public int Slow
                {
                    get { return _seed; }
                }

                public C() : this(0)
                {
                }
            }
            """);

        var type = Assert.Single(Assert.Single(nodes).Children);
        Assert.Equal(("C", 4, 26), (type.Name, type.Line, type.EndLine));
        Assert.Equal(
        [
            ("Field _seed", 6, 6),
            ("Method Twice(int)", 8, 12),      // starts at its attribute, ends at the closing brace
            ("Property Seed", 14, 14),
            ("Property Slow", 16, 19),
            ("Constructor C()", 21, 23),
        ], type.Children.Select(c => ($"{c.Kind} {c.Name}", c.Line, c.EndLine)));

        // The application's gap finder on a real outline: lines 11 and 18 are inside members, line 6 is the type's own code.
        var file = new Ass.Application.Features.Coverage.CoverageFile("Code.cs", "", new Ass.Application.Abstractions.SourceStamp(0, 0, ""),
            [new(6, 0), new(11, 0), new(14, 3), new(18, 0), new(22, 1)], [new(11, 1, 2)]);
        var gaps = Ass.Application.Features.Coverage.CoverageGaps.Find(file, nodes).Select(g => $"{g.Kind} {g.Name} {g.StartLine}-{g.EndLine} {g.UncoveredLines}/{g.Lines} p{g.PartialBranches}").Order();
        Assert.Equal(["Method N.C.Twice(int) 8-12 1/1 p1", "Property N.C.Slow 16-19 1/1 p0", "Type N.C 4-26 1/1 p0"], gaps);
    }

    private static string[] Shape(IEnumerable<OutlineNode> nodes) => [.. nodes.Select(n => $"{n.Kind} {n.Name}")];

    [Fact]
    public async Task TypeKinds_AreToldApart()
    {
        var nodes = await OutlineAsync("""
            public class C { }
            public interface I { }
            public struct S { }
            public record R(int A);
            public record class RC(int A);
            public record struct RS(int A);
            public enum E { One, Two = 5 }
            public delegate int Handler(string text);
            """);
        Assert.Equal(["Class C", "Interface I", "Struct S", "Record R", "Record RC", "RecordStruct RS", "Enum E", "Delegate Handler"], Shape(nodes));
        var e = nodes.Single(n => n.Name == "E");
        Assert.Equal(["EnumMember One", "EnumMember Two"], Shape(e.Children));
        Assert.Empty(nodes.Single(n => n.Name == "Handler").Children);
    }

    [Fact]
    public async Task Members_AreListedInSourceOrder_WithTheirKinds()
    {
        var nodes = await OutlineAsync("""
            public class Box
            {
                private int _a, _b;
                public const string Tag = "t";
                public Box() { }
                public Box(int a, string b) { }
                public int Size { get; set; }
                public int this[int index] => index;
                public event System.EventHandler Changed;
                public event System.EventHandler Closed { add { } remove { } }
                public static Box operator +(Box left, Box right) => left;
                public void Clear() { }
                public T Pick<T>(System.Collections.Generic.List<T> from, params int[] at) => default!;
            }
            """);
        var box = Assert.Single(nodes);
        Assert.Equal(
        [
            "Field _a", "Field _b", "Field Tag",
            "Constructor Box()", "Constructor Box(int, string)",
            "Property Size", "Indexer this[]",
            "Event Changed", "Event Closed",
            "Operator operator +",
            "Method Clear()", "Method Pick(System.Collections.Generic.List<T>, int[])",
        ], Shape(box.Children));
    }

    [Fact]
    public async Task Lines_PointAtTheDeclaration_OneBased()
    {
        var nodes = await OutlineAsync("// header\n\nnamespace N\n{\n    public enum E\n    {\n        A,\n        B\n    }\n\n    public class C\n    {\n        public int F;\n\n        public void M() { }\n    }\n}\n");
        var ns = Assert.Single(nodes);
        Assert.Equal(("N", "Namespace", 3), (ns.Name, ns.Kind, ns.Line));
        var e = ns.Children[0];
        Assert.Equal(5, e.Line);
        Assert.Equal([7, 8], e.Children.Select(c => c.Line));
        var c = ns.Children[1];
        Assert.Equal(11, c.Line);
        Assert.Equal([13, 15], c.Children.Select(m => m.Line));
    }

    [Fact]
    public async Task Namespaces_BlockNestedAndFileScoped_KeepTheirTypes()
    {
        var block = await OutlineAsync("""
            namespace Outer.Mid
            {
                namespace Inner { public class Deep { } }
                public class Shallow { }
            }
            namespace Second { public struct S { } }
            public class Global { }
            """);
        Assert.Equal(["Namespace Outer.Mid", "Namespace Second", "Class Global"], Shape(block));
        Assert.Equal(["Namespace Inner", "Class Shallow"], Shape(block[0].Children));
        Assert.Equal(["Class Deep"], Shape(block[0].Children[0].Children));
        Assert.Equal(["Struct S"], Shape(block[1].Children));

        var fileScoped = await OutlineAsync("namespace A.B;\npublic class One { }\npublic interface ITwo { void M(int x); }\n");
        var ns = Assert.Single(fileScoped);
        Assert.Equal("A.B", ns.Name);
        Assert.Equal(["Class One", "Interface ITwo"], Shape(ns.Children));
        Assert.Equal(["Method M(int)"], Shape(ns.Children[1].Children));
    }

    [Fact]
    public async Task NestedTypes_AreChildrenOfTheirContainer()
    {
        var nodes = await OutlineAsync("""
            public partial class Outer
            {
                public class Inner
                {
                    public enum Mode { On, Off }
                    public record Item(string Name) { public int Count { get; init; } }
                }
                public delegate void Callback();
                private struct Hidden { public int X; }
            }
            public partial class Outer { public void Later() { } }
            """);
        Assert.Equal(["Class Outer", "Class Outer"], Shape(nodes)); // each part of a partial type is listed where it is
        Assert.Equal(["Class Inner", "Delegate Callback", "Struct Hidden"], Shape(nodes[0].Children));
        var inner = nodes[0].Children[0];
        Assert.Equal(["Enum Mode", "Record Item"], Shape(inner.Children));
        Assert.Equal(["EnumMember On", "EnumMember Off"], Shape(inner.Children[0].Children));
        Assert.Equal(["Property Count"], Shape(inner.Children[1].Children));
        Assert.Equal(["Field X"], Shape(nodes[0].Children[2].Children));
        Assert.Equal(["Method Later()"], Shape(nodes[1].Children));
    }

    [Fact]
    public async Task SourceWithoutDeclarations_OrWithSyntaxErrors_StillGivesAnOutline()
    {
        Assert.Empty(await OutlineAsync(""));
        Assert.Empty(await OutlineAsync("using System;\n// nothing declared here\n"));
        Assert.Empty(await OutlineAsync("System.Console.WriteLine(1);\n")); // top-level statements are not declarations

        var broken = await OutlineAsync("namespace N;\npublic class C\n{\n    public void Ok() { }\n    public void Broken( { \n");
        var c = Assert.Single(Assert.Single(broken).Children);
        Assert.Equal("C", c.Name);
        Assert.Contains(c.Children, m => m is { Kind: "Method", Name: "Ok()" });
    }

    [Fact]
    public async Task PathOutsideTheRoot_IsRefused()
    {
        var r = await _nav.GetOutlineAsync("../outside.cs", default);
        Assert.Equal("path.outside_root", r.Error!.Code);
    }

    [Fact]
    public async Task Directory_IsNotAFile()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Folder.cs"));
        Assert.Equal("file.not_found", (await _nav.GetOutlineAsync("Folder.cs", default)).Error!.Code);
    }

    [Fact]
    public async Task Cancellation_IsThrown_NotTurnedIntoAResult()
    {
        File.WriteAllText(Path.Combine(_dir, "Code.cs"), "class C { }");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _nav.GetOutlineAsync("Code.cs", cts.Token));
    }
}

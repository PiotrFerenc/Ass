using Ass.Application.Models;

namespace Ass.Infrastructure.Refactoring.Tests;

public class FileRefactoringTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private const string Service =
        "using System;\nusing System.Collections.Generic;\n\nnamespace Shop;\n\npublic class OrderService\n{\n    public string Name { get; set; } = \"\";\n    public int Count { get; private set; }\n" +
        "    public int this[int i] => i;\n    public int Add(int a, int b = 2) => a + b;\n    public static void Util() { }\n    private void Hidden() { }\n    internal void Internal() { }\n}\n";

    // ---------------------------------------------------------------- extract interface
    [Fact]
    public async Task ExtractInterface_CreatesFileAndAddsBaseList_PreviewDoesNotTouchDisk()
    {
        _f.Write("OrderService.cs", Service);
        var p = await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef("OrderService.cs", 6, 15, null), "IOrderService", null, default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.False(File.Exists(Path.Combine(_f.Dir, "IOrderService.cs")));
        Assert.Equal(Service, _f.Read("OrderService.cs"));
        Assert.Equal(2, p.Value.Diffs.Count);
        var created = p.Value.Diffs.Single(d => d.Path == "IOrderService.cs");
        Assert.Contains("--- /dev/null", created.UnifiedDiff);
        Assert.Contains("+public interface IOrderService", created.UnifiedDiff);

        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.Contains("public class OrderService : IOrderService\n{", _f.Read("OrderService.cs"));
        var iface = _f.Read("IOrderService.cs");
        Assert.StartsWith("using System;\nusing System.Collections.Generic;\n\nnamespace Shop;\n\npublic interface IOrderService\n{", iface);
        Assert.Contains("    string Name { get; set; }", iface);
        Assert.Contains("    int Count { get; }", iface);
        Assert.Contains("    int this[int i] { get; }", iface);
        Assert.Contains("    int Add(int a, int b = 2);", iface);
        Assert.DoesNotContain("Util", iface);
        Assert.DoesNotContain("Hidden", iface);
        Assert.DoesNotContain("Internal", iface);
        Assert.Contains(_f.Workspace.Notified, n => n.Path.EndsWith("IOrderService.cs"));
    }

    [Fact]
    public async Task ExtractInterface_AppendsToExistingBaseList_AndFilters()
    {
        _f.Write("A.cs", "namespace N;\npublic class Base { }\npublic class Impl : Base\n{\n    public void A() { }\n    public void B() { }\n}\n");
        var p = await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.Impl"), "IImpl", ["B"], default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        Assert.Contains("public class Impl : Base, IImpl\n{", _f.Read("A.cs"));
        var iface = _f.Read("IImpl.cs");
        Assert.Contains("void B();", iface);
        Assert.DoesNotContain("void A();", iface);
    }

    [Fact]
    public async Task ExtractInterface_GenericClassInBlockNamespace()
    {
        _f.Write("R.cs", "using System;\n\nnamespace N\n{\n    public class Repo<T> where T : class\n    {\n        public T Get<U>(U id) where U : struct => default!;\n    }\n}\n");
        var p = await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.Repo`1"), "IRepo", null, default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        Assert.Contains("public class Repo<T> : IRepo<T> where T : class", _f.Read("R.cs"));
        var iface = _f.Read("IRepo.cs");
        Assert.Contains("namespace N\n{", iface);
        Assert.Contains("    public interface IRepo<T> where T : class\n    {\n        T Get<U>(U id) where U : struct;\n    }\n}\n", iface);
    }

    [Fact]
    public async Task ExtractInterface_Failures()
    {
        _f.Write("A.cs", "namespace N;\npublic class C { public void M() { } }\npublic static class S { public static void X() { } }\npublic class Empty { }\npublic interface IExists { }\n");
        Assert.Equal("refactoring.invalid_name", (await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.C"), "1x", null, default)).Error?.Code);
        Assert.Equal("refactoring.unsupported", (await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.S"), "IS", null, default)).Error?.Code);
        Assert.Equal("refactoring.no_members", (await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.Empty"), "IEmpty", null, default)).Error?.Code);
        Assert.Equal("refactoring.name_conflict", (await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.C"), "IExists", null, default)).Error?.Code);
        Assert.Equal("refactoring.member_not_found", (await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.C"), "IC", ["Nope"], default)).Error?.Code);
        _f.Write("IC.cs", "// taken\n");
        Assert.Equal("refactoring.target_exists", (await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.C"), "IC", null, default)).Error?.Code);
        Assert.Equal("// taken\n", _f.Read("IC.cs"));
    }

    [Fact]
    public async Task ExtractInterface_ApplyRefusesWhenClassChangedOrTargetAppeared()
    {
        _f.Write("A.cs", "namespace N;\npublic class C { public void M() { } }\n");
        var p1 = await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.C"), "IC", null, default);
        _f.Write("A.cs", "namespace N;\npublic class C { public void M() { } public void K() { } }\n");
        Assert.Equal("refactoring.stale", (await _f.Refactoring.ApplyAsync(p1.Value.PreviewId, default)).Error?.Code);
        Assert.False(File.Exists(Path.Combine(_f.Dir, "IC.cs")));

        var p2 = await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.C"), "IC", null, default);
        _f.Write("IC.cs", "// someone else\n");
        var applied = await _f.Refactoring.ApplyAsync(p2.Value.PreviewId, default);
        Assert.Equal("refactoring.target_exists", applied.Error?.Code);
        Assert.Equal("// someone else\n", _f.Read("IC.cs"));
        Assert.DoesNotContain("IC", _f.Read("A.cs"));
    }

    // ---------------------------------------------------------------- move type to file
    [Fact]
    public async Task MoveType_FileScopedNamespace_KeepsUsingsAndNamespace()
    {
        _f.Write("Models.cs", "// header\nusing System;\nusing System.Text;\n\nnamespace N;\n\npublic class A\n{\n    public StringBuilder S = new();\n}\n\n/// <summary>Bee.</summary>\npublic class B\n{\n    public DateTime D;\n}\n");
        var p = await _f.Refactoring.PreviewMoveTypeToFileAsync("Models.cs", "B", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.False(File.Exists(Path.Combine(_f.Dir, "B.cs")));
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        var b = _f.Read("B.cs");
        Assert.Equal("// header\nusing System;\nusing System.Text;\n\nnamespace N;\n\n/// <summary>Bee.</summary>\npublic class B\n{\n    public DateTime D;\n}\n", b);
        var rest = _f.Read("Models.cs");
        Assert.Contains("public class A", rest);
        Assert.DoesNotContain("class B", rest);
        Assert.Contains("using System.Text;", rest);
    }

    [Fact]
    public async Task MoveType_BlockNamespace_KeepsIndentation()
    {
        _f.Write("M.cs", "using System;\n\nnamespace N\n{\n    public class A { }\n\n    public enum E\n    {\n        X,\n        Y\n    }\n}\n");
        var p = await _f.Refactoring.PreviewMoveTypeToFileAsync("M.cs", "E", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        Assert.Equal("using System;\n\nnamespace N\n{\n    public enum E\n    {\n        X,\n        Y\n    }\n}\n", _f.Read("E.cs"));
        Assert.Contains("public class A", _f.Read("M.cs"));
    }

    [Fact]
    public async Task MoveType_Failures()
    {
        _f.Write("One.cs", "namespace N;\npublic class One { }\n");
        Assert.Equal("refactoring.single_type", (await _f.Refactoring.PreviewMoveTypeToFileAsync("One.cs", "One", default)).Error?.Code);
        _f.Write("Two.cs", "namespace N;\npublic class X { }\npublic class Y { }\n");
        Assert.Equal("refactoring.type_not_found", (await _f.Refactoring.PreviewMoveTypeToFileAsync("Two.cs", "Z", default)).Error?.Code);
        _f.Write("Y.cs", "// existing\n");
        var exists = await _f.Refactoring.PreviewMoveTypeToFileAsync("Two.cs", "Y", default);
        Assert.Equal("refactoring.target_exists", exists.Error?.Code);
        Assert.Equal("// existing\n", _f.Read("Y.cs"));
        _f.Write("X.cs", "namespace M;\npublic class X { }\npublic class W { }\n");
        _f.Write("Ws.cs", "namespace N;\npublic partial class P { }\npublic class Q { }\n");
        Assert.Equal("refactoring.unsupported", (await _f.Refactoring.PreviewMoveTypeToFileAsync("Ws.cs", "P", default)).Error?.Code);
        Assert.Equal("refactoring.target_exists", (await _f.Refactoring.PreviewMoveTypeToFileAsync("X.cs", "X", default)).Error?.Code);
        Assert.Equal("path.outside_root", (await _f.Refactoring.PreviewMoveTypeToFileAsync("../Evil.cs", "X", default)).Error?.Code);
    }

    // ---------------------------------------------------------------- rename file to type
    [Fact]
    public async Task RenameFile_ShowsRenameHeader_AndApplyMovesFile()
    {
        var content = "namespace N;\npublic class Widget { }\n";
        _f.Write("sub/stuff.cs", content);
        var p = await _f.Refactoring.PreviewRenameFileToTypeAsync("sub/stuff.cs", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Contains("rename from sub/stuff.cs", p.Value.Diffs[0].UnifiedDiff);
        Assert.Contains("rename to sub/Widget.cs", p.Value.Diffs[0].UnifiedDiff);
        Assert.True(File.Exists(Path.Combine(_f.Dir, "sub", "stuff.cs")));
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.Equal(["sub/Widget.cs"], applied.Value.ChangedFiles);
        Assert.False(File.Exists(Path.Combine(_f.Dir, "sub", "stuff.cs")));
        Assert.Equal(content, _f.Read("sub/Widget.cs"));
        // the workspace is told about the rename itself, not asked to throw everything away
        Assert.Equal([(Path.Combine(_f.Dir, "sub", "stuff.cs"), Path.Combine(_f.Dir, "sub", "Widget.cs"))], _f.Workspace.Renamed);
        Assert.Equal(0, _f.Workspace.Invalidations);
    }

    [Fact]
    public async Task RenameFile_Failures()
    {
        _f.Write("multi.cs", "class A { }\nclass B { }\n");
        Assert.Equal("refactoring.multiple_types", (await _f.Refactoring.PreviewRenameFileToTypeAsync("multi.cs", default)).Error?.Code);
        _f.Write("none.cs", "// nothing\n");
        Assert.Equal("refactoring.no_type", (await _f.Refactoring.PreviewRenameFileToTypeAsync("none.cs", default)).Error?.Code);
        _f.Write("Good.cs", "class Good { }\n");
        Assert.Equal("refactoring.no_changes", (await _f.Refactoring.PreviewRenameFileToTypeAsync("Good.cs", default)).Error?.Code);
        _f.Write("old.cs", "class Taken { }\n");
        _f.Write("Taken.cs", "class Other { }\n");
        var taken = await _f.Refactoring.PreviewRenameFileToTypeAsync("old.cs", default);
        Assert.Equal("refactoring.target_exists", taken.Error?.Code);
        Assert.Equal("path.outside_root", (await _f.Refactoring.PreviewRenameFileToTypeAsync("../x.cs", default)).Error?.Code);
    }

    [Fact]
    public async Task RenameFile_ApplyRefusesWhenSourceChangedOrTargetAppeared()
    {
        _f.Write("old.cs", "class Foo { }\n");
        var p1 = await _f.Refactoring.PreviewRenameFileToTypeAsync("old.cs", default);
        _f.Write("old.cs", "class Foo { int x; }\n");
        Assert.Equal("refactoring.stale", (await _f.Refactoring.ApplyAsync(p1.Value.PreviewId, default)).Error?.Code);
        Assert.True(File.Exists(Path.Combine(_f.Dir, "old.cs")));

        var p2 = await _f.Refactoring.PreviewRenameFileToTypeAsync("old.cs", default);
        _f.Write("Foo.cs", "// precious\n");
        Assert.Equal("refactoring.target_exists", (await _f.Refactoring.ApplyAsync(p2.Value.PreviewId, default)).Error?.Code);
        Assert.Equal("// precious\n", _f.Read("Foo.cs"));
        Assert.True(File.Exists(Path.Combine(_f.Dir, "old.cs")));
    }

    // ---------------------------------------------------------------- test skeleton
    private void Layout(bool withReference = true)
    {
        _f.Workspace.MultiProject = true;
        _f.Write("Core/Calc.cs", "namespace Core.Math;\npublic class Calc\n{\n    public int Add(int a, int b) => a + b;\n    public int Add(int a, int b, int c) => a + b + c;\n    public void Reset() { }\n    private void Hidden() { }\n    public int Prop { get; set; }\n}\n");
        _f.Write("Core.Tests/Placeholder.cs", "namespace Core.Tests;\npublic class Placeholder { }\n");
        if (withReference) _f.Workspace.References.Add(("Core.Tests", "Core"));
    }

    [Fact]
    public async Task TestSkeleton_ForClass_CreatesXunitClassInMatchingTestProject()
    {
        Layout();
        var p = await _f.Refactoring.PreviewGenerateTestSkeletonAsync(new SymbolRef(null, null, null, "Core.Math.Calc"), default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Equal("Core.Tests/CalcTests.cs", p.Value.Diffs[0].Path);
        Assert.False(File.Exists(Path.Combine(_f.Dir, "Core.Tests", "CalcTests.cs")));
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        var text = _f.Read("Core.Tests/CalcTests.cs");
        Assert.StartsWith("using Xunit;\nusing Core.Math;\n\nnamespace Core.Tests;\n\npublic class CalcTests\n{", text);
        Assert.Contains("public void Add_Scenario()", text);
        Assert.Contains("public void Add_Scenario2()", text);
        Assert.Contains("public void Reset_Scenario()", text);
        Assert.Equal(3, text.Split("[Fact]").Length - 1);
        Assert.Contains("// Arrange", text);
        Assert.Contains("// Act", text);
        Assert.Contains("// Assert", text);
        Assert.Contains("Assert.Fail(\"TODO\");", text);
        Assert.DoesNotContain("Hidden", text);
        Assert.DoesNotContain("Prop", text);
    }

    [Fact]
    public async Task TestSkeleton_ForMethod_GeneratesOnlyThatMethod()
    {
        Layout();
        var p = await _f.Refactoring.PreviewGenerateTestSkeletonAsync(new SymbolRef("Core/Calc.cs", 6, 17, null), default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.True((await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default)).IsSuccess);
        var text = _f.Read("Core.Tests/CalcTests.cs");
        Assert.Contains("Reset_Scenario", text);
        Assert.DoesNotContain("Add_Scenario", text);
    }

    [Fact]
    public async Task TestSkeleton_Failures_NeverTouchExistingFiles()
    {
        Layout(withReference: false);
        var none = await _f.Refactoring.PreviewGenerateTestSkeletonAsync(new SymbolRef(null, null, null, "Core.Math.Calc"), default);
        Assert.Equal("refactoring.no_test_project", none.Error?.Code);
        Assert.Contains("Core", none.Error!.Message);

        _f.Workspace.References.Add(("Core.Tests", "Core"));
        _f.Write("Core.Tests/CalcTests.cs", "// mine\n");
        var exists = await _f.Refactoring.PreviewGenerateTestSkeletonAsync(new SymbolRef(null, null, null, "Core.Math.Calc"), default);
        Assert.Equal("refactoring.target_exists", exists.Error?.Code);
        Assert.Equal("// mine\n", _f.Read("Core.Tests/CalcTests.cs"));

        _f.Write("Core/Empty.cs", "namespace Core.Math;\npublic class Empty { }\n");
        Assert.Equal("refactoring.no_members", (await _f.Refactoring.PreviewGenerateTestSkeletonAsync(new SymbolRef(null, null, null, "Core.Math.Empty"), default)).Error?.Code);
        _f.Write("Core/Hidden.cs", "namespace Core.Math;\ninternal class Hid { public void M() { } }\n");
        Assert.Equal("refactoring.unsupported", (await _f.Refactoring.PreviewGenerateTestSkeletonAsync(new SymbolRef(null, null, null, "Core.Math.Hid"), default)).Error?.Code);
    }
}

using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>
/// Extract interface, move type, rename file and test skeletons on structs, delegates, nested namespaces, usings
/// inside namespaces, CRLF files and several test projects; plus what each of them refuses.
/// </summary>
public class FileRefactoringShapeTests : IDisposable
{
    private readonly Fixture _f = new();
    public void Dispose() => _f.Dispose();

    private static SymbolRef Q(string name) => new(null, null, null, name);

    private async Task ApplyAsync(Result<RefactoringPreview> p)
    {
        Assert.True(p.IsSuccess, p.Error?.ToString());
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        CompileCheck.AssertCompiles(_f);
    }

    private string[] Files() => Directory.EnumerateFiles(_f.Dir, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_f.Dir, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    // ------------------------------------------------------------ extract interface
    [Fact]
    public async Task ExtractInterface_InternalStruct_InitAndSetOnlyAccessors_Indexer_RefReturn_OnlyTheNamedMembers()
    {
        _f.Write("A.cs",
            "namespace N;\ninternal struct S\n{\n    public int Id { get; init; }\n    public int W { set { } }\n    public string this[int i, string k] { get => k; set { } }\n" +
            "    public event System.Action E;\n    public static void St() { }\n    public ref readonly int R(in int a, params int[] xs) => ref a;\n    public void Skipped() { }\n    private void P() { }\n}\n");
        await ApplyAsync(await _f.Refactoring.PreviewExtractInterfaceAsync(Q("N.S"), "IS", [" Id ", "W", "Item", "R"], default));
        Assert.Equal(
            "namespace N;\n\ninternal interface IS\n{\n    int Id { get; init; }\n    int W { set; }\n    string this[int i, string k] { get; set; }\n" +
            "    ref readonly int R(in int a, params int[] xs);\n}\n", _f.Read("IS.cs"));
        Assert.StartsWith("namespace N;\ninternal struct S : IS\n{\n    public int Id { get; init; }\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task ExtractInterface_ClassWithPrimaryConstructor_BaseListGoesAfterTheParameters()
    {
        _f.Write("A.cs", "namespace N;\npublic class P(int a)\n{\n    public int A() => a;\n}\n");
        await ApplyAsync(await _f.Refactoring.PreviewExtractInterfaceAsync(Q("N.P"), "IP", null, default));
        Assert.Equal("namespace N;\npublic class P(int a) : IP\n{\n    public int A() => a;\n}\n", _f.Read("A.cs"));
        Assert.Equal("namespace N;\n\npublic interface IP\n{\n    int A();\n}\n", _f.Read("IP.cs"));
    }

    [Fact]
    public async Task ExtractInterface_TargetGivenByAMemberPosition_BlockNamespaceWithInnerUsings_CrlfFile()
    {
        _f.Write("A.cs", "using System;\r\n\r\nnamespace N\r\n{\r\n    using System.Text;\r\n\r\n    public class O\r\n    {\r\n        public StringBuilder M(DateTime d = default, int n = 3) => new();\r\n    }\r\n}\r\n");
        await ApplyAsync(await _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef("A.cs", 9, 31, null), "IO", null, default));
        Assert.Equal(
            "using System;\r\n\r\nnamespace N\r\n{\r\n    using System.Text;\r\n\r\n    public interface IO\r\n    {\r\n        StringBuilder M(DateTime d = default, int n = 3);\r\n    }\r\n}\r\n",
            _f.Read("IO.cs"));
        Assert.Contains("    public class O : IO\r\n    {\r\n", _f.Read("A.cs"));
        Assert.DoesNotContain("\n", _f.Read("A.cs").Replace("\r\n", ""));
    }

    [Theory]
    [InlineData("public enum C { A }\n", "N.C", "refactoring.unsupported", "class or struct")]
    [InlineData("public interface C { void M(); }\n", "N.C", "refactoring.unsupported", "class or struct")]
    [InlineData("public class O { public class C { public void M() { } } }\n", "N.O+C", "refactoring.unsupported", "Nested types")]
    [InlineData("public partial class C { public void M() { } }\npublic partial class C { }\n", "N.C", "refactoring.unsupported", "Partial types")]
    [InlineData("public class C { }\n", "N.Missing", "symbol.not_found", "resolved")]
    [InlineData("public class C\n{\n    public class Inner { }\n    public Inner Get() => new();\n}\n", "N.C", "refactoring.invalid_result", "CS0246")]
    [InlineData("public class C\n{\n    public event System.Action E;\n    public int F;\n    public static void S() { }\n    internal void I() { }\n}\n", "N.C", "refactoring.no_members", "no public instance methods")]
    public async Task ExtractInterface_Refusals_CreateNoFile(string source, string symbol, string code, string messagePart)
    {
        _f.Write("A.cs", "namespace N;\n" + source);
        var p = await _f.Refactoring.PreviewExtractInterfaceAsync(Q(symbol), "IC", null, default);
        Assert.Equal(code, p.Error?.Code);
        Assert.Contains(messagePart, p.Error!.Message);
        Assert.Equal(["A.cs"], Files());
        Assert.Equal("namespace N;\n" + source, _f.Read("A.cs"));
    }

    // ------------------------------------------------------------ move type to file
    [Fact]
    public async Task MoveType_Delegate_TakesTheFileHeaderDirectiveAndUsingsAlong()
    {
        _f.Write("A.cs", "#nullable enable\nusing System;\n\nnamespace N;\n\npublic delegate string? Handler(int x);\n\npublic class A { public Handler? H; }\n");
        await ApplyAsync(await _f.Refactoring.PreviewMoveTypeToFileAsync("A.cs", "Handler", default));
        Assert.Equal("#nullable enable\nusing System;\n\nnamespace N;\n\npublic delegate string? Handler(int x);\n", _f.Read("Handler.cs"));
        Assert.Equal("#nullable enable\nusing System;\n\nnamespace N;\n\npublic class A { public Handler? H; }\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task MoveType_NestedBlockNamespaces_RebuildsBothLevelsWithTheirOwnUsings()
    {
        _f.Write("A.cs",
            "namespace A\n{\n    using System;\n\n    namespace B\n    {\n        using System.Text;\n\n        public class X { public StringBuilder S; }\n\n        public class Y { public DateTime D; }\n    }\n}\n");
        await ApplyAsync(await _f.Refactoring.PreviewMoveTypeToFileAsync("A.cs", "Y", default));
        Assert.Equal(
            "namespace A\n{\n    using System;\n\n    namespace B\n    {\n        using System.Text;\n\n        public class Y { public DateTime D; }\n    }\n}\n", _f.Read("Y.cs"));
        Assert.Equal(
            "namespace A\n{\n    using System;\n\n    namespace B\n    {\n        using System.Text;\n\n        public class X { public StringBuilder S; }\n    }\n}\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task MoveType_FileScopedNamespaceWithUsingsInside_CrlfFile_BothFilesKeepCrlf()
    {
        _f.Write("A.cs", "namespace N;\r\n\r\nusing System;\r\n\r\npublic class X { }\r\n\r\npublic class Y { public DateTime D; }\r\n");
        await ApplyAsync(await _f.Refactoring.PreviewMoveTypeToFileAsync("A.cs", "Y", default));
        Assert.Equal("namespace N;\r\n\r\nusing System;\r\n\r\npublic class Y { public DateTime D; }\r\n", _f.Read("Y.cs"));
        Assert.Equal("namespace N;\r\n\r\nusing System;\r\n\r\npublic class X { }\r\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task MoveType_GlobalUsings_StayInTheOriginalFile_AndAreNotRepeated()
    {
        _f.Write("A.cs", "global using System.Text;\nusing System;\n\npublic class X { }\n\npublic class Y { public DateTime D; public StringBuilder S; }\n");
        await ApplyAsync(await _f.Refactoring.PreviewMoveTypeToFileAsync("A.cs", "Y", default));
        Assert.Equal("using System;\n\npublic class Y { public DateTime D; public StringBuilder S; }\n", _f.Read("Y.cs"));
        Assert.Equal("global using System.Text;\nusing System;\n\npublic class X { }\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task MoveType_FileWithoutUsingsOrNamespace_GivesAFileWithJustTheType()
    {
        _f.Write("A.cs", "public class X { }\n\n/// <summary>Why.</summary>\npublic class Y { }\n");
        await ApplyAsync(await _f.Refactoring.PreviewMoveTypeToFileAsync("A.cs", "Y", default));
        Assert.Equal("/// <summary>Why.</summary>\npublic class Y { }\n", _f.Read("Y.cs"));
        Assert.Equal("public class X { }\n", _f.Read("A.cs"));
    }

    [Theory]
    [InlineData("public class X { }\npublic class X<T> { }\npublic class Y { }\n", "refactoring.unsupported", "declared several times")]
    [InlineData("namespace N;\n\n#region Models\npublic class X { }\n\npublic class Y { }\n#endregion\n", "refactoring.invalid_result", "CS1038")]
    public async Task MoveType_Refusals_CreateNoFile(string source, string code, string messagePart)
    {
        _f.Write("A.cs", source);
        var p = await _f.Refactoring.PreviewMoveTypeToFileAsync("A.cs", "X", default);
        Assert.Equal(code, p.Error?.Code);
        Assert.Contains(messagePart, p.Error!.Message);
        Assert.Equal(["A.cs"], Files());
        Assert.Equal(source, _f.Read("A.cs"));
    }

    // ------------------------------------------------------------ rename file to type
    [Fact]
    public async Task RenameFile_ToADelegateOrEnum_KeepsTheDirectoryAndTheExtension()
    {
        _f.Write("Sub/types.cs", "namespace N;\npublic delegate void Handler();\n");
        var p = await _f.Refactoring.PreviewRenameFileToTypeAsync("Sub/types.cs", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Equal("rename from Sub/types.cs\nrename to Sub/Handler.cs\n", p.Value.Diffs[0].UnifiedDiff);
        await ApplyAsync(p);
        Assert.Equal(["Sub/Handler.cs"], Files());

        _f.Write("misc.cs", "public enum Colour { Red }\n");
        await ApplyAsync(await _f.Refactoring.PreviewRenameFileToTypeAsync("misc.cs", default));
        Assert.Equal(["Colour.cs", "Sub/Handler.cs"], Files());
    }

    // ------------------------------------------------------------ test skeleton
    private void Layout(params string[] testProjects)
    {
        _f.Workspace.MultiProject = true;
        _f.Write("Core/Calc.cs",
            "namespace Core;\npublic class Calc\n{\n    public Calc() { }\n    public int Add(int a, int b) => a + b;\n    internal void Hidden() { }\n    public int Prop { get; set; }\n" +
            "    public class Nested { public void M() { } }\n}\npublic struct Point\n{\n    public int Len() => 0;\n}\npublic interface IThing { void M(); }\n");
        _f.Write("Core/Global.cs", "public class Loose\n{\n    public void Run() { }\n}\n");
        foreach (var project in testProjects)
        {
            _f.Write(project + "/Placeholder.cs", "namespace " + project.Replace('.', '_') + ";\npublic class Placeholder { }\n");
            _f.Workspace.References.Add((project, "Core"));
        }
    }

    private Task<Result<RefactoringPreview>> Skeleton(SymbolRef target) => _f.Refactoring.PreviewGenerateTestSkeletonAsync(target, default);

    [Fact]
    public async Task TestSkeleton_SeveralTestProjects_TheOneNamedAfterTheSourceProjectWins_ThenTheOneThatStartsWithItsName()
    {
        Layout("Aaa.Tests", "Core.IntegrationTests", "Core.Tests");
        var exact = await Skeleton(Q("Core.Calc"));
        Assert.True(exact.IsSuccess, exact.Error?.ToString());
        Assert.Equal("Core.Tests/CalcTests.cs", exact.Value.Diffs[0].Path);

        Directory.Delete(Path.Combine(_f.Dir, "Core.Tests"), recursive: true);
        var prefix = await Skeleton(Q("Core.Calc"));
        Assert.True(prefix.IsSuccess, prefix.Error?.ToString());
        Assert.Equal("Core.IntegrationTests/CalcTests.cs", prefix.Value.Diffs[0].Path);

        Directory.Delete(Path.Combine(_f.Dir, "Core.IntegrationTests"), recursive: true);
        var any = await Skeleton(Q("Core.Calc"));
        Assert.True(any.IsSuccess, any.Error?.ToString());
        Assert.Equal("Aaa.Tests/CalcTests.cs", any.Value.Diffs[0].Path);
    }

    [Fact]
    public async Task TestSkeleton_ForAStruct_AndForATypeInTheGlobalNamespace_WhichNeedsNoUsing()
    {
        Layout("Core.Tests");
        await ApplyAsync(await Skeleton(Q("Core.Point")));
        Assert.Equal(
            "using Xunit;\nusing Core;\n\nnamespace Core.Tests;\n\npublic class PointTests\n{\n    [Fact]\n    public void Len_Scenario()\n    {\n" +
            "        // Arrange\n\n        // Act\n\n        // Assert\n        Assert.Fail(\"TODO\");\n    }\n}\n", _f.Read("Core.Tests/PointTests.cs"));

        // a property is no method: its type is the target
        var viaProperty = await Skeleton(new SymbolRef("Core/Calc.cs", 7, 16, null));
        Assert.True(viaProperty.IsSuccess, viaProperty.Error?.ToString());
        Assert.Equal("Core.Tests/CalcTests.cs", viaProperty.Value.Diffs[0].Path);
        Assert.Contains("+    public void Add_Scenario()", viaProperty.Value.Diffs[0].UnifiedDiff);
        Assert.DoesNotContain("Hidden", viaProperty.Value.Diffs[0].UnifiedDiff);

        await ApplyAsync(await Skeleton(Q("Loose")));
        Assert.StartsWith("using Xunit;\n\nnamespace Core.Tests;\n\npublic class LooseTests\n{\n    [Fact]\n    public void Run_Scenario()\n", _f.Read("Core.Tests/LooseTests.cs"));
    }

    [Fact]
    public async Task TestSkeleton_Refusals_CreateNoFile()
    {
        Layout("Core.Tests");
        var before = Files();
        async Task Refused(SymbolRef target, string code, string messagePart)
        {
            var p = await Skeleton(target);
            Assert.Equal(code, p.Error?.Code);
            Assert.Contains(messagePart, p.Error!.Message);
        }

        await Refused(new SymbolRef("Core/Calc.cs", 4, 12, null), "refactoring.unsupported", "Only ordinary public methods");     // a constructor
        await Refused(new SymbolRef("Core/Calc.cs", 6, 19, null), "refactoring.unsupported", "'Hidden' is not public");
        await Refused(Q("Core.Calc+Nested"), "refactoring.unsupported", "'Nested' must be a public top-level type");
        await Refused(Q("Core.IThing"), "refactoring.unsupported", "classes, structs or their methods");
        await Refused(Q("Core.Missing"), "symbol.not_found", "resolved");
        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task TestSkeleton_TestProjectWithoutXunit_IsRefused()
    {
        // "Core.Testing" counts as a test project by its name, but the fake workspace only gives xunit to "*Tests*" projects
        Layout("Core.Testing");
        var p = await Skeleton(Q("Core.Calc"));
        Assert.Equal("refactoring.no_xunit", p.Error?.Code);
        Assert.Contains("'Core.Testing'", p.Error!.Message);
        Assert.False(File.Exists(Path.Combine(_f.Dir, "Core.Testing", "CalcTests.cs")));
    }
}

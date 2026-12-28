using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// What the repo map says about a declaration is decided by syntax alone, so these tests feed it an in-memory
/// solution: which types and members are shown, how their signatures read, and where the output is cut.
/// </summary>
public sealed class RepoMapSyntaxTests
{
    private static readonly TestRoot Root = new(InMemorySolution.Root);

    private static async Task<RepoMap> MapAsync(params InMemoryProject[] projects)
    {
        var map = new RoslynRepoMap(new StubWorkspace(InMemorySolution.Create(projects)), Root, NullLogger<RoslynRepoMap>.Instance);
        var r = await map.GetAsync(default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        return r.Value;
    }

    private static async Task<IReadOnlyList<RepoMapType>> TypesAsync(string source) =>
        (await MapAsync(new InMemoryProject("P", null, ("/mem/P/Code.cs", source)))).Projects.Single().Files.Single().Types;

    [Fact]
    public async Task TypeSignatures_NameTheKindModifiersParametersAndBases()
    {
        var types = await TypesAsync("""
            namespace N;
            public interface IRepo<T> : System.IDisposable where T : class { }
            public readonly struct Point { }
            public record Person(string Name, int Age) : Base;
            public record struct Pair<A, B>(A First, B Second);
            public abstract class Base { }
            public sealed class Leaf : Base, System.IDisposable { public void Dispose() { } }
            public static class Helpers { }
            class Implicit { }
            internal enum Level : byte { Low, High }
            public delegate TOut Convert<in TIn, out TOut>(TIn value);
            delegate void Quiet();
            """);
        Assert.Equal(
        [
            "public interface IRepo<T> : System.IDisposable",
            "public readonly struct Point",
            "public record Person(string Name, int Age) : Base",
            "public record struct Pair<A, B>(A First, B Second)",
            "public abstract class Base",
            "public sealed class Leaf : Base, System.IDisposable",
            "public static class Helpers",
            "internal class Implicit",
            "internal enum Level : byte",
            "public delegate TOut Convert<in TIn, out TOut>(TIn value)",
            "internal delegate void Quiet()",
        ], types.Select(t => t.Signature));
        Assert.Equal(["Low, High"], types.Single(t => t.Name == "Level").Members);
        Assert.Empty(types.Single(t => t.Name == "Convert").Members);
    }

    [Fact]
    public async Task Members_ShowWhatACallerCanUse_AndNothingPrivate()
    {
        var types = await TypesAsync("""
            public class Store : System.IDisposable
            {
                private int _hidden;
                int _alsoHidden;
                public const int Max = 10;
                public static readonly string Name = "s", Alias = "a";
                protected internal int Count { get; private set; }
                public string Title { get; init; } = "";
                public int Twice => Count * 2;
                public int this[int index] { get => index; set { } }
                public string this[string key] => key;
                public event System.EventHandler Changed, Closed;
                public event System.EventHandler Opened { add { } remove { } }
                public Store(int capacity) { }
                public virtual void Add<T>(T item, int times = 1) where T : notnull { }
                public static Store Create() => new(1);
                internal void Trim() { }
                void Secret() { }
                void System.IDisposable.Dispose() { }
                public class Nested { }
            }
            """);
        var store = Assert.Single(types); // nested types are not listed on their own
        Assert.Equal(
        [
            "const int Max",
            "static string Name, Alias",
            "int Count { get; private set; }",
            "string Title { get; init; }",
            "int Twice { get; }",
            "int this[int index] { get; set; }",
            "string this[string key] { get; }",
            "event System.EventHandler Changed, Closed",
            "event System.EventHandler Opened",
            "Store(int capacity)",
            "virtual void Add<T>(T item, int times = 1)",
            "static Store Create()",
            "void Trim()",
        ], store.Members);
        Assert.Equal(0, store.MoreMembers);
    }

    [Fact]
    public async Task InterfaceMembers_ArePublicWithoutSayingSo()
    {
        var types = await TypesAsync("""
            public interface IShape
            {
                double Area();
                string Name { get; }
                event System.Action Moved;
                static abstract IShape Unit { get; }
                private void Helper() { }
            }
            """);
        Assert.Equal(["double Area()", "string Name { get; }", "event System.Action Moved", "static abstract IShape Unit { get; }"], Assert.Single(types).Members);
    }

    [Fact]
    public async Task PrivateAndProtectedTypes_AreLeftOut_AndAFileWithNothingToShowIsNotListed()
    {
        var map = await MapAsync(new InMemoryProject("P", null,
            ("/mem/P/Visible.cs", "namespace N { namespace Deep { public class Shown { } } }"),
            ("/mem/P/Empty.cs", "// only a comment\nusing System;\n"),
            ("/mem/P/Hidden.cs", "private class A { } protected class B { } private delegate void D();")));
        var file = Assert.Single(map.Projects.Single().Files);
        Assert.Equal("P/Visible.cs", file.Path);
        Assert.Equal("Shown", Assert.Single(file.Types).Name);
    }

    [Fact]
    public async Task LongTypesAndSignatures_AreCut_AndSayHowMuchIsMissing()
    {
        var members = string.Join("\n", Enumerable.Range(0, 45).Select(i => $"    public void M{i:00}() {{ }}"));
        var longParams = string.Join(",\n        ", Enumerable.Range(0, 30).Select(i => $"string parameter{i:00}"));
        var types = await TypesAsync($$"""
            public class Wide
            {
            {{members}}
            }
            public class Long
            {
                public void Spread(
                    int   first,
                    int   second) { }
                public void Many(
                    {{longParams}}) { }
            }
            public enum Huge { {{string.Join(", ", Enumerable.Range(0, 60).Select(i => $"Value{i:00}"))}} }
            """);
        var wide = types.Single(t => t.Name == "Wide");
        Assert.Equal(40, wide.Members.Count);
        Assert.Equal(5, wide.MoreMembers);
        Assert.Equal("void M39()", wide.Members[^1]);

        var @long = types.Single(t => t.Name == "Long");
        Assert.Equal("void Spread( int first, int second)", @long.Members[0]); // line breaks and runs of spaces collapse
        Assert.Equal(143, @long.Members[1].Length);
        Assert.StartsWith("void Many( string parameter00, string parameter01,", @long.Members[1]);
        Assert.EndsWith("...", @long.Members[1]);

        var huge = Assert.Single(types.Single(t => t.Name == "Huge").Members);
        Assert.Equal(143, huge.Length);
        Assert.EndsWith("...", huge);
    }

    [Fact]
    public async Task Projects_AreOrderedByFile_WithReferences_AndGeneratedFilesAreSkipped()
    {
        var map = await MapAsync(
            new InMemoryProject("Zeta", "/mem/a/Zeta.csproj",
                ("/mem/a/Real.cs", "public class Real { }"),
                ("/mem/a/obj/Debug/Gen.cs", "public class InObj { }"),
                ("/mem/a/bin/Copy.cs", "public class InBin { }"),
                ("/mem/a/View.g.cs", "public class Generated { }"),
                ("/mem/a/View.g.i.cs", "public class Intermediate { }"),
                ("/mem/a/Form.Designer.cs", "public class Designer { }")) { References = ["Alpha", "Mid"] },
            new InMemoryProject("Alpha", "/mem/z/Alpha.csproj", ("/mem/z/B.cs", "public class B { }"), ("/mem/z/A.cs", "public class A { }")),
            new InMemoryProject("Mid", "/mem/m/Mid.csproj", ("/mem/m/M.cs", "public class M { }")));
        Assert.Equal(["Zeta", "Mid", "Alpha"], map.Projects.Select(p => p.Name));
        var zeta = map.Projects[0];
        Assert.Equal("a/Zeta.csproj", zeta.Path);
        Assert.Equal(["Alpha", "Mid"], zeta.References);
        Assert.Equal(["a/Real.cs"], zeta.Files.Select(f => f.Path));
        Assert.Equal(["z/A.cs", "z/B.cs"], map.Projects[2].Files.Select(f => f.Path));
        Assert.Empty(map.Projects[2].References);
    }

    [Fact]
    public async Task TargetFramework_ComesFromTheProjectFile_ThenFromTheProjectName()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ass-repomap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var multi = Path.Combine(dir, "Multi.csproj");
            var none = Path.Combine(dir, "None.csproj");
            var broken = Path.Combine(dir, "Broken.csproj");
            File.WriteAllText(multi, "<Project><PropertyGroup><TargetFrameworks> net8.0;net10.0 </TargetFrameworks></PropertyGroup></Project>");
            File.WriteAllText(none, "<Project><PropertyGroup><TargetFramework></TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(broken, "<Project><PropertyGroup>");
            const string code = "public class C { }";
            var solution = InMemorySolution.Create(
                new InMemoryProject("Multi(net8.0)", multi, (Path.Combine(dir, "a.cs"), code)),
                new InMemoryProject("None(net9.0)", none, (Path.Combine(dir, "b.cs"), code)),
                new InMemoryProject("Broken", broken, (Path.Combine(dir, "c.cs"), code)),
                new InMemoryProject("Gone(net7.0)", Path.Combine(dir, "Gone.csproj"), (Path.Combine(dir, "d.cs"), code)),
                new InMemoryProject("Fileless", null, (Path.Combine(dir, "e.cs"), code)));
            var map = new RoslynRepoMap(new StubWorkspace(solution), new TestRoot(dir), NullLogger<RoslynRepoMap>.Instance);
            var projects = (await map.GetAsync(default)).Value.Projects.ToDictionary(p => p.Name, p => (p.TargetFramework, p.Path));

            Assert.Equal(("net8.0;net10.0", "Multi.csproj"), projects["Multi"]); // what the file says wins over the flavour in the name, which is not part of the name shown
            Assert.Equal("net9.0", projects["None"].TargetFramework);                      // the file says nothing: the flavour in the name
            Assert.Equal("(unknown)", projects["Broken"].TargetFramework);                 // unreadable XML is not an error
            Assert.Equal("net7.0", projects["Gone"].TargetFramework);                      // project file deleted since the load
            Assert.Equal(("(unknown)", "Fileless"), projects["Fileless"]);                 // no project file: the name stands in for the path
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task SolutionWithoutCSharpProjects_SaysWhatToUseInstead()
    {
        var map = new RoslynRepoMap(new StubWorkspace(InMemorySolution.Create()), Root, NullLogger<RoslynRepoMap>.Instance);
        var r = await map.GetAsync(default);
        Assert.Equal("repo_map.no_csharp", r.Error!.Code);
        Assert.Contains("glob/grep/read_file", r.Error.Message);
    }
}

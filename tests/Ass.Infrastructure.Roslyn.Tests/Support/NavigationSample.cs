using System.Text;
using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests.Support;

/// <summary>
/// The sample solution with more kinds of symbols in Lib, restored and loaded once for every test that only reads
/// it. Tests in the <see cref="Collection"/> collection must not write files or tell the workspace about changes.
/// </summary>
public sealed class NavigationSample : IDisposable
{
    public const string Collection = "navigation sample (read-only)";

    /// <summary>Members of Lib.Bulk named Zq000, Zq001, ...: more than any list limit (100 symbols, 200 references, 300 members).</summary>
    public const int BulkMethods = 305;
    /// <summary>Classes derived from Lib.ZBase: one more than the symbol limit.</summary>
    public const int DerivedClasses = 101;

    private readonly SampleSolution _sln = new();

    internal RoslynWorkspaceService Workspace { get; }
    internal RoslynCodeNavigation Nav { get; }

    public NavigationSample()
    {
        File.WriteAllText(_sln.Path_("Lib/Kinds.cs"), KindsSource);
        File.WriteAllText(_sln.Path_("Lib/Global.cs"), "public class NoNamespace\n{\n    public int Field;\n}\n");
        File.WriteAllText(_sln.Path_("Lib/Calls.cs"), CallsSource);
        File.WriteAllText(_sln.Path_("Lib/Bulk.cs"), BulkSource());
        var root = new TestRoot(_sln.Root);
        Workspace = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        Nav = new RoslynCodeNavigation(Workspace, root, NullLogger<RoslynCodeNavigation>.Instance);
    }

    public void Dispose() { Workspace.Dispose(); _sln.Dispose(); }

    public static SymbolRef Named(string qualifiedName) => new(null, null, null, qualifiedName);

    /// <summary>One-based line and column of the first occurrence of <paramref name="text"/> in a file of the sample.</summary>
    public (int Line, int Column) Find(string relativePath, string text)
    {
        var lines = File.ReadAllLines(_sln.Path_(relativePath));
        for (var i = 0; i < lines.Length; i++)
        {
            var at = lines[i].IndexOf(text, StringComparison.Ordinal);
            if (at >= 0) { return (i + 1, at + 1); }
        }
        throw new InvalidOperationException($"'{text}' is not in {relativePath}.");
    }

    public SymbolRef At(string relativePath, string text)
    {
        var (line, column) = Find(relativePath, text);
        return new SymbolRef(relativePath, line, column, null);
    }

    public int LineCount(string relativePath) => File.ReadAllLines(_sln.Path_(relativePath)).Length;

    public static readonly string LongSummary = string.Join(" ", Enumerable.Repeat("word", 150)); // 749 characters

    private static readonly string KindsSource = $$"""
        namespace Lib;

        /// <summary>
        /// Wraps a <see cref="Circle"/>;   never <see langword="null"/>.
        /// Uses <c>fast</c> math.
        /// </summary>
        [Obsolete("use Circle")]
        public sealed class Documented
        {
            public const int Max = 3;
            public static readonly string Tag = "t";
            private int _secret;
            public event EventHandler? Changed;
            public int Count { get; private set; }

            /// <summary>Scales by <paramref name="factor"/>.</summary>
            public double Scale(double factor = 1.5) => factor * Max;

            /// <remarks>No summary here.</remarks>
            public void Remarked() { Changed?.Invoke(this, EventArgs.Empty); Count += _secret; }

            /// <summary>   </summary>
            public void Blank() { }

            /// <summary>{{LongSummary}}</summary>
            public void Long() { }

            public async Task WaitAsync() => await Task.Yield();

            public class Nested { }
        }

        public readonly record struct Point(int X, int Y);

        public record Person(string Name);

        public static class Util
        {
            public static int Twice(int x) => x * 2;
        }

        public enum Color { Red, Green }

        public interface INamedShape : IShape
        {
            string Label { get; }
        }

        public class Square : INamedShape
        {
            public string Label => "square";
            public virtual double Area() => 1;
        }

        public sealed class Unit : Square
        {
            public override double Area() => 2;
        }

        public class Tile { }

        public class TileFactory
        {
            public int TileSize => 1;
            public Tile Tile() => new Tile();
        }
        """;

    private const string CallsSource = """
        namespace Lib;

        public static class Chain
        {
            public static void A() => B();
            public static void B() => C();
            public static void C() => D();
            public static void D() => E();
            public static void E() { }

            public static int Level => 1;
            public static int ReadsLevel() => Level + Level;
        }

        public static class Calls
        {
            public static void Root()
            {
                var circle = new Circle(1);
                Square square = new();
                Leaf();
                Leaf();
                Local();
                Root();

                void Local() { Util.Twice(1); }
            }

            public static void Leaf() { }
        }
        """;

    private static string BulkSource()
    {
        var sb = new StringBuilder("namespace Lib;\n\npublic static class Bulk\n{\n    public static int Hit() => 0;\n");
        for (var i = 0; i < BulkMethods; i++) { sb.Append($"    public static int Zq{i:000}() => Hit();\n"); }
        sb.Append("}\n\npublic class ZBase { }\n");
        for (var i = 0; i < DerivedClasses; i++) { sb.Append($"public class ZDerived{i:000} : ZBase {{ }}\n"); }
        return sb.ToString();
    }
}

[CollectionDefinition(NavigationSample.Collection)]
public sealed class NavigationSampleCollection : ICollectionFixture<NavigationSample>;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>Compiles every C# file of a fixture directory the way <see cref="FakeWorkspaceService"/> does (as one project, same references plus xunit).</summary>
internal static class CompileCheck
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileNameWithoutExtension(p) is "System.Private.CoreLib" or "System.Runtime" or "System.Console" or "System.Collections" or "System.Linq")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            // generated test skeletons use xunit
            .Append(MetadataReference.CreateFromFile(typeof(FactAttribute).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Assert).Assembly.Location)).ToList());

    /// <summary>Compile errors ("CS0103: message") of all *.cs files below <paramref name="dir"/>; empty when the code compiles.</summary>
    public static IReadOnlyList<string> Errors(string dir)
    {
        var trees = Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f));
        var compilation = CSharpCompilation.Create("Check", trees, References.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id + ": " + d.GetMessage()).ToList();
    }

    public static void AssertCompiles(Fixture f) => Assert.Empty(Errors(f.Dir));
}

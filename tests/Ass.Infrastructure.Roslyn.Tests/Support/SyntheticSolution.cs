using System.Diagnostics;
using System.Text;

namespace Ass.Infrastructure.Roslyn.Tests.Support;

/// <summary>
/// Writes a solution of a chosen size for the load benchmark (AR-3h): <c>projects</c> class libraries in layers with
/// project references and <c>files</c> source files in each, every file a handful of types whose members use types of
/// the referenced projects, so that binding crosses project borders. No NuGet packages, so restoring it needs no
/// network. The same (projects, files, seed) always gives the same bytes.
/// <para>
/// Layers: about 5% of the projects are core libraries without references; the next 85% are feature projects that
/// reference one core library and one to three earlier projects (two to four references); the last 10% are top-level
/// projects (applications and test projects in a real solution) that reference four to six feature projects.
/// </para>
/// It is not a model of a real solution: no package graphs, no analyzers or source generators, one target framework,
/// and files of one size and shape.
/// </summary>
internal sealed class SyntheticSolution : IDisposable
{
    public const string SolutionFileName = "Bench.slnx";

    public string Root { get; }
    public int ProjectCount { get; }
    public int FilesPerProject { get; }
    public int Seed { get; }
    public int CoreCount { get; }
    public int TopCount { get; }
    /// <summary>Project references by project index; every reference points at a lower index.</summary>
    public IReadOnlyList<int[]> References { get; }
    public long SourceBytes { get; private set; }
    public long SourceLines { get; private set; }

    public SyntheticSolution(int projects, int files, int seed = 1, string? parentDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(projects, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(files, 1);
        ProjectCount = projects;
        FilesPerProject = files;
        Seed = seed;
        CoreCount = Math.Max(2, projects / 20);
        TopCount = Math.Max(1, projects / 10);
        References = BuildGraph();
        Root = Path.Combine(parentDirectory ?? Path.GetTempPath(), $"ass-bench-{projects}x{files}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
        Write();
    }

    public string ProjectName(int index) =>
        index < CoreCount ? $"Core{index:D3}" : index >= ProjectCount - TopCount ? $"App{index:D3}" : $"Feature{index:D3}";

    public string ProjectDirectory(int index) => Path.Combine(Root, "src", ProjectName(index));
    public string ProjectFile(int index) => Path.Combine(ProjectDirectory(index), ProjectName(index) + ".csproj");
    public string SourceFile(int project, int file) => Path.Combine(ProjectDirectory(project), FileFolder(file), $"Unit{file:D3}.cs");

    /// <summary>How many projects the given one depends on, directly or not.</summary>
    public int TransitiveReferenceCount(int index)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<int>(References[index]);
        while (stack.Count > 0)
        {
            var p = stack.Pop();
            if (seen.Add(p)) { foreach (var r in References[p]) { stack.Push(r); } }
        }
        return seen.Count;
    }

    private static string FileFolder(int file) => $"Area{file / 10:D2}";

    private int[][] BuildGraph()
    {
        var rng = new Random(Seed);
        var graph = new int[ProjectCount][];
        var firstTop = ProjectCount - TopCount;
        for (var i = 0; i < ProjectCount; i++)
        {
            var refs = new SortedSet<int>();
            if (i < CoreCount)
            {
                // core: no references
            }
            else if (i < firstTop)
            {
                refs.Add(rng.Next(CoreCount));
                var wanted = Math.Min(i, rng.Next(2, 5));
                // Prefer near neighbours (a feature area builds on the ones written just before it), sometimes far ones.
                for (var attempt = 0; refs.Count < wanted && attempt < 64; attempt++)
                {
                    var window = rng.Next(4) == 0 ? i : Math.Min(i, 12);
                    refs.Add(i - 1 - rng.Next(window));
                }
            }
            else
            {
                var features = firstTop - CoreCount;
                var wanted = Math.Min(features, rng.Next(4, 7));
                for (var attempt = 0; refs.Count < wanted && attempt < 64; attempt++) { refs.Add(CoreCount + rng.Next(features)); }
                if (refs.Count == 0) { refs.Add(0); }
            }
            graph[i] = [.. refs];
        }
        return graph;
    }

    private void Write()
    {
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(Root, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <LangVersion>latest</LangVersion>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
                <GenerateDocumentationFile>false</GenerateDocumentationFile>
              </PropertyGroup>
            </Project>

            """, utf8);
        // Stops MSBuild and NuGet from picking up files of the same name from a directory above the temp directory.
        File.WriteAllText(Path.Combine(Root, "Directory.Build.targets"), "<Project />\n", utf8);
        File.WriteAllText(Path.Combine(Root, "Directory.Packages.props"), "<Project />\n", utf8);

        var sln = new StringBuilder("<Solution>\n");
        for (var p = 0; p < ProjectCount; p++) { sln.Append($"  <Project Path=\"src/{ProjectName(p)}/{ProjectName(p)}.csproj\" />\n"); }
        sln.Append("</Solution>\n");
        File.WriteAllText(Path.Combine(Root, SolutionFileName), sln.ToString(), utf8);

        for (var p = 0; p < ProjectCount; p++)
        {
            Directory.CreateDirectory(ProjectDirectory(p));
            var csproj = new StringBuilder("<Project Sdk=\"Microsoft.NET.Sdk\">\n");
            if (References[p].Length > 0)
            {
                csproj.Append("  <ItemGroup>\n");
                foreach (var r in References[p]) { csproj.Append($"    <ProjectReference Include=\"../{ProjectName(r)}/{ProjectName(r)}.csproj\" />\n"); }
                csproj.Append("  </ItemGroup>\n");
            }
            csproj.Append("</Project>\n");
            File.WriteAllText(ProjectFile(p), csproj.ToString(), utf8);

            // One generator per project, seeded from (seed, project), so a project's text does not depend on the others.
            var rng = new Random(unchecked(Seed * 7919 + p * 104729));
            for (var f = 0; f < FilesPerProject; f++)
            {
                var path = SourceFile(p, f);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var text = Source(p, f, rng);
                File.WriteAllText(path, text, utf8);
                SourceBytes += text.Length;
                SourceLines += text.AsSpan().Count('\n');
            }
        }
    }

    /// <summary>
    /// One source file: an enum, a record, an interface, a service class and a static extension class. The service
    /// holds services of referenced projects and calls them; the record and the interface of the previous file of the
    /// same project are used too.
    /// </summary>
    private string Source(int p, int f, Random rng)
    {
        var ns = ProjectName(p);
        var id = $"{ns}U{f:D3}";
        // Dependencies: up to three types of referenced projects, and the previous unit of this project.
        var deps = new List<(string Ns, string Id)>();
        var refs = References[p];
        for (var i = 0; i < Math.Min(3, refs.Length); i++)
        {
            var r = refs[(f + i) % refs.Length];
            var unit = rng.Next(FilesPerProject);
            deps.Add((ProjectName(r), $"{ProjectName(r)}U{unit:D3}"));
        }
        if (f > 0) { deps.Add((ns, $"{ns}U{f - 1:D3}")); }
        deps = deps.Distinct().ToList();

        var sb = new StringBuilder();
        sb.Append("using System.Globalization;\n");
        foreach (var n in deps.Select(d => d.Ns).Where(n => n != ns).Distinct().OrderBy(n => n, StringComparer.Ordinal)) { sb.Append($"using {n};\n"); }
        sb.Append($"\nnamespace {ns};\n\n");

        sb.Append($"public enum {id}Kind\n{{\n    None,\n    Small,\n    Medium,\n    Large,\n}}\n\n");

        sb.Append($"public sealed record {id}Model(int Id, string Name, double Value)\n{{\n");
        sb.Append($"    public {id}Kind Kind => Value switch\n    {{\n        < 1 => {id}Kind.None,\n        < {rng.Next(5, 50)} => {id}Kind.Small,\n        < {rng.Next(50, 500)} => {id}Kind.Medium,\n        _ => {id}Kind.Large,\n    }};\n\n");
        sb.Append($"    public string Describe() => string.Create(CultureInfo.InvariantCulture, $\"{{Name}}#{{Id}}:{{Value:F2}}\");\n}}\n\n");

        sb.Append($"public interface I{id}Service\n{{\n");
        sb.Append($"    {id}Model Create(int id);\n    double Score({id}Model model);\n    IReadOnlyList<{id}Model> Range(int from, int count);\n");
        sb.Append($"    Task<string?> FindNameAsync(int id, CancellationToken ct = default);\n}}\n\n");

        sb.Append($"public class {id}Service : I{id}Service\n{{\n");
        sb.Append($"    private readonly Dictionary<int, {id}Model> _cache = new();\n");
        for (var i = 0; i < deps.Count; i++) { sb.Append($"    private readonly I{deps[i].Id}Service _dep{i};\n"); }
        sb.Append($"\n    public {id}Service()\n    {{\n");
        for (var i = 0; i < deps.Count; i++) { sb.Append($"        _dep{i} = new {deps[i].Id}Service();\n"); }
        sb.Append("    }\n\n");

        sb.Append($"    public {id}Model Create(int id)\n    {{\n");
        sb.Append("        if (_cache.TryGetValue(id, out var cached)) { return cached; }\n");
        sb.Append($"        var value = id * {rng.Next(2, 90)}.5;\n");
        for (var i = 0; i < deps.Count; i++)
        {
            sb.Append($"        {deps[i].Id}Model part{i} = _dep{i}.Create(id + {i + 1});\n");
            sb.Append($"        value += part{i}.Value + _dep{i}.Score(part{i});\n");
        }
        sb.Append($"        var model = new {id}Model(id, \"{id}-\" + id.ToString(CultureInfo.InvariantCulture), value);\n");
        sb.Append("        _cache[id] = model;\n        return model;\n    }\n\n");

        sb.Append($"    public double Score({id}Model model)\n    {{\n");
        sb.Append($"        ArgumentNullException.ThrowIfNull(model);\n        var total = model.Kind == {id}Kind.Large ? model.Value / {rng.Next(2, 9)} : model.Value;\n");
        for (var i = 0; i < deps.Count; i++)
        {
            sb.Append($"        total += _dep{i}.Range(model.Id, {rng.Next(2, 6)}).Where(m => m.Kind != {deps[i].Id}Kind.None).Sum(m => m.Value);\n");
        }
        sb.Append("        return total;\n    }\n\n");

        sb.Append($"    public IReadOnlyList<{id}Model> Range(int from, int count) =>\n");
        sb.Append("        Enumerable.Range(from, Math.Max(0, count)).Select(Create).OrderBy(m => m.Value).ToList();\n\n");

        sb.Append("    public async Task<string?> FindNameAsync(int id, CancellationToken ct = default)\n    {\n");
        sb.Append("        await Task.Yield();\n        ct.ThrowIfCancellationRequested();\n");
        if (deps.Count > 0)
        {
            sb.Append($"        var other = await _dep0.FindNameAsync(id, ct).ConfigureAwait(false);\n");
            sb.Append("        var own = _cache.TryGetValue(id, out var model) ? model.Describe() : null;\n");
            sb.Append("        return own is null ? other : own + \"/\" + (other ?? \"-\");\n    }\n");
        }
        else
        {
            sb.Append("        return _cache.TryGetValue(id, out var model) ? model.Describe() : null;\n    }\n");
        }

        for (var i = 0; i < deps.Count; i++)
        {
            sb.Append($"\n    public Dictionary<{deps[i].Id}Kind, List<{id}Model>> GroupBy{i}(IEnumerable<{id}Model> models)\n    {{\n");
            sb.Append($"        var result = new Dictionary<{deps[i].Id}Kind, List<{id}Model>>();\n");
            sb.Append("        foreach (var model in models)\n        {\n");
            sb.Append($"            var kind = _dep{i}.Create(model.Id).Kind;\n");
            sb.Append("            if (!result.TryGetValue(kind, out var list)) { result[kind] = list = []; }\n");
            sb.Append("            list.Add(model);\n        }\n        return result;\n    }\n");
        }
        sb.Append("}\n\n");

        sb.Append($"public static class {id}Extensions\n{{\n");
        sb.Append($"    public static double Total(this IEnumerable<{id}Model> models) => models.Sum(m => m.Value);\n\n");
        sb.Append($"    public static T Best<T>(this I{id}Service service, IEnumerable<int> ids, Func<{id}Model, T> pick)\n        where T : notnull\n    {{\n");
        sb.Append("        var best = ids.Select(service.Create).MaxBy(service.Score);\n");
        sb.Append($"        return pick(best ?? service.Create({rng.Next(1, 1000)}));\n    }}\n");
        if (deps.Count > 0)
        {
            sb.Append($"\n    public static string Join(this {id}Model model, {deps[0].Id}Model other) =>\n");
            sb.Append("        model.Describe() + \"+\" + other.Describe() + (model.Value > other.Value ? \">\" : \"<=\");\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Runs <c>dotnet restore</c> on the generated solution and returns how long it took.</summary>
    public TimeSpan Restore()
    {
        var sw = Stopwatch.StartNew();
        // No node reuse, for the reason given in SampleSolution.Restore.
        var psi = new ProcessStartInfo("dotnet", $"restore {SolutionFileName} -nodeReuse:false") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeSpan.FromMinutes(30)))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("dotnet restore of the generated solution did not finish within 30 minutes.");
        }
        Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(10));
        var output = (stdout.IsCompletedSuccessfully ? stdout.Result : "") + (stderr.IsCompletedSuccessfully ? stderr.Result : "");
        if (p.ExitCode != 0) { throw new InvalidOperationException("restore of the generated solution failed: " + output); }
        return sw.Elapsed;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

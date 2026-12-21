using System.Diagnostics;
using Ass.Agent.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Cli.Tests.App;

/// <summary>
/// Runs only when the packages a tiny xunit + coverlet solution needs are already in the local NuGet cache: the test restores
/// offline (no package source at all) and must not fail on a machine that never restored them.
/// </summary>
public sealed class RequiresCachedCoverletFactAttribute : FactAttribute
{
    internal static readonly (string Id, string Version)[] Packages =
    [
        ("coverlet.collector", "6.0.4"), ("microsoft.net.test.sdk", "17.14.1"), ("xunit", "2.9.3"), ("xunit.runner.visualstudio", "3.1.4"),
    ];

    internal static string PackagesRoot =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    public RequiresCachedCoverletFactAttribute()
    {
        var missing = Packages.Where(p => !Directory.Exists(Path.Combine(PackagesRoot, p.Id, p.Version))).Select(p => $"{p.Id} {p.Version}").ToList();
        if (missing.Count > 0) Skip = $"Needs these packages in the local NuGet cache ({PackagesRoot}), the test restores offline: {string.Join(", ", missing)}.";
    }
}

/// <summary>
/// The one test that really runs <c>dotnet test</c> under coverlet: the real container, command policy, shell, store, git and outline
/// over a generated two-project solution. Slow (a build and a test run), so everything about it is checked in this single test.
/// </summary>
public class CoverageEndToEndTests
{
    private const string Library = """
        namespace Calc;

        public static class Maths
        {
            public static int Twice(int x)
            {
                return x * 2;
            }

            public static string Sign(int x)
            {
                if (x < 0)
                {
                    return "negative";
                }
                return "not negative";
            }

            public static int Unused(int x)
            {
                var y = x + 1;
                return y * y;
            }
        }
        """;

    private const string Tests = """
        using Calc;
        using Xunit;

        public class MathsTests
        {
            [Fact]
            public void Twice_doubles() => Assert.Equal(4, Maths.Twice(2));

            [Fact]
            public void Sign_of_a_positive_number() => Assert.Equal("not negative", Maths.Sign(1));
        }
        """;

    private static void Git(string root, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
    }

    private static async Task<string> Call(TestComposition app, string tool, params (string Key, object? Value)[] args)
    {
        var a = new AIFunctionArguments();
        foreach (var (k, v) in args) a[k] = v;
        var f = app.Services.GetServices<AITool>().Single(t => t.Name == tool);
        return (await ((AIFunction)f).InvokeAsync(a))?.ToString() ?? "";
    }

    [RequiresCachedCoverletFact]
    public async Task A_real_coverlet_run_is_measured_stored_reported_and_diffed()
    {
        await using var app = new TestComposition();
        // No package source: everything comes from the local cache, nothing from the network.
        app.Write("nuget.config", "<configuration><packageSources><clear /></packageSources></configuration>");
        app.Write("src/Calc/Calc.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup></Project>""");
        app.Write("src/Calc/Maths.cs", Library);
        app.Write("tests/Calc.Tests/Calc.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="coverlet.collector" Version="6.0.4" />
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                <ProjectReference Include="..\..\src\Calc\Calc.csproj" />
              </ItemGroup>
            </Project>
            """);
        app.Write("tests/Calc.Tests/MathsTests.cs", Tests);
        app.Write(".gitignore", "bin/\nobj/\nprog/\ndata/\n");
        Git(app.Root, "init", "-q");
        Git(app.Root, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "add", "-A");
        Git(app.Root, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base");

        // The workspace references a collector, so the group is offered.
        Assert.True(app.Get<IToolFeatureDetector>().Detect(new Ass.Application.Models.AssSettings()).Coverage);

        var run = await Call(app, "coverage_run", ("project", "tests/Calc.Tests"));

        Assert.StartsWith("All tests passed: passed 2, failed 0, skipped 0, total 2.", run);
        Assert.Contains("Coverage stored (1 report(s) merged, coverlet; only project tests/Calc.Tests).", run);
        Assert.Contains("1 file(s).", run);
        Assert.Contains("| src/Calc/Maths.cs", run);
        Assert.DoesNotContain("MathsTests.cs", run);                                    // the tests themselves are not measured
        Assert.True(File.Exists(Path.Combine(app.Root, ".ass", "coverage", "coverage.json")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(app.Root, ".ass", "coverage")));   // raw collector output deleted

        var summary = await Call(app, "coverage_report");
        Assert.StartsWith("Coverage measured just now (", summary);
        Assert.Contains("tests passed (2); only project tests/Calc.Tests).", summary);
        Assert.Contains("src/Calc/Calc.csproj:", summary);

        var file = await Call(app, "coverage_report", ("path", "src/Calc/Maths.cs"), ("mode", "file"));
        Assert.Contains("Uncovered lines: 13-14, 20-23", file);                          // the negative branch and all of Unused
        Assert.Contains("Partially covered branches (line: taken/total): 12: 1/2", file);

        var gaps = await Call(app, "coverage_report", ("path", "src/Calc"), ("mode", "gaps"));
        Assert.Contains("| Calc.Maths.Unused(int) | src/Calc/Maths.cs:19-23", gaps);
        Assert.Contains("never run | Calc.Maths.Unused(int)", gaps);
        Assert.Contains("| Calc.Maths.Sign(int) | src/Calc/Maths.cs:10-17", gaps);
        Assert.DoesNotContain("Twice", gaps);

        // Nothing changed since the commit: no changed lines, and the measurement is not part of the working-tree diff.
        Assert.EndsWith("No changed C# source lines.", await Call(app, "coverage_diff"));

        // An edit after the measurement: the tools must say so instead of reporting stale line numbers.
        app.Write("src/Calc/Maths.cs", Library.Replace("var y = x + 1;", "var y = x + 2;"));
        var diff = await Call(app, "coverage_diff");
        Assert.Contains("The measurement predates these changes", diff);
        Assert.Contains("src/Calc/Maths.cs: changed since measured; run coverage_run again", diff);
        Assert.Contains("This file changed since measured; run coverage_run again.", await Call(app, "coverage_report", ("path", "src/Calc/Maths.cs"), ("mode", "file")));

        // Put the text back: the fingerprint follows the content, so the stored numbers are valid again and the diff is empty.
        app.Write("src/Calc/Maths.cs", Library);
        Assert.Contains("Uncovered lines: 13-14, 20-23", await Call(app, "coverage_report", ("path", "src/Calc/Maths.cs"), ("mode", "file")));

        // An uncommitted change that IS measured: write the change first, measure, then diff.
        app.Write("src/Calc/Maths.cs", Library.Replace("return x * 2;", "var twice = x * 2;\n        return twice;"));
        Assert.StartsWith("All tests passed", await Call(app, "coverage_run", ("project", "tests/Calc.Tests")));
        Assert.Contains("2 of 2 changed coverable lines covered (100.0%).\n  src/Calc/Maths.cs: 2/2 covered", await Call(app, "coverage_diff", ("base", "head")));
    }
}

using Ass.Application.Features.NuGet;

namespace Ass.Application.Tests;

public class NuGetOutputParserTests
{
    private const string Search = """
        {
          "version": 2,
          "problems": [ { "level": "warning", "text": "Source 'corp' unreachable" } ],
          "searchResult": [
            {
              "sourceName": "nuget.org",
              "packages": [
                { "id": "Serilog", "latestVersion": "4.4.2", "totalDownloads": 3822715923, "owners": "serilog", "description": "Simple .NET logging", "projectUrl": "https://serilog.net/" },
                { "id": "Serilog.Sinks.File", "latestVersion": "8.0.0", "owners": "serilog" }
              ]
            },
            { "sourceName": "other", "packages": [ { "id": "serilog", "latestVersion": "4.0.0" } ] }
          ]
        }
        """;

    private const string Outdated = """
        {
          "version": 1,
          "parameters": "--outdated",
          "sources": [ "https://api.nuget.org/v3/index.json" ],
          "projects": [
            {
              "path": "/ws/src/App/App.csproj",
              "frameworks": [
                {
                  "framework": "net10.0",
                  "topLevelPackages": [ { "id": "Newtonsoft.Json", "requestedVersion": "12.0.1", "resolvedVersion": "12.0.1", "latestVersion": "13.0.4" } ],
                  "transitivePackages": [ { "id": "System.Memory", "resolvedVersion": "4.5.4", "latestVersion": "4.6.0" } ]
                }
              ]
            },
            { "path": "/ws/src/Lib/Lib.csproj", "problems": [ { "level": "error", "text": "No assets file was found. Please run restore." } ] }
          ]
        }
        """;

    private const string Vulnerable = """
        Some banner line
        {
          "version": 1,
          "parameters": "--vulnerable --include-transitive",
          "projects": [
            {
              "path": "/ws/src/App/App.csproj",
              "frameworks": [
                {
                  "framework": "net10.0",
                  "topLevelPackages": [
                    { "id": "Newtonsoft.Json", "requestedVersion": "12.0.1", "resolvedVersion": "12.0.1",
                      "vulnerabilities": [ { "severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-5crp-9r3c-p9vr" } ] }
                  ]
                }
              ]
            }
          ]
        }
        """;

    [Fact]
    public void Search_parses_hits_dedups_ids_and_keeps_problems()
    {
        var r = NuGetOutputParser.ParseSearch(Search)!;
        Assert.Equal(2, r.Hits.Count);
        Assert.Equal(new PackageSearchHit("Serilog", "4.4.2", 3822715923, "Simple .NET logging", "serilog"), r.Hits[0]);
        Assert.Null(r.Hits[1].Downloads);
        Assert.Equal(["warning: Source 'corp' unreachable"], r.Problems);
    }

    [Fact]
    public void Outdated_parses_top_level_and_transitive_with_relative_paths_and_project_problems()
    {
        var r = NuGetOutputParser.ParseList(Outdated, "/ws")!;
        Assert.Equal(2, r.Outdated.Count);
        Assert.Equal(new OutdatedPackage("src/App/App.csproj", "net10.0", "Newtonsoft.Json", "12.0.1", "12.0.1", "13.0.4", false), r.Outdated[0]);
        Assert.True(r.Outdated[1].Transitive);
        Assert.Empty(r.Vulnerable);
        Assert.Equal(["src/Lib/Lib.csproj: error: No assets file was found. Please run restore."], r.Problems);
    }

    [Fact]
    public void Vulnerable_skips_leading_text_and_reads_advisories()
    {
        var r = NuGetOutputParser.ParseList(Vulnerable, "/ws")!;
        Assert.Empty(r.Outdated);
        var v = Assert.Single(r.Vulnerable);
        Assert.Equal(("Newtonsoft.Json", "12.0.1", false), (v.Id, v.Resolved, v.Transitive));
        Assert.Equal(new Vulnerability("High", "https://github.com/advisories/GHSA-5crp-9r3c-p9vr"), Assert.Single(v.Vulnerabilities));
    }

    [Theory]
    [InlineData("")]
    [InlineData("error: Unable to load the service index")]
    [InlineData("{ broken json")]
    public void Non_json_returns_null(string text)
    {
        Assert.Null(NuGetOutputParser.ParseSearch(text));
        Assert.Null(NuGetOutputParser.ParseList(text, null));
    }
}

public class NuGetCommandsTests
{
    [Theory]
    [InlineData("json serializer", null, "dotnet package search \"json serializer\" --take 20 --format json --verbosity detailed")]
    [InlineData("Serilog", 5, "dotnet package search \"Serilog\" --take 5 --format json --verbosity detailed")]
    public void Search_command(string q, int? take, string expected) => Assert.Equal(expected, NuGetCommands.Search(q, take, false));

    [Fact]
    public void Commands_for_list_and_add()
    {
        Assert.Equal("dotnet list package --outdated --format json", NuGetCommands.ListOutdated(null, false));
        Assert.Equal("dotnet list App.slnx package --outdated --include-prerelease --format json", NuGetCommands.ListOutdated("App.slnx", true));
        Assert.Equal("dotnet list package --vulnerable --include-transitive --format json", NuGetCommands.ListVulnerable(null, true));
        Assert.Equal("dotnet add src/A/A.csproj package Foo.Bar --version 1.2.3", NuGetCommands.Add("src/A/A.csproj", "Foo.Bar", "1.2.3", false));
        Assert.Equal("dotnet add src/A/A.csproj package Foo --prerelease", NuGetCommands.Add("src/A/A.csproj", "Foo", null, true));
    }

    [Theory]
    [InlineData("a; rm -rf /", false)]
    [InlineData("--source x", false)]
    [InlineData("json \"x\"", false)]
    [InlineData("", false)]
    [InlineData("Newtonsoft.Json", true)]
    public void Query_validation(string q, bool ok) => Assert.Equal(ok, NuGetCommands.ValidateQuery(q) is null);

    [Fact]
    public void Add_validation_rejects_outside_and_odd_arguments()
    {
        Assert.Null(new NuGetAddCommand([new("src/A/A.csproj", "Foo", "1.0.0-beta.1")]).Validate());
        Assert.NotNull(new NuGetAddCommand([new("../A.csproj", "Foo")]).Validate());
        Assert.NotNull(new NuGetAddCommand([new("/etc/A.csproj", "Foo")]).Validate());
        Assert.NotNull(new NuGetAddCommand([new("src/A", "Foo")]).Validate());
        Assert.NotNull(new NuGetAddCommand([new("A.csproj", "Foo; ls")]).Validate());
        Assert.NotNull(new NuGetAddCommand([new("A.csproj", "-Foo")]).Validate());
        Assert.NotNull(new NuGetAddCommand([new("A.csproj", "Foo", "1.0 --source x")]).Validate());
        Assert.NotNull(new NuGetAddCommand([new("A.csproj", "Foo", "1.0.0", true)]).Validate());
        Assert.NotNull(new NuGetAddCommand([]).Validate());
        Assert.StartsWith("Package 2:", new NuGetAddCommand([new("A.csproj", "Foo"), null!]).Validate()!.Message);
        Assert.Contains("listed twice", new NuGetAddCommand([new("A.csproj", "Foo"), new("A.csproj", "foo", "2.0.0")]).Validate()!.Message);
        Assert.Null(new NuGetAddCommand([new("A.csproj", "Foo"), new("B.csproj", "Foo")]).Validate());
        Assert.NotNull(new NuGetSearchQuery("x", 0).Validate());
        Assert.NotNull(new NuGetSearchQuery("x", 101).Validate());
    }
}

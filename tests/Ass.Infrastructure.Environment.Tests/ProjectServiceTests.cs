using Ass.Application.Abstractions;

namespace Ass.Infrastructure.Environment.Tests;

public class ProjectServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private const string Lib = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n\n  <ItemGroup>\n    <PackageReference Include=\"Foo\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n";

    private static ProjectService Svc(TestDir d) => new(d.Workspace());

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Edit_preview_expires_and_is_dropped_with_the_conversation()
    {
        using var d = new TestDir();
        d.Write("a.csproj", Lib);
        var clock = new ManualClock();
        var s = new ProjectService(d.Workspace(), clock);
        ProjectEditOperation[] ops = [new("set_property", "Nullable", "enable")];

        var old = await s.PreviewEditAsync("a.csproj", ops, Ct);
        clock.Now += ProjectService.PreviewLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal("project.preview_not_found", (await s.ApplyEditAsync(old.Value.PreviewId, Ct)).Error?.Code);

        var cleared = await s.PreviewEditAsync("a.csproj", ops, Ct);
        s.ClearPreviews();
        Assert.Equal("project.preview_not_found", (await s.ApplyEditAsync(cleared.Value.PreviewId, Ct)).Error?.Code);

        var kept = await s.PreviewEditAsync("a.csproj", ops, Ct);
        clock.Now += TimeSpan.FromMinutes(5);   // a later turn
        Assert.True((await s.ApplyEditAsync(kept.Value.PreviewId, Ct)).IsSuccess);
        Assert.Contains("<Nullable>enable</Nullable>", File.ReadAllText(d.InRoot("a.csproj")));
    }

    private static string Edit(TestDir d, string path, params ProjectEditOperation[] ops)
    {
        var s = Svc(d);
        var p = s.PreviewEditAsync(path, ops, Ct).GetAwaiter().GetResult();
        Assert.True(p.IsSuccess, p.Error?.Message);
        Assert.True(s.ApplyEditAsync(p.Value.PreviewId, Ct).GetAwaiter().GetResult().IsSuccess);
        return File.ReadAllText(d.InRoot(path));
    }

    [Fact]
    public async Task Info_merges_build_props_and_central_package_versions()
    {
        using var d = new TestDir();
        d.Write("Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable><LangVersion>latest</LangVersion></PropertyGroup></Project>");
        d.Write("Directory.Packages.props", "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include=\"xunit\" Version=\"2.9.0\" /></ItemGroup></Project>");
        d.Write("src/Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net10.0;net8.0</TargetFrameworks><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
        d.Write("tests/Core.Tests/Core.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>" +
            "<ItemGroup><PackageReference Include=\"xunit\" /><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.0\" /><ProjectReference Include=\"..\\..\\src\\Core\\Core.csproj\" /></ItemGroup></Project>");
        d.Write("src/Core/obj/Ignored.csproj", "<Project/>");

        var r = await Svc(d).GetProjectInfoAsync(null, Ct);
        Assert.True(r.IsSuccess, r.Error?.Message);
        Assert.Equal(["Core", "Core.Tests"], r.Value.Select(p => p.Name));
        var core = r.Value[0];
        Assert.Equal(["net10.0", "net8.0"], core.TargetFrameworks);
        Assert.Equal("enable", core.Nullable);
        Assert.Equal("latest", core.LangVersion);
        Assert.False(core.IsTestProject);
        var tests = r.Value[1];
        Assert.True(tests.IsTestProject);
        Assert.Equal("Exe", tests.OutputType);
        Assert.Equal(["src/Core/Core.csproj"], tests.ProjectReferences);
        Assert.Contains(new PackageRefInfo("xunit", "2.9.0", true), tests.PackageReferences);
    }

    [Fact]
    public async Task Info_rejects_paths_outside_workspace_and_reads_slnx()
    {
        using var d = new TestDir();
        d.Write("../outside/x.csproj", "<Project/>");
        Assert.Equal("path.outside_root", (await Svc(d).GetProjectInfoAsync("../outside", Ct)).Error?.Code);
        d.Write("a/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        d.Write("s.slnx", "<Solution><Project Path=\"a/A.csproj\" /></Solution>");
        Assert.Equal(["A"], (await Svc(d).GetProjectInfoAsync("s.slnx", Ct)).Value.Select(p => p.Name));
    }

    [Fact]
    public async Task Graph_reports_cycles_layer_violations_and_namespace_uses()
    {
        using var d = new TestDir();
        d.Write("Domain/Domain.csproj", "<Project/>");
        d.Write("Domain/D.cs", "namespace My.Domain;\npublic class D {}\n");
        d.Write("Application/Application.csproj", "<Project><ItemGroup><ProjectReference Include=\"../Domain/Domain.csproj\"/></ItemGroup></Project>");
        d.Write("Application/A.cs", "using My.Domain;\nnamespace My.App;\npublic class A {}\n");
        d.Write("Infra/Infra.csproj", "<Project><ItemGroup><ProjectReference Include=\"../Application/Application.csproj\"/></ItemGroup></Project>");
        d.Write("Cli/Cli.csproj", "<Project><ItemGroup><ProjectReference Include=\"../Domain/Domain.csproj\"/><ProjectReference Include=\"../Infra/Infra.csproj\"/></ItemGroup></Project>");
        var g = await Svc(d).GetDependencyGraphAsync(null, ["Domain", "Application", "Infra", "Cli"], true, Ct);
        Assert.True(g.IsSuccess, g.Error?.Message);
        Assert.Empty(g.Value.Cycles);
        Assert.Contains(g.Value.LayerFindings, f => f.StartsWith("SKIPS LAYER") && f.Contains("Cli") && f.Contains("Domain"));
        Assert.Contains(g.Value.NamespaceUses, u => u is { FromProject: "Application", ToProject: "Domain", ToNamespace: "My.Domain" });

        d.Write("Domain/Domain.csproj", "<Project><ItemGroup><ProjectReference Include=\"../Cli/Cli.csproj\"/></ItemGroup></Project>");
        var cyc = await Svc(d).GetDependencyGraphAsync(null, ["Domain", "Application", "Infra", "Cli"], false, Ct);
        Assert.Single(cyc.Value.Cycles);
        Assert.Contains(cyc.Value.LayerFindings, f => f.StartsWith("VIOLATION") && f.Contains("Domain"));
    }

    [Fact]
    public void Edit_preserves_formatting_and_adds_items()
    {
        using var d = new TestDir();
        d.Write("a.csproj", Lib);
        var text = Edit(d, "a.csproj",
            new("set_property", "Nullable", "enable"),
            new("add_package_reference", "Bar", "2.0.0"),
            new("add_project_reference", "x", "../B/B.csproj"),
            new("add_item", "InternalsVisibleTo", "My.Tests"));
        Assert.Contains("    <TargetFramework>net10.0</TargetFramework>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>", text);
        Assert.Contains("    <PackageReference Include=\"Foo\" Version=\"1.0.0\" />\n    <PackageReference Include=\"Bar\" Version=\"2.0.0\" />", text);
        Assert.Contains("<ProjectReference Include=\"..\\B\\B.csproj\" />", text);
        Assert.Contains("<InternalsVisibleTo Include=\"My.Tests\" />", text);
        Assert.EndsWith("</Project>\n", text);
        Assert.StartsWith("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>", text);
    }

    [Fact]
    public void Edit_updates_removes_and_drops_empty_groups_and_keeps_crlf()
    {
        using var d = new TestDir();
        d.Write("a.csproj", Lib.Replace("\n", "\r\n"));
        var text = Edit(d, "a.csproj", new("set_property", "TargetFramework", "net8.0"), new("remove_package_reference", "Foo"));
        Assert.Contains("net8.0", text);
        Assert.DoesNotContain("Foo", text);
        Assert.DoesNotContain("ItemGroup", text);
        Assert.DoesNotContain("\n\n\n", text);
        Assert.Equal(text.Count(c => c == '\n'), text.Split("\r\n").Length - 1);
    }

    [Fact]
    public void Edit_central_packages_file_uses_package_version()
    {
        using var d = new TestDir();
        d.Write("Directory.Packages.props", "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"Foo\" Version=\"1.0\" />\n  </ItemGroup>\n</Project>\n");
        var text = Edit(d, "Directory.Packages.props", new("add_package_reference", "Bar", "3.1"), new("add_package_reference", "Foo", "1.1"));
        Assert.Contains("<PackageVersion Include=\"Bar\" Version=\"3.1\" />", text);
        Assert.Contains("<PackageVersion Include=\"Foo\" Version=\"1.1\" />", text);
    }

    [Fact]
    public async Task Edit_failures_and_safety()
    {
        using var d = new TestDir();
        d.Write("a.csproj", Lib);
        d.Write("a.cs", "class A {}");
        d.Write("bad.csproj", "<Project");
        var s = Svc(d);
        Assert.Equal("path.outside_root", (await s.PreviewEditAsync("../outside/a.csproj", [new("set_property", "A", "b")], Ct)).Error?.Code);
        Assert.Equal("project.unsupported", (await s.PreviewEditAsync("a.cs", [new("set_property", "A", "b")], Ct)).Error?.Code);
        Assert.Equal("project.invalid_xml", (await s.PreviewEditAsync("bad.csproj", [new("set_property", "A", "b")], Ct)).Error?.Code);
        Assert.Equal("project.edit_failed", (await s.PreviewEditAsync("a.csproj", [new("remove_package_reference", "Nope")], Ct)).Error?.Code);
        Assert.Equal("project.no_change", (await s.PreviewEditAsync("a.csproj", [new("add_package_reference", "Foo", "1.0.0")], Ct)).Error?.Code);
        Assert.Equal("project.preview_not_found", (await s.ApplyEditAsync("nope", Ct)).Error?.Code);
    }

    [Fact]
    public async Task Apply_detects_stale_file_and_preview_does_not_write()
    {
        using var d = new TestDir();
        d.Write("a.csproj", Lib);
        var s = Svc(d);
        var p = await s.PreviewEditAsync("a.csproj", [new("set_property", "Nullable", "enable")], Ct);
        Assert.Equal(Lib, File.ReadAllText(d.InRoot("a.csproj")));
        Assert.Contains("+    <Nullable>enable</Nullable>", p.Value.Diffs[0].UnifiedDiff);
        d.Write("a.csproj", Lib + "<!-- changed -->");
        Assert.Equal("project.stale", (await s.ApplyEditAsync(p.Value.PreviewId, Ct)).Error?.Code);
    }

    [Fact]
    public async Task Info_for_many_projects_sharing_props_matches_one_project_at_a_time()
    {
        using var d = new TestDir();
        d.Write("Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable><LangVersion>latest</LangVersion></PropertyGroup><ItemGroup><PackageReference Include=\"Shared\" Version=\"1.0\" /></ItemGroup></Project>");
        d.Write("Directory.Packages.props", "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include=\"xunit\" Version=\"2.9.0\" /></ItemGroup></Project>");
        d.Write("src/Directory.Build.props", "<Project><PropertyGroup><LangVersion>13</LangVersion></PropertyGroup><PropertyGroup Condition=\"'$(X)'==''\"><Y>1</Y></PropertyGroup></Project>");
        d.Write("src/A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
        d.Write("src/B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>disable</Nullable></PropertyGroup></Project>");
        d.Write("src/A/Nested/N.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        d.Write("tests/T/T.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
        d.Write("tests/Directory.Build.props", "<Project><broken");

        var s = Svc(d);
        var together = (await s.GetProjectInfoAsync(null, Ct)).Value;
        Assert.Equal(["A", "N", "B", "T"], together.Select(p => p.Name));
        foreach (var p in together)
        {
            var alone = (await s.GetProjectInfoAsync(p.Path, Ct)).Value.Single();
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(alone), System.Text.Json.JsonSerializer.Serialize(p));
        }
        Assert.Equal("13", together[0].LangVersion);
        Assert.Equal("disable", together[2].Nullable);
        Assert.Equal("latest", together[3].LangVersion);
        Assert.Contains(new PackageRefInfo("Shared", "1.0", false), together[0].PackageReferences);
        Assert.Contains(together[0].Notes, n => n.Contains("src/Directory.Build.props"));

        // Nothing is remembered between requests: an edited props file shows up in the next one.
        d.Write("Directory.Build.props", "<Project><PropertyGroup><Nullable>annotations</Nullable></PropertyGroup></Project>");
        Assert.Equal("annotations", (await s.GetProjectInfoAsync(null, Ct)).Value[0].Nullable);
    }

    [Fact]
    public async Task Apply_replaces_the_file_through_a_temp_file_keeping_bom_mode_and_leaving_nothing_behind()
    {
        using var d = new TestDir();
        var path = d.InRoot("p/a.csproj");
        Directory.CreateDirectory(d.InRoot("p"));
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(Lib.Replace("\n", "\r\n"))]);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        // A reader that opened the file before the edit keeps seeing the complete old content: the file is swapped, not rewritten in place.
        using var reader = OperatingSystem.IsWindows() ? null : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var s = Svc(d);
        var preview = await s.PreviewEditAsync("p/a.csproj", [new("set_property", "Nullable", "enable")], Ct);
        Assert.True((await s.ApplyEditAsync(preview.Value.PreviewId, Ct)).IsSuccess);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("<Nullable>enable</Nullable>\r\n", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        Assert.Equal(["a.csproj"], Directory.GetFileSystemEntries(d.InRoot("p")).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(path));
            using var sr = new StreamReader(reader!);
            Assert.Equal(Lib.Replace("\n", "\r\n"), sr.ReadToEnd());
        }
        Assert.Equal("project.preview_not_found", (await s.ApplyEditAsync(preview.Value.PreviewId, Ct)).Error?.Code);
    }
}

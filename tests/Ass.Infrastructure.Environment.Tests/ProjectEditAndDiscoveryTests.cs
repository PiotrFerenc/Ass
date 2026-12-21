using Ass.Application.Abstractions;

namespace Ass.Infrastructure.Environment.Tests;

public class ProjectXmlEditorTests
{
    private static (string? Text, string? Error, IReadOnlyList<string> Log) Apply(string xml, string fileName, params ProjectEditOperation[] ops)
    {
        var r = ProjectXmlEditor.Apply(xml, xml.Contains("\r\n"), fileName, ops, out var log);
        return (r.IsSuccess ? r.Value : null, r.IsFailure ? $"{r.Error!.Code}: {r.Error.Message}" : null, log);
    }

    private const string Two = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n\n  <ItemGroup>\n    <PackageReference Include=\"Foo\" Version=\"1.0.0\" />\n    <PackageReference Include=\"Bar\">\n      <Version>2.0.0</Version>\n    </PackageReference>\n    <PackageReference Include=\"Bare\" />\n  </ItemGroup>\n</Project>\n";

    [Theory]
    [InlineData("<Solution><Project Path=\"a.csproj\" /></Solution>")]
    [InlineData("<project />")]
    public void Root_element_must_be_Project(string xml)
    {
        var (text, error, _) = Apply(xml, "a.csproj", new ProjectEditOperation("set_property", "A", "b"));
        Assert.Null(text);
        Assert.StartsWith("project.invalid_xml: 'a.csproj' is not an MSBuild project file", error);
    }

    [Theory]
    [InlineData("set_property", "1Bad", "invalid property name.")]
    [InlineData("set_property", "has space", "invalid property name.")]
    [InlineData("set_property", "a<b", "invalid property name.")]
    [InlineData("set_property", "ns:Name", "invalid property name.")]
    [InlineData("add_item", "-Item", "invalid item type.")]
    [InlineData("add_item", "It em", "invalid item type.")]
    [InlineData("rename_everything", "X", "unsupported operation.")]
    public void Names_that_are_not_xml_names_and_unknown_operations_fail_the_edit(string op, string name, string message)
    {
        var (text, error, _) = Apply(Two, "a.csproj", new ProjectEditOperation(op, name, "v"));
        Assert.Null(text);
        Assert.Equal($"project.edit_failed: {op} '{name}': {message}", error);
    }

    [Fact]
    public void Set_property_changes_the_last_unconditioned_one_and_leaves_conditioned_ones_alone()
    {
        const string xml = "<Project>\n  <PropertyGroup Condition=\"'$(C)'=='Debug'\">\n    <Nullable>disable</Nullable>\n  </PropertyGroup>\n  <PropertyGroup>\n    <Nullable>annotations</Nullable>\n    <Nullable Condition=\"'$(X)'=='1'\">warnings</Nullable>\n  </PropertyGroup>\n  <PropertyGroup>\n    <Nullable>annotations</Nullable>\n  </PropertyGroup>\n</Project>\n";
        var (text, _, log) = Apply(xml, "a.csproj", new ProjectEditOperation("set_property", "Nullable", "enable"));
        Assert.Equal(xml.Remove(xml.LastIndexOf("annotations", StringComparison.Ordinal), "annotations".Length).Insert(xml.LastIndexOf("annotations", StringComparison.Ordinal), "enable"), text);
        Assert.Equal(["set Nullable=enable"], log);

        var (same, _, sameLog) = Apply(xml, "a.csproj", new ProjectEditOperation("set_property", "Nullable", "annotations"));
        Assert.Equal(xml, same);
        Assert.Equal(["Nullable already 'annotations'"], sameLog);
    }

    [Fact]
    public void Set_property_only_known_under_a_condition_is_added_to_the_first_unconditioned_group()
    {
        const string xml = "<Project>\n  <PropertyGroup Condition=\"'$(C)'=='Debug'\">\n    <Nullable>disable</Nullable>\n  </PropertyGroup>\n  <PropertyGroup>\n    <A>1</A>\n  </PropertyGroup>\n</Project>\n";
        var (text, _, log) = Apply(xml, "a.csproj", new ProjectEditOperation("set_property", "Nullable", "enable"));
        Assert.Contains("    <Nullable>disable</Nullable>\n", text);
        Assert.Contains("    <A>1</A>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>", text);
        Assert.Equal(["added Nullable=enable"], log);
    }

    [Fact]
    public void Set_property_creates_a_property_group_at_the_top_when_there_is_none()
    {
        const string xml = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <Compile Remove=\"x.cs\" />\n  </ItemGroup>\n</Project>\n";
        var (text, _, _) = Apply(xml, "a.csproj", new ProjectEditOperation("set_property", "Nullable", "enable"));
        Assert.Equal("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n\n  <ItemGroup>\n    <Compile Remove=\"x.cs\" />\n  </ItemGroup>\n</Project>\n", text);

        // only a conditioned group exists: it is not reused
        const string conditioned = "<Project>\n  <PropertyGroup Condition=\"'$(C)'=='Debug'\">\n    <A>1</A>\n  </PropertyGroup>\n</Project>\n";
        var (text2, _, _) = Apply(conditioned, "a.csproj", new ProjectEditOperation("set_property", "B", "2"));
        Assert.StartsWith("<Project>\n  <PropertyGroup>\n    <B>2</B>\n  </PropertyGroup>\n\n  <PropertyGroup Condition=", text2);
        Assert.Contains("    <A>1</A>\n", text2);
    }

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\" />")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"></Project>")]
    public void Edits_of_an_empty_project_produce_indented_groups(string xml)
    {
        var (text, _, _) = Apply(xml, "a.csproj", new ProjectEditOperation("set_property", "Nullable", "enable"), new ProjectEditOperation("add_package_reference", "Foo", "1.0"));
        Assert.Equal("<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n\n  <ItemGroup>\n    <PackageReference Include=\"Foo\" Version=\"1.0\" />\n  </ItemGroup>\n</Project>", text);
    }

    [Fact]
    public void Add_package_reference_updates_the_version_where_it_is_written_and_is_idempotent()
    {
        var (text, _, log) = Apply(Two, "a.csproj",
            new ProjectEditOperation("add_package_reference", "foo", "1.5.0"),      // attribute, id compared ignoring case
            new ProjectEditOperation("add_package_reference", "Bar", "2.5.0"),      // child element
            new ProjectEditOperation("add_package_reference", "Bare", "3.0.0"),     // no version yet
            new ProjectEditOperation("add_package_reference", "Foo"),               // no version asked: nothing to do
            new ProjectEditOperation("add_package_reference", "Bar", "2.5.0"),      // same version: nothing to do
            new ProjectEditOperation("add_package_reference", "NoVersion"));
        Assert.Contains("<PackageReference Include=\"Foo\" Version=\"1.5.0\" />", text);
        Assert.Contains("<PackageReference Include=\"Bar\">\n      <Version>2.5.0</Version>\n    </PackageReference>", text);
        Assert.Contains("<PackageReference Include=\"Bare\" Version=\"3.0.0\" />", text);
        Assert.Contains("    <PackageReference Include=\"Bare\" Version=\"3.0.0\" />\n    <PackageReference Include=\"NoVersion\" />\n  </ItemGroup>", text);
        Assert.Equal(
        [
            "updated foo 1.0.0 -> 1.5.0", "updated Bar 2.0.0 -> 2.5.0", "updated Bare  -> 3.0.0", "PackageReference Foo already present",
            "PackageReference Bar already present", "added PackageReference NoVersion",
        ], log);
    }

    [Fact]
    public void Central_package_file_requires_a_version_and_edits_package_versions_only()
    {
        const string props = "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"Foo\" Version=\"1.0\" />\n    <PackageReference Include=\"Global\" Version=\"9\" />\n  </ItemGroup>\n</Project>\n";
        foreach (var name in new[] { "Directory.Packages.props", "DIRECTORY.PACKAGES.PROPS" })
        {
            var (_, error, _) = Apply(props, name, new ProjectEditOperation("add_package_reference", "New"));
            Assert.Equal("project.edit_failed: add_package_reference 'New': a version (value) is required in Directory.Packages.props.", error);
            Assert.Equal("project.edit_failed: add_package_reference 'New': a version (value) is required in Directory.Packages.props.", Apply(props, name, new ProjectEditOperation("add_package_reference", "New", " ")).Error);

            var (text, _, log) = Apply(props, name, new ProjectEditOperation("remove_package_reference", "Foo"));
            Assert.DoesNotContain("PackageVersion", text);
            Assert.Contains("<PackageReference Include=\"Global\" Version=\"9\" />", text);
            Assert.Equal(["removed PackageVersion Foo"], log);
            // the global PackageReference in that file is not what remove_package_reference means there
            Assert.Equal("project.edit_failed: remove_package_reference 'Global': no PackageVersion 'Global' found.", Apply(props, name, new ProjectEditOperation("remove_package_reference", "Global")).Error);
        }
        // any other props file keeps using PackageReference
        Assert.Contains("<PackageReference Include=\"New\" />", Apply(props, "Directory.Build.props", new ProjectEditOperation("add_package_reference", "New")).Text);
    }

    [Fact]
    public void Project_references_are_compared_whatever_the_slashes_case_and_padding()
    {
        const string xml = "<Project>\n  <ItemGroup>\n    <ProjectReference Include=\"..\\Core\\Core.csproj\" />\n    <ProjectReference Include=\" ../Data/Data.csproj \" />\n  </ItemGroup>\n</Project>\n";
        var (same, _, log) = Apply(xml, "a.csproj", new ProjectEditOperation("add_project_reference", "x", "../core/CORE.csproj"), new ProjectEditOperation("add_project_reference", "x", "..\\Data\\Data.csproj"));
        Assert.Equal(xml, same);
        Assert.Equal(["ProjectReference ../core/CORE.csproj already present", "ProjectReference ..\\Data\\Data.csproj already present"], log);

        var (removed, _, _) = Apply(xml, "a.csproj", new ProjectEditOperation("remove_project_reference", "x", "../Core/Core.csproj"));
        Assert.Equal("<Project>\n  <ItemGroup>\n    <ProjectReference Include=\" ../Data/Data.csproj \" />\n  </ItemGroup>\n</Project>\n", removed);

        Assert.Equal("project.edit_failed: remove_project_reference 'x': no ProjectReference '../Nope/Nope.csproj' found.",
            Apply(xml, "a.csproj", new ProjectEditOperation("remove_project_reference", "x", "../Nope/Nope.csproj")).Error);
    }

    [Fact]
    public void Items_are_added_to_the_last_unconditioned_group_of_their_type_and_removed_by_include()
    {
        const string xml = "<Project>\n  <ItemGroup>\n    <Using Include=\"System.IO\" />\n  </ItemGroup>\n  <ItemGroup Condition=\"'$(C)'=='Debug'\">\n    <Using Include=\"Debug.Only\" />\n  </ItemGroup>\n</Project>\n";
        var (text, _, log) = Apply(xml, "a.csproj",
            new ProjectEditOperation("add_item", "Using", "System.Linq"),
            new ProjectEditOperation("add_item", "Using", null, "Xunit"),            // 'include' is accepted in place of 'value'
            new ProjectEditOperation("add_item", "Using", "system.io"),              // already there (case ignored)
            new ProjectEditOperation("add_item", "Content", "data.json"));           // new item type: new group at the end
        Assert.Equal("<Project>\n  <ItemGroup>\n    <Using Include=\"System.IO\" />\n    <Using Include=\"System.Linq\" />\n    <Using Include=\"Xunit\" />\n  </ItemGroup>\n  <ItemGroup Condition=\"'$(C)'=='Debug'\">\n    <Using Include=\"Debug.Only\" />\n  </ItemGroup>\n\n  <ItemGroup>\n    <Content Include=\"data.json\" />\n  </ItemGroup>\n</Project>\n", text);
        Assert.Equal(["added Using System.Linq", "added Using Xunit", "Using system.io already present", "added Content data.json"], log);

        var (removed, _, _) = Apply(text!, "a.csproj", new ProjectEditOperation("remove_item", "Using", "Xunit"), new ProjectEditOperation("remove_item", "Content", null, "data.json"));
        Assert.Equal("<Project>\n  <ItemGroup>\n    <Using Include=\"System.IO\" />\n    <Using Include=\"System.Linq\" />\n  </ItemGroup>\n  <ItemGroup Condition=\"'$(C)'=='Debug'\">\n    <Using Include=\"Debug.Only\" />\n  </ItemGroup>\n</Project>\n", removed);
        Assert.Equal("project.edit_failed: remove_item 'Using': no Using 'Nope' found.", Apply(xml, "a.csproj", new ProjectEditOperation("remove_item", "Using", "Nope")).Error);
    }

    [Fact]
    public void A_failing_operation_fails_the_whole_edit_after_earlier_ones_were_logged()
    {
        var (text, error, log) = Apply(Two, "a.csproj", new ProjectEditOperation("set_property", "Nullable", "enable"), new ProjectEditOperation("remove_package_reference", "Nope"));
        Assert.Null(text);
        Assert.Equal("project.edit_failed: remove_package_reference 'Nope': no PackageReference 'Nope' found.", error);
        Assert.Equal(["added Nullable=enable"], log);
    }

    [Fact]
    public void Declaration_comments_namespace_and_line_endings_survive_an_edit()
    {
        const string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<!-- header -->\r\n<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n  <PropertyGroup>\r\n    <!-- keep me -->\r\n    <A>1 &amp; 2</A>\r\n  </PropertyGroup>\r\n</Project>\r\n";
        var (text, _, _) = Apply(xml, "old.csproj", new ProjectEditOperation("set_property", "B", "x<y"), new ProjectEditOperation("add_package_reference", "Foo", "1.0"));
        Assert.Equal("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<!-- header -->\r\n<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n  <PropertyGroup>\r\n    <!-- keep me -->\r\n    <A>1 &amp; 2</A>\r\n    <B>x&lt;y</B>\r\n  </PropertyGroup>\r\n\r\n  <ItemGroup>\r\n    <PackageReference Include=\"Foo\" Version=\"1.0\" />\r\n  </ItemGroup>\r\n</Project>\r\n", text);
    }
}

public class ProjectDiscoveryTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static ProjectService Svc(TestDir d) => new(d.Workspace());

    [Fact]
    public async Task Info_path_must_be_a_project_solution_or_directory_with_projects()
    {
        using var d = new TestDir();
        d.Write("readme.md", "x");
        d.Write("empty/keep.txt", "x");
        d.Write("bin/Hidden.csproj", "<Project/>");
        var s = Svc(d);
        Assert.Equal("project.unsupported", (await s.GetProjectInfoAsync("readme.md", Ct)).Error?.Code);
        Assert.Equal("file.not_found", (await s.GetProjectInfoAsync("nope", Ct)).Error?.Code);
        Assert.Equal("project.none", (await s.GetProjectInfoAsync("empty", Ct)).Error?.Code);
        Assert.Equal("project.none", (await s.GetProjectInfoAsync(null, Ct)).Error?.Code);       // bin/ is never searched
        Assert.Equal("project.none", (await s.GetProjectInfoAsync("  ", Ct)).Error?.Code);
        // ... but a project named explicitly is read wherever it is
        Assert.Equal(["Hidden"], (await s.GetProjectInfoAsync(" bin/Hidden.csproj ", Ct)).Value.Select(p => p.Name));
    }

    [Fact]
    public async Task Discovery_finds_every_project_kind_and_skips_tool_directories_and_links()
    {
        using var d = new TestDir();
        d.Write("a/A.CSPROJ", "<Project/>");
        d.Write("b/B.fsproj", "<Project/>");
        d.Write("c/C.vbproj", "<Project/>");
        d.Write("c/notes.proj", "<Project/>");
        foreach (var skipped in new[] { "obj", ".git", ".ass", "node_modules", ".vs", ".idea", "BIN" }) d.Write($"{skipped}/X.csproj", "<Project/>");
        File.WriteAllText(Path.Combine(d.Outside, "Out.csproj"), "<Project/>");
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(d.InRoot("linked"), d.Outside);

        var infos = (await Svc(d).GetProjectInfoAsync(null, Ct)).Value;
        Assert.Equal(["a/A.CSPROJ", "b/B.fsproj", "c/C.vbproj"], infos.Select(p => p.Path));
        Assert.All(infos, p => Assert.Equal("(none)", p.Sdk));
    }

    [Fact]
    public async Task Sln_file_lists_projects_and_ignores_missing_outside_and_non_project_entries()
    {
        using var d = new TestDir();
        d.Write("src/A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        d.Write("src/B/B.fsproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(d.Outside, "Out.csproj"), "<Project/>");
        d.Write("App.sln",
            "Microsoft Visual Studio Solution File, Format Version 12.00\n" +
            "Project(\"{FAE04EC0}\") = \"A\", \"src\\A\\A.csproj\", \"{1}\"\nEndProject\n" +
            "Project(\"{F2A71F9B}\") = \"B\", \"src\\B\\B.fsproj\", \"{2}\"\nEndProject\n" +
            "Project(\"{FAE04EC0}\") = \"Gone\", \"src\\Gone\\Gone.csproj\", \"{3}\"\nEndProject\n" +
            "Project(\"{FAE04EC0}\") = \"Out\", \"..\\outside\\Out.csproj\", \"{4}\"\nEndProject\n" +
            "Project(\"{2150E333}\") = \"Solution Items\", \"Solution Items\", \"{5}\"\nEndProject\n");
        var infos = (await Svc(d).GetProjectInfoAsync("App.sln", Ct)).Value;
        Assert.Equal(["src/A/A.csproj", "src/B/B.fsproj"], infos.Select(p => p.Path));
    }

    [Fact]
    public async Task Solution_that_is_broken_or_lists_nothing_readable_fails_with_a_code()
    {
        using var d = new TestDir();
        File.WriteAllText(Path.Combine(d.Outside, "Out.csproj"), "<Project/>");
        d.Write("broken.slnx", "<Solution><Project");
        d.Write("empty.slnx", "<Solution><Folder Name=\"/x/\" /><Project /></Solution>");
        d.Write("outside.slnx", "<Solution><Project Path=\"../outside/Out.csproj\" /><Project Path=\"gone/Gone.csproj\" /><Project Path=\"readme.md\" /></Solution>");
        d.Write("readme.md", "x");
        d.Write("empty.sln", "Microsoft Visual Studio Solution File\n");
        var s = Svc(d);
        Assert.Equal("project.invalid_xml", (await s.GetProjectInfoAsync("broken.slnx", Ct)).Error?.Code);
        Assert.Equal("project.none", (await s.GetProjectInfoAsync("empty.slnx", Ct)).Error?.Code);
        Assert.Equal("project.none", (await s.GetProjectInfoAsync("outside.slnx", Ct)).Error?.Code);
        Assert.Equal("project.none", (await s.GetProjectInfoAsync("empty.sln", Ct)).Error?.Code);
    }

    [Fact]
    public async Task One_unreadable_project_fails_the_request_and_names_the_file()
    {
        using var d = new TestDir();
        d.Write("a/A.csproj", "<Project/>");
        d.Write("b/B.csproj", "<Project><broken");
        var r = await Svc(d).GetProjectInfoAsync(null, Ct);
        Assert.Equal("project.invalid_xml", r.Error?.Code);
        Assert.Contains("'b/B.csproj'", r.Error!.Message);
    }

    [Fact]
    public async Task Info_reads_versions_sdk_and_flags_from_every_place_msbuild_allows()
    {
        using var d = new TestDir();
        d.Write("Directory.Packages.props", "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>" +
            "<ItemGroup><PackageVersion Include=\"Central\" Version=\"1.0\" /><PackageVersion Include=\"ChildVer\"><Version>2.0</Version></PackageVersion><PackageVersion Include=\"NoVer\" /><PackageVersion Version=\"9\" /></ItemGroup></Project>");
        d.Write("p/P.csproj", "<Project><Sdk Name=\"Microsoft.NET.Sdk.Web\" /><PropertyGroup><TargetFramework> net10.0 </TargetFramework><IsTestProject>TRUE</IsTestProject>" +
            "<Nullable Condition=\"'$(X)'=='1'\">disable</Nullable></PropertyGroup>" +
            "<PropertyGroup Condition=\"'$(C)'=='Debug'\"><LangVersion>preview</LangVersion></PropertyGroup>" +
            "<ItemGroup><PackageReference Include=\"central\" /><PackageReference Include=\"ChildVer\" /><PackageReference Include=\"NoVer\" /><PackageReference Include=\"Unknown\" />" +
            "<PackageReference Include=\"Override\" VersionOverride=\"7.0\" Version=\"1.0\" /><PackageReference Include=\"Element\"><Version>3.0</Version></PackageReference>" +
            "<PackageReference Update=\"NoInclude\" Version=\"1\" /><PackageReference Include=\"Cond\" Version=\"1\" Condition=\"'$(X)'=='1'\" />" +
            "<ProjectReference Include=\"..\\q\\Q.csproj\" /><ProjectReference Update=\"x\" /></ItemGroup>" +
            "<ItemGroup Condition=\"'$(C)'=='Debug'\"><PackageReference Include=\"DebugOnly\" Version=\"1\" /><ProjectReference Include=\"..\\r\\R.csproj\" /></ItemGroup></Project>");

        var p = (await Svc(d).GetProjectInfoAsync("p/P.csproj", Ct)).Value.Single();
        Assert.Equal("Microsoft.NET.Sdk.Web", p.Sdk);
        Assert.Equal(["net10.0"], p.TargetFrameworks);
        Assert.True(p.IsTestProject);
        Assert.True(p.ManagePackagesCentrally);
        Assert.Null(p.Nullable);
        Assert.Null(p.LangVersion);
        Assert.Null(p.OutputType);
        Assert.Equal(["q/Q.csproj"], p.ProjectReferences);
        Assert.Equal(
        [
            new PackageRefInfo("central", "1.0", true), new PackageRefInfo("ChildVer", "2.0", true), new PackageRefInfo("NoVer", "", true), new PackageRefInfo("Unknown", null, false),
            new PackageRefInfo("Override", "7.0", false), new PackageRefInfo("Element", "3.0", false),
        ], p.PackageReferences);
    }

    [Fact]
    public async Task Central_versions_are_used_only_when_central_management_is_on_and_the_packages_file_can_turn_it_off()
    {
        using var d = new TestDir();
        d.Write("Directory.Packages.props", "<Project><ItemGroup><PackageVersion Include=\"Foo\" Version=\"1.0\" /></ItemGroup></Project>");
        d.Write("a/A.csproj", "<Project><ItemGroup><PackageReference Include=\"Foo\" /></ItemGroup></Project>");
        d.Write("b/Directory.Packages.props", "<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include=\"Foo\" Version=\"2.0\" /></ItemGroup></Project>");
        d.Write("b/B.csproj", "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageReference Include=\"Foo\" /></ItemGroup></Project>");
        d.Write("c/Directory.Packages.props", "<Project><broken");
        d.Write("c/C.csproj", "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageReference Include=\"Foo\" /></ItemGroup></Project>");

        var infos = (await Svc(d).GetProjectInfoAsync(null, Ct)).Value;
        Assert.Equal([false, false, true], infos.Select(p => p.ManagePackagesCentrally));
        // not centrally managed, switched off by the nearest packages file, and a nearest packages file that cannot be read
        Assert.All(infos, p => Assert.Equal(new PackageRefInfo("Foo", null, false), p.PackageReferences.Single()));
    }

    [Fact]
    public async Task Graph_reports_references_outside_the_set_self_references_and_unassigned_layers()
    {
        using var d = new TestDir();
        d.Write("src/App.Domain/App.Domain.csproj", "<Project><ItemGroup><ProjectReference Include=\"App.Domain.csproj\" /></ItemGroup></Project>");
        d.Write("src/App.Web/App.Web.csproj", "<Project><ItemGroup><ProjectReference Include=\"../App.Domain/App.Domain.csproj\" /><ProjectReference Include=\"..\\App.Domain\\App.Domain.csproj\" />" +
            "<ProjectReference Include=\"../../other/Shared/Shared.csproj\" /></ItemGroup></Project>");
        d.Write("src/Tools/Tools.csproj", "<Project/>");
        d.Write("other/Shared/Shared.csproj", "<Project/>");

        var g = (await Svc(d).GetDependencyGraphAsync("src", ["domain", "web"], false, Ct)).Value;
        Assert.Equal(["App.Domain", "App.Web", "Shared", "Tools"], g.Projects);
        Assert.Equal([new GraphEdge("App.Domain", "App.Domain"), new GraphEdge("App.Web", "App.Domain"), new GraphEdge("App.Web", "Shared")], g.Edges);
        Assert.Equal([["App.Domain"]], g.Cycles);                                    // a project that references itself is a cycle of one
        Assert.Empty(g.LayerFindings);                                                // Web -> Domain is the allowed direction, adjacent layers
        Assert.Equal(["App.Web references Shared which is outside the analysed set.", "Not assigned to any layer (ignored): Shared, Tools"], g.Notes);
        Assert.Empty(g.NamespaceUses);

        // without layers there is nothing to assign, and the graph of a failing path fails the same way as project info
        var plain = (await Svc(d).GetDependencyGraphAsync("src", null, false, Ct)).Value;
        Assert.Empty(plain.LayerFindings);
        Assert.Equal(["App.Web references Shared which is outside the analysed set."], plain.Notes);
        Assert.Equal("file.not_found", (await Svc(d).GetDependencyGraphAsync("nope", null, true, Ct)).Error?.Code);
    }

    [Fact]
    public async Task Graph_finds_a_cycle_through_several_projects_next_to_an_acyclic_part()
    {
        using var d = new TestDir();
        d.Write("A/A.csproj", "<Project><ItemGroup><ProjectReference Include=\"../B/B.csproj\" /></ItemGroup></Project>");
        d.Write("B/B.csproj", "<Project><ItemGroup><ProjectReference Include=\"../C/C.csproj\" /></ItemGroup></Project>");
        d.Write("C/C.csproj", "<Project><ItemGroup><ProjectReference Include=\"../A/A.csproj\" /><ProjectReference Include=\"../D/D.csproj\" /></ItemGroup></Project>");
        d.Write("D/D.csproj", "<Project/>");
        d.Write("E/E.csproj", "<Project><ItemGroup><ProjectReference Include=\"../D/D.csproj\" /></ItemGroup></Project>");
        var g = (await Svc(d).GetDependencyGraphAsync(null, null, false, Ct)).Value;
        Assert.Equal([["A", "B", "C"]], g.Cycles);
    }

    [Fact]
    public async Task Namespace_uses_come_from_using_directives_of_sources_the_project_owns()
    {
        using var d = new TestDir();
        d.Write("Core/Core.csproj", "<Project/>");
        d.Write("Core/Model/Order.cs", "namespace Shop.Core.Model\n{\n    public class Order {}\n}\n");
        d.Write("Core/Util.cs", "namespace Shop.Core;\npublic static class Util {}\n");
        d.Write("Core/obj/Generated.cs", "namespace Shop.Generated;\n");
        d.Write("Core/Nested/Nested.csproj", "<Project/>");
        d.Write("Core/Nested/N.cs", "using Shop.App;\nnamespace Shop.Nested;\n");
        d.Write("App/App.csproj", "<Project/>");
        d.Write("App/Deep/Er/Handler.cs",
            "using System;\nglobal using Shop.Core.Model;\nusing static Shop.Core;\nusing Shop.Generated;\nusing Alias = Shop.Core;\n  using Shop.App;\nnamespace Shop.App;\nclass H { void M() { using var x = new System.IO.MemoryStream(); } }\n");
        d.Write("App/NoNamespace.cs", "using Shop.Core;\nclass Top {}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(d.Outside, "Out.cs"), "using Shop.Core.Model;\nnamespace Outside;\n");
            Directory.CreateSymbolicLink(d.InRoot("App/linked"), d.Outside);
        }

        var g = (await Svc(d).GetDependencyGraphAsync(null, null, true, Ct)).Value;
        Assert.Equal(
        [
            new NamespaceUse("App", "", "Core", "Shop.Core"),
            new NamespaceUse("App", "Shop.App", "Core", "Shop.Core"),
            new NamespaceUse("App", "Shop.App", "Core", "Shop.Core.Model"),
            new NamespaceUse("Nested", "Shop.Nested", "App", "Shop.App"),
        ], g.NamespaceUses);
    }
}

public class ProjectEditSafetyTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Lib = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
    private static readonly ProjectEditOperation[] Ops = [new("set_property", "Nullable", "enable")];

    [Theory]
    [InlineData(".git/x.props")]
    [InlineData(".ass/x.props")]
    [InlineData("sub/.git/hooks/x.targets")]
    public async Task Project_files_under_protected_directories_cannot_be_edited(string path)
    {
        using var d = new TestDir();
        d.Write(path, Lib);
        var r = await new ProjectService(d.Workspace()).PreviewEditAsync(path, Ops, Ct);
        Assert.Equal("path.protected", r.Error?.Code);
    }

    [Fact]
    public async Task Preview_needs_an_existing_msbuild_file_and_accepts_every_editable_extension()
    {
        using var d = new TestDir();
        var s = new ProjectService(d.Workspace());
        Assert.Equal("file.not_found", (await s.PreviewEditAsync("missing.csproj", Ops, Ct)).Error?.Code);
        Assert.Equal("project.unsupported", (await s.PreviewEditAsync("App.sln", Ops, Ct)).Error?.Code);
        Assert.Equal("project.unsupported", (await s.PreviewEditAsync("noextension", Ops, Ct)).Error?.Code);
        foreach (var name in new[] { "a.csproj", "b.fsproj", "c.vbproj", "Directory.Build.props", "x.TARGETS" })
        {
            d.Write(name, Lib);
            var p = await s.PreviewEditAsync($"  {name} ", Ops, Ct);
            Assert.True(p.IsSuccess, name);
            Assert.StartsWith("pe-", p.Value.PreviewId);
            Assert.Equal($"Edit {name}: added Nullable=enable", p.Value.Description);
            var diff = Assert.Single(p.Value.Diffs);
            Assert.Equal((name, 1, 0), (diff.Path, diff.Added, diff.Removed));
        }
    }

    [Fact]
    public async Task Apply_refuses_when_the_file_was_deleted_or_swapped_for_a_link_out_of_the_workspace()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        var s = new ProjectService(d.Workspace());

        d.Write("gone.csproj", Lib);
        var gone = await s.PreviewEditAsync("gone.csproj", Ops, Ct);
        File.Delete(d.InRoot("gone.csproj"));
        Assert.Equal("project.stale", (await s.ApplyEditAsync(gone.Value.PreviewId, Ct)).Error?.Code);
        Assert.False(File.Exists(d.InRoot("gone.csproj")));

        // Same bytes, so the hash check alone would pass: the path is resolved again before anything is written.
        d.Write("a.csproj", Lib);
        var outside = Path.Combine(d.Outside, "victim.csproj");
        File.WriteAllText(outside, Lib);
        var p = await s.PreviewEditAsync("a.csproj", Ops, Ct);
        File.Delete(d.InRoot("a.csproj"));
        File.CreateSymbolicLink(d.InRoot("a.csproj"), outside);
        Assert.Equal("path.outside_root", (await s.ApplyEditAsync(p.Value.PreviewId, Ct)).Error?.Code);
        Assert.Equal(Lib, File.ReadAllText(outside));
        Assert.Equal(["victim.csproj"], Directory.GetFileSystemEntries(d.Outside).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Only_the_newest_previews_are_kept()
    {
        using var d = new TestDir();
        d.Write("a.csproj", Lib);
        var s = new ProjectService(d.Workspace());
        var first = (await s.PreviewEditAsync("a.csproj", Ops, Ct)).Value.PreviewId;
        var ids = new List<string>();
        for (var i = 0; i < 32; i++) ids.Add((await s.PreviewEditAsync("a.csproj", Ops, Ct)).Value.PreviewId);
        Assert.Equal(33, ids.Append(first).Distinct().Count());

        Assert.Equal("project.preview_not_found", (await s.ApplyEditAsync(first, Ct)).Error?.Code);
        Assert.Equal(Lib, File.ReadAllText(d.InRoot("a.csproj")));
        Assert.True((await s.ApplyEditAsync(ids[0], Ct)).IsSuccess);
        // the file changed with that apply: every other preview of it is stale now
        Assert.Equal("project.stale", (await s.ApplyEditAsync(ids[^1], Ct)).Error?.Code);
    }
}

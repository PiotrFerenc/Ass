using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment.Tests;

/// <summary>The one-file form, for the many tests that are about a single edit.</summary>
internal static class SingleProjectEdit
{
    public static Task<Result<RefactoringPreview>> PreviewEditAsync(this IProjectService service, string path, IReadOnlyList<ProjectEditOperation> operations, CancellationToken ct) =>
        service.PreviewEditAsync([new ProjectFileEdit([path], operations)], ct);
}

/// <summary>Several project files in one preview: applied together, or not at all.</summary>
public class ProjectEditBatchTests
{
    private const string Text = "<Project>\n  <PropertyGroup>\n    <Nullable>disable</Nullable>\n  </PropertyGroup>\n</Project>\n";

    private static (TestDir Dir, ProjectService Service) Create()
    {
        var d = new TestDir();
        File.WriteAllText(d.InRoot("a.csproj"), Text);
        File.WriteAllText(d.InRoot("b.csproj"), Text.Replace("disable", "enable"));
        Directory.CreateDirectory(d.InRoot("sub"));
        File.WriteAllText(d.InRoot("sub/c.csproj"), Text);
        return (d, new ProjectService(d.Workspace()));
    }

    [Fact]
    public async Task One_preview_edits_several_files_and_leaves_out_those_already_as_requested()
    {
        var (d, s) = Create();
        using var _ = d;
        var p = await s.PreviewEditAsync(
        [
            new(["a.csproj", "b.csproj", "sub/c.csproj"], [new("set_property", "Nullable", "enable")]),
            new(["./a.csproj"], [new("set_property", "LangVersion", "latest")]),   // same file again, on top of the first edit
        ], default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Equal(["a.csproj", "sub/c.csproj"], p.Value.Diffs.Select(x => x.Path));
        Assert.Contains("Already as requested: b.csproj", p.Value.Description);
        var applied = await s.ApplyEditAsync(p.Value.PreviewId, default);
        Assert.Equal(["a.csproj", "sub/c.csproj"], applied.Value.ChangedFiles);
        var a = File.ReadAllText(d.InRoot("a.csproj"));
        Assert.Contains("<Nullable>enable</Nullable>", a);
        Assert.Contains("<LangVersion>latest</LangVersion>", a);
        Assert.Contains("<Nullable>enable</Nullable>", File.ReadAllText(d.InRoot("sub/c.csproj")));
    }

    [Fact]
    public async Task One_refused_file_refuses_all_and_every_refused_one_is_named()
    {
        var (d, s) = Create();
        using var _ = d;
        var p = await s.PreviewEditAsync([new(["a.csproj", "missing.csproj", "x.txt"], [new("set_property", "Nullable", "enable")])], default);
        Assert.Equal("project.batch_refused", p.Error?.Code);
        Assert.Contains("2 of 3 files", p.Error!.Message);
        Assert.Contains("missing.csproj: [file.not_found]", p.Error.Message);
        Assert.Contains("x.txt: [project.unsupported]", p.Error.Message);
    }

    [Fact]
    public async Task One_stale_file_keeps_all_files_unwritten()
    {
        var (d, s) = Create();
        using var _ = d;
        var p = await s.PreviewEditAsync([new(["a.csproj", "sub/c.csproj"], [new("set_property", "Nullable", "enable")])], default);
        File.AppendAllText(d.InRoot("sub/c.csproj"), "<!-- -->");
        Assert.Equal("project.stale", (await s.ApplyEditAsync(p.Value.PreviewId, default)).Error?.Code);
        Assert.Equal(Text, File.ReadAllText(d.InRoot("a.csproj")));
    }

    [Fact]
    public async Task A_write_that_fails_half_way_names_the_files_already_changed()
    {
        if (OperatingSystem.IsWindows() || System.Environment.UserName == "root") return;
        var (d, s) = Create();
        using var _ = d;
        var p = await s.PreviewEditAsync([new(["a.csproj", "sub/c.csproj"], [new("set_property", "Nullable", "enable")])], default);
        var mode = File.GetUnixFileMode(d.InRoot("sub"));
        File.SetUnixFileMode(d.InRoot("sub"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var applied = await s.ApplyEditAsync(p.Value.PreviewId, default);
            Assert.Equal("project.write_failed", applied.Error?.Code);
            Assert.Contains("Already changed: a.csproj.", applied.Error!.Message);
        }
        finally { File.SetUnixFileMode(d.InRoot("sub"), mode); }
    }
}

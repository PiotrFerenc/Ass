using System.Text.Json;
using Microsoft.Extensions.AI;
using Xunit;
using Xunit.Abstractions;

namespace Ass.Agent.Tests;

/// <summary>Tool definitions go out with every model request: this keeps their size visible and bounded.</summary>
public class ToolDefinitionSizeTests(ITestOutputHelper output)
{
    internal static (int Count, int Descriptions, int ParameterDescriptions, int Schemas) Measure(IEnumerable<AITool> tools)
    {
        int count = 0, desc = 0, pdesc = 0, schema = 0;
        foreach (var t in tools)
        {
            count++;
            desc += t.Description.Length;
            var f = t.GetService<AIFunction>() ?? (AIFunction)t;
            schema += f.JsonSchema.GetRawText().Length;
            if (f.JsonSchema.TryGetProperty("properties", out var props))
                foreach (var p in props.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("description", out var d)) pdesc += d.GetString()!.Length;
        }
        return (count, desc, pdesc, schema);
    }

    [Fact]
    public void Report_size()
    {
        using var host = new ToolHost();
        var all = Measure(host.Tools);
        var core = Measure(new Ass.Agent.Tools.ToolFeatures(false, false, false).Select(host.Tools));
        output.WriteLine($"SIZE all:  tools={all.Count} descriptions={all.Descriptions} parameterDescriptions={all.ParameterDescriptions} schemas={all.Schemas}");
        var wt = Measure(host.Tools.Where(t => Ass.Agent.Tools.ToolNames.WorktreeAll.Contains(t.Name)));
        var cov = Measure(host.Tools.Where(t => Ass.Agent.Tools.ToolNames.CoverageAll.Contains(t.Name)));
        output.WriteLine($"SIZE coverage: tools={cov.Count} descriptions={cov.Descriptions} parameterDescriptions={cov.ParameterDescriptions} schemas={cov.Schemas}");
        output.WriteLine($"SIZE worktree: tools={wt.Count} descriptions={wt.Descriptions} parameterDescriptions={wt.ParameterDescriptions} schemas={wt.Schemas}");
        var paths = Measure(host.Tools.Where(t => Ass.Agent.Tools.ToolNames.PathsAll.Contains(t.Name)));
        output.WriteLine($"SIZE paths: tools={paths.Count} descriptions={paths.Descriptions} parameterDescriptions={paths.ParameterDescriptions} schemas={paths.Schemas}");
        output.WriteLine($"SIZE core: tools={core.Count} descriptions={core.Descriptions} parameterDescriptions={core.ParameterDescriptions} schemas={core.Schemas}");
    }

    [Fact]
    public void Tool_definitions_stay_within_their_budget()
    {
        // Sent with every model request. Measured before the first trim: 67 tools, 18 799 description + 24 927 schema characters;
        // after the second one: 13 566 description, 8 425 parameter description and 23 984 schema characters.
        // Raise a budget deliberately when a tool is added, not by accident when a description grows.
        // The three git_worktree_* tools added exactly 468 description, 305 parameter description and 730 schema characters.
        // The three coverage_* tools added exactly 644 description, 387 parameter description and 818 schema characters
        // (only offered when the workspace references a coverage collector, so the core budgets below did not move).
        // delegate replaced explore: four parameters instead of two; the schema budgets were raised by 78 (all) and 94 (core) characters for it.
        // copy_path, move_path and delete_path added exactly 415 description, 342 parameter description and 950 schema characters;
        // create_directory, list_directory and preview_move_file another 440, 157 and 581.
        using var host = new ToolHost();
        var all = Measure(host.Tools);
        Assert.True(all.Descriptions <= 15_967, $"descriptions: {all.Descriptions}");
        Assert.True(all.ParameterDescriptions <= 9_891, $"parameter descriptions: {all.ParameterDescriptions}");
        Assert.True(all.Schemas <= 27_357, $"schemas: {all.Schemas}");

        // A workspace without EF Core, knowledge base, openspec/ and a coverage collector gets 15 tools fewer.
        var core = Measure(new Ass.Agent.Tools.ToolFeatures(false, false, false).Select(host.Tools));
        Assert.Equal(all.Count - 15, core.Count);
        Assert.True(core.Descriptions <= 12_323, $"descriptions: {core.Descriptions}");
        Assert.True(core.Schemas <= 21_755, $"schemas: {core.Schemas}");
    }

    [Fact]
    public void No_single_description_is_a_wall_of_text()
    {
        using var host = new ToolHost();
        Assert.All(host.Tools, t => Assert.True(t.Description.Length <= 600, $"{t.Name}: {t.Description.Length}"));
    }
}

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
        var core = Measure(new Ass.Agent.Tools.ToolFeatures(false, false).Select(host.Tools));
        output.WriteLine($"SIZE all:  tools={all.Count} descriptions={all.Descriptions} parameterDescriptions={all.ParameterDescriptions} schemas={all.Schemas}");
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
        // delegate replaced explore: four parameters instead of two; the schema budgets were raised by 78 (all) and 94 (core) characters for it.
        // copy_path, move_path and delete_path added exactly 415 description, 342 parameter description and 950 schema characters;
        // create_directory, list_directory and preview_move_file another 440, 157 and 581.
        // The budgets were raised to the measured sizes when copy_paths, move_paths, delete_paths and then edit_files were added.
        // preview_edit_members replaced three member tools: 58 description characters more, 52 parameter description and 209 schema characters fewer.
        // Lists for nuget_add, run_tests, preview_edit_project_files and preview_move_files: 67 description, 54 parameter description and 301 schema characters more.
        // Lists for preview_rename and apply_refactoring: 140 description characters more, 81 parameter description characters fewer.
        // read_files plus context_lines and files_only for grep: 127 description, 127 parameter description and 564 schema characters more.
        // find_symbols (kind, path, include_code) and find_references (within) took 505 schema characters, 238 of them parameter descriptions; with repo_map 115 description characters.
        // search_code added exactly 180 description, 231 parameter description and 532 schema characters.
        // shell_start, shell_output and shell_stop added exactly 325 description, 156 parameter description and 661 schema characters.
        // delegate_tasks added exactly 140 description, 50 parameter description and 395 schema characters.
        // instructions, tools and effort for both added exactly 182 parameter description and 643 schema characters.
        // delegate_edits and apply_delegated_edits added exactly 540 description, 242 parameter description and 744 schema characters;
        // continue_change for delegate_edits another 89 parameter description and 149 schema characters.
        using var host = new ToolHost();
        var all = Measure(host.Tools);
        Assert.True(all.Descriptions <= 15_368, $"descriptions: {all.Descriptions}");
        Assert.True(all.ParameterDescriptions <= 9_127, $"parameter descriptions: {all.ParameterDescriptions}");
        Assert.True(all.Schemas <= 28_241, $"schemas: {all.Schemas}");

        // A workspace without knowledge base and openspec/ gets 6 tools fewer.
        var core = Measure(new Ass.Agent.Tools.ToolFeatures(false, false).Select(host.Tools));
        Assert.Equal(all.Count - 6, core.Count);
        Assert.True(core.Descriptions <= 13_830, $"descriptions: {core.Descriptions}");
        Assert.True(core.Schemas <= 26_727, $"schemas: {core.Schemas}");
    }

    [Fact]
    public void No_single_description_is_a_wall_of_text()
    {
        using var host = new ToolHost();
        Assert.All(host.Tools, t => Assert.True(t.Description.Length <= 600, $"{t.Name}: {t.Description.Length}"));
    }
}

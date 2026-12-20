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
        output.WriteLine($"SIZE core: tools={core.Count} descriptions={core.Descriptions} parameterDescriptions={core.ParameterDescriptions} schemas={core.Schemas}");
    }

    [Fact]
    public void Tool_definitions_stay_within_their_budget()
    {
        // Sent with every model request. Measured before the trim: 67 tools, 18 799 description + 24 927 schema characters.
        // Raise a budget deliberately when a tool is added, not by accident when a description grows.
        using var host = new ToolHost();
        var all = Measure(host.Tools);
        Assert.True(all.Descriptions <= 15_500, $"descriptions: {all.Descriptions}");
        Assert.True(all.Schemas <= 24_500, $"schemas: {all.Schemas}");

        // A workspace without EF Core, knowledge base and openspec/ gets 12 tools fewer.
        var core = Measure(new Ass.Agent.Tools.ToolFeatures(false, false, false).Select(host.Tools));
        Assert.Equal(all.Count - 12, core.Count);
        Assert.True(core.Descriptions <= 12_500, $"descriptions: {core.Descriptions}");
        Assert.True(core.Schemas <= 20_500, $"schemas: {core.Schemas}");
    }

    [Fact]
    public void No_single_description_is_a_wall_of_text()
    {
        using var host = new ToolHost();
        Assert.All(host.Tools, t => Assert.True(t.Description.Length <= 750, $"{t.Name}: {t.Description.Length}"));
    }
}

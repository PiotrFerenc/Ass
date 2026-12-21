using Ass.Agent.Tools;
using Ass.Application.Models;

namespace Ass.Agent.Tests;

/// <summary>Notes that the Roslyn layer passes as ordinary entries (no location) are printed as notes, not as findings.</summary>
public class NoteRenderingTests
{
    [Fact]
    public void Call_hierarchy_prints_a_direction_marker_as_it_is_and_drops_the_general_line()
    {
        var where = new SourceLocation("A.cs", 1, 1, 1, 2);
        var text = ToolOutput.CallHierarchy(new CallHierarchy("M()",
        [
            new CallEntry(1, "caller", "X.Call()", where),
            new CallEntry(0, "caller", "[callers truncated: showing 1 of 9; reduce depth or query a more specific symbol]", null),
        ], Total: 10));

        Assert.Contains("\n[callers truncated: showing 1 of 9;", text.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("no source location", text);
        Assert.DoesNotContain("results truncated", text);
    }

    [Fact]
    public void Call_hierarchy_without_markers_keeps_the_general_truncation_line()
    {
        var text = ToolOutput.CallHierarchy(new CallHierarchy("M()", [new CallEntry(1, "callee", "Y.Run()", new SourceLocation("B.cs", 2, 1, 2, 2))], Total: 5));
        Assert.Contains("[results truncated: showing 1 of 5 entries", text);
    }

    [Fact]
    public void Single_target_note_is_printed_as_a_note()
    {
        var text = ToolOutput.Diagnostics([new DiagnosticInfo("ASS-SINGLE-TARGET", DiagnosticSeverityLevel.Info, "Lib.csproj is multi-targeted: analysed for net10.0 only.", null)]);
        Assert.Equal("Note: Lib.csproj is multi-targeted: analysed for net10.0 only.", text.Trim());
    }
}

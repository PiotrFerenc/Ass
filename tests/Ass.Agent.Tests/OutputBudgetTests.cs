using Ass.Agent.Providers;
using Ass.Agent.Tools;
using Ass.Application.Features.Build;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class OutputBudgetTests
{
    [Fact]
    public void Repeated_lines_are_collapsed_with_a_count()
    {
        var r = ToolOutput.CollapseRepeats("a\nwarn\nwarn\nwarn\nb\n\n\nc");
        Assert.Equal("a\nwarn (x3)\nb\n\n\nc", r);
    }

    [Fact]
    public void Head_and_tail_survive_and_the_cut_is_described()
    {
        var text = string.Join('\n', Enumerable.Range(1, 5000).Select(i => $"line {i}"));
        var r = ToolOutput.BoundHeadTail(text, 2000, "use tail");
        Assert.StartsWith("line 1\n", r);
        Assert.EndsWith("line 5000", r);
        Assert.Contains("omitted from the middle; use tail", r);
        Assert.True(r.Length < 2300);
    }

    [Fact]
    public void Short_text_is_not_touched() => Assert.Equal("abc", ToolOutput.BoundHeadTail("abc", 2000));

    [Fact]
    public void Bound_hint_tells_how_to_get_more() =>
        Assert.Contains("; narrow it]", ToolOutput.Bound(new string('x', 100), 10, "narrow it"));

    [Fact]
    public void Failures_come_before_the_raw_tail_with_trimmed_stack()
    {
        var stack = string.Join('\n', new[] { "Assert.Equal() Failure", "Expected: 1", "Actual: 2" }.Concat(Enumerable.Range(1, 10).Select(i => $"   at Frame{i}()")));
        var report = new TestReport(false, 1, false, false,
            new TestRunReport(true, 5, 1, 0, 6, [new TestFailure("T.Fails", stack, "T.cs", 7)], 3),
            new MSBuildReport([], 0, 0, 0), "raw tail text");
        var o = BuildToolOutput.Tests(report);
        Assert.True(o.IndexOf("Tests FAILED") < o.IndexOf("FAILED T.Fails"));
        Assert.True(o.IndexOf("FAILED T.Fails") < o.IndexOf("raw tail text"));
        Assert.Contains("Frame3()", o);
        Assert.DoesNotContain("Frame4()", o);
        Assert.Contains("7 more message/stack line(s) omitted", o);
        Assert.Contains("3 more failed test(s) omitted; run_tests with a filter", o);
    }

    [Fact]
    public void Identical_diagnostics_collapse_and_errors_come_first()
    {
        var d = new List<BuildDiagnostic> { new(BuildSeverity.Warning, "CS0168", "unused", "A.cs", 1, 1, null) };
        for (var i = 0; i < 6; i++) d.Add(new(BuildSeverity.Error, "CS1002", "; expected", $"F{i}.cs", i + 1, 1, null));
        var o = BuildToolOutput.Build(new BuildReport(false, 1, false, new MSBuildReport(d, 6, 1, 0), null));
        Assert.Contains("(x6, also in: F1.cs:2, F2.cs:3, F3.cs:4, ...)", o);
        Assert.True(o.IndexOf("CS1002") < o.IndexOf("CS0168"));
    }

    private sealed class RecordingFactory : IChatClientFactory
    {
        public List<(string? Model, string? Endpoint)> Requests { get; } = [];
        public Result<IChatClient> Create(AssSettings s) { Requests.Add((s.Model, s.Endpoint)); return Result<IChatClient>.Fail("x", "no"); }
    }

    [Fact]
    public void Auxiliary_client_uses_the_auxiliary_model_and_endpoint_when_set()
    {
        IChatClientFactory f = new RecordingFactory();
        var rec = (RecordingFactory)f;
        f.CreateAuxiliary(new AssSettings { Model = "big", Endpoint = "https://a/v1" });
        f.CreateAuxiliary(new AssSettings { Model = "big", Endpoint = "https://a/v1", AuxiliaryModel = "small" });
        f.CreateAuxiliary(new AssSettings { Model = "big", Endpoint = "https://a/v1", AuxiliaryModel = "small", AuxiliaryEndpoint = "https://b/v1" });
        Assert.Equal([("big", "https://a/v1"), ("small", "https://a/v1"), ("small", "https://b/v1")], rec.Requests);
    }
}

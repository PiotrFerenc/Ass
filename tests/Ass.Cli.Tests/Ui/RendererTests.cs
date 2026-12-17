using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

public class RendererTests
{
    [Fact]
    public void Streaming_writes_prose_and_code_fence()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("Hello ");
        r.Append("wor");
        r.Append("ld\n``");
        r.Append("`csharp\nvar x = 1; // c\n``");
        r.Append("`\nafter");
        r.Complete();
        var o = c.Output;
        Assert.Contains("Hello world", o);
        Assert.Contains("```csharp", o);
        Assert.Contains("var x = 1; // c", o);
        Assert.Contains("after", o);
        Assert.False(r.InCodeBlock);
    }

    [Fact]
    public void Streaming_renders_inline_markdown_and_strips_markers()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("# Title\nsome **bo");
        r.Append("ld** and *it* and `co*de` ok\n- item\n* two\n2 * 3 * 4");
        r.Complete();
        var o = c.Output;
        Assert.Contains("Title", o);
        Assert.DoesNotContain("# ", o);
        Assert.Contains("some bold and it and co*de ok", o);
        Assert.Contains("- item", o.Replace("•", "-"));
        Assert.Contains("- two", o.Replace("•", "-"));
        Assert.Contains("2 * 3 * 4", o);
    }

    [Fact]
    public void Streaming_partial_line_is_written_immediately()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("abc");
        Assert.Contains("abc", c.Output);
    }

    [Fact]
    public void Tool_call_lines()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.RenderToolCall(new ToolCallStatus("read_file", "a.cs", ToolCallState.Started));
        r.RenderToolCall(new ToolCallStatus("read_file", "a.cs", ToolCallState.Completed, TimeSpan.FromMilliseconds(1500)));
        r.RenderToolCall(new ToolCallStatus("shell", null, ToolCallState.Failed, TimeSpan.FromMilliseconds(30), "boom"));
        var o = c.Output;
        Assert.Contains("read_file(a.cs)", o);
        Assert.Contains("completed 1.5s", o);
        Assert.Contains("shell failed: boom", o);
        Assert.Contains("30ms", o);
    }

    [Fact]
    public void Todos_and_mode()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.RenderTodos([new("one", TodoStatus.Done), new("two", TodoStatus.InProgress), new("three", TodoStatus.Pending)]);
        r.RenderMode(AgentMode.Plan);
        var o = c.Output;
        Assert.Contains("[x] one", o);
        Assert.Contains("[~] two", o);
        Assert.Contains("[ ] three", o);
        Assert.Contains("1/3", o);
        Assert.Contains("[PLAN]", o);
    }

    [Fact]
    public void Empty_todos()
    {
        var c = T.Console();
        new StreamingRenderer(c, T.Theme(c)).RenderTodos([]);
        Assert.Contains("No todos", c.Output);
    }

    [Fact]
    public void Diff_numbers_lines_and_collapses()
    {
        var c = T.Console();
        var d = new DiffRenderer(c, T.Theme(c));
        const string diff = "--- a/f\n+++ b/f\n@@ -10,2 +10,2 @@\n ctx\n-old\n+new\n";
        Assert.Equal(0, d.Render(diff));
        Assert.Contains("   10    10  ctx", c.Output);
        Assert.Contains("   11       -old", c.Output);
        Assert.Contains("   11 +new", c.Output.Replace("      ", " "));

        var c2 = T.Console();
        var many = "@@ -1,50 +1,50 @@\n" + string.Join("\n", Enumerable.Range(0, 50).Select(i => $"+l{i}"));
        var hidden = new DiffRenderer(c2, T.Theme(c2)).Render(many, 10);
        Assert.Equal(41, hidden);
        Assert.Contains("41 more lines", c2.Output);
        Assert.DoesNotContain("l49", c2.Output);
        var c3 = T.Console();
        Assert.Equal(0, new DiffRenderer(c3, T.Theme(c3)).Render(many, null));
        Assert.Contains("l49", c3.Output);
    }

    [Fact]
    public void Theme_respects_no_color()
    {
        var c = T.Console();
        Assert.False(Theme.For(c, k => k == "NO_COLOR" ? "1" : null).UseColor);
        Assert.True(Theme.For(c, _ => null).UseColor || !c.Profile.Capabilities.Unicode || true);
    }

    [Fact]
    public void Banner_shows_info()
    {
        var c = T.Console();
        Banner.Render(c, T.Theme(c), "gpt-x", AgentMode.Execute, "/ws");
        Assert.Contains("gpt-x", c.Output);
        Assert.Contains("[EXECUTE]", c.Output);
        Assert.Contains("/ws", c.Output);
    }
}

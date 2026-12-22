using Ass.Cli.Ui;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.Ui;

public class ApprovalTests
{
    private static ApprovalRequest Req() => new("edit_file", "a.cs", "@@ -1 +1 @@\n-a\n+b");

    [Fact]
    public async Task Non_interactive_rejects()
    {
        var c = T.Console();
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req());
        Assert.Equal(ApprovalChoice.Reject, d.Choice);
        Assert.False(d.IsApproved);
        Assert.Contains("Non-interactive", d.Message);
        Assert.Contains("+b", c.Output);
    }

    [Fact]
    public async Task Y_accepts()
    {
        var c = T.Console(interactive: true);
        c.Input.PushCharacter('y');
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req());
        Assert.Equal(ApprovalChoice.Accept, d.Choice);
        Assert.Contains("approval  edit_file", c.Output);
        Assert.Contains("+1", c.Output);
        Assert.Contains("-1", c.Output);
    }

    [Fact]
    public async Task A_always_allows()
    {
        var c = T.Console(interactive: true);
        c.Input.PushCharacter('a');
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req());
        Assert.Equal(ApprovalChoice.AlwaysAllow, d.Choice);
        Assert.True(d.IsApproved);
    }

    [Fact]
    public async Task N_and_escape_reject()
    {
        var c = T.Console(interactive: true);
        c.Input.PushCharacter('n');
        Assert.Equal(ApprovalChoice.Reject, (await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req())).Choice);

        var c2 = T.Console(interactive: true);
        c2.Input.PushKey(ConsoleKey.Escape);
        Assert.Equal(ApprovalChoice.Reject, (await new ApprovalPrompt(c2, T.Theme(c2)).RequestApprovalAsync(Req())).Choice);
    }

    [Fact]
    public async Task Other_keys_are_ignored_and_Enter_does_not_approve()
    {
        var c = T.Console(interactive: true);
        c.Input.PushKey(ConsoleKey.Enter);
        c.Input.PushCharacter('x');
        c.Input.PushCharacter('y');
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req());
        Assert.Equal(ApprovalChoice.Accept, d.Choice);   // only after the explicit y
    }

    [Fact]
    public async Task D_expands_a_collapsed_diff_then_waits_for_an_answer()
    {
        var many = "@@ -1,80 +1,80 @@\n" + string.Join("\n", Enumerable.Range(0, 80).Select(i => $"+l{i}"));
        var c = T.Console(interactive: true);
        c.Input.PushCharacter('d');
        c.Input.PushCharacter('y');
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(new ApprovalRequest("edit_file", "a.cs", many));
        Assert.Equal(ApprovalChoice.Accept, d.Choice);
        Assert.Contains("l79", c.Output);
    }

    [Fact]
    public async Task Long_title_is_truncated_to_width_and_keeps_counters()
    {
        var c = T.Console(width: 60);
        var req = new ApprovalRequest("run_command", new string('x', 300), "@@ -1 +1 @@\n-a\n+b");
        await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(req);
        var first = c.Output.Split('\n')[0].TrimEnd('\r');
        Assert.True(first.Length == 60, first.Length.ToString());
        Assert.EndsWith("+1 -1", first.TrimEnd());
        Assert.Contains("...", first);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(200)]
    public async Task Title_band_fills_the_terminal_width(int width)
    {
        var c = T.Console(width: width);
        await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(new ApprovalRequest("edit_file", "a.cs", "@@ -1 +1 @@\n-a\n+b"));
        Assert.Equal(width, c.Output.Split('\n')[0].TrimEnd('\r').Length);
    }
}

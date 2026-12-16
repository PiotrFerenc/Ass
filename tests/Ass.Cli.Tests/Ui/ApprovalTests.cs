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
    public async Task Enter_accepts()
    {
        var c = T.Console(interactive: true);
        c.Input.PushKey(ConsoleKey.Enter);
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req());
        Assert.Equal(ApprovalChoice.Accept, d.Choice);
    }

    [Fact]
    public async Task Down_down_enter_always_allows()
    {
        var c = T.Console(interactive: true);
        c.Input.PushKey(ConsoleKey.DownArrow);
        c.Input.PushKey(ConsoleKey.DownArrow);
        c.Input.PushKey(ConsoleKey.Enter);
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req());
        Assert.Equal(ApprovalChoice.AlwaysAllow, d.Choice);
        Assert.True(d.IsApproved);
    }

    [Fact]
    public async Task Down_enter_rejects()
    {
        var c = T.Console(interactive: true);
        c.Input.PushKey(ConsoleKey.DownArrow);
        c.Input.PushKey(ConsoleKey.Enter);
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Req());
        Assert.Equal(ApprovalChoice.Reject, d.Choice);
    }
}

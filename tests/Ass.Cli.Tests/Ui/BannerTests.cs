using Ass.Application.Models;
using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

public class BannerTests
{
    [Fact]
    public void Banner_shows_model_mode_workspace_and_hints_without_colour()
    {
        var c = T.Console();
        Banner.Render(c, new Theme(useColor: false, unicode: true), "gpt-x", AgentMode.Plan, "/home/u/Shop");
        var o = c.Output;
        Assert.Contains("ass", o);
        Assert.Contains("gpt-x", o);
        Assert.Contains("[PLAN]", o);
        Assert.Contains("/home/u/Shop", o);
        Assert.Contains("/help for commands", o);
        Assert.Contains("/mode plan|execute", o);
        Assert.Contains("Shift+Tab", o);
        Assert.Contains("Ctrl+C", o);
        Assert.DoesNotContain("█", o);               // the logo is opt-in
        Assert.Equal(3, o.Trim('\n').Split('\n').Length);
    }

    [Fact]
    public void Version_has_no_commit_suffix_and_is_shown_when_known()
    {
        var v = Banner.Version();
        Assert.DoesNotContain("+", v);
        var c = T.Console();
        Banner.Render(c, new Theme(useColor: false, unicode: false), "m", AgentMode.Execute, "/w");
        if (v.Length > 0) Assert.Contains($"ass v{v}", c.Output);
        Assert.Contains("[EXECUTE]", c.Output);
        Assert.Contains("/help for commands - /mode", c.Output);
    }

    [Fact]
    public void Logo_uses_block_letters_with_unicode_and_ascii_art_without()
    {
        var u = T.Console();
        Banner.Render(u, new Theme(useColor: false, unicode: true), "m", AgentMode.Execute, "/w", BannerSetting.Full);
        Assert.Contains("███████╗", u.Output);

        var a = T.Console();
        Banner.Render(a, new Theme(useColor: false, unicode: false), "m", AgentMode.Execute, "/w", BannerSetting.Full);
        Assert.Contains("/_/   \\_\\", a.Output);
        Assert.DoesNotContain("█", a.Output);
    }

    [Fact]
    public void Banner_can_be_switched_off()
    {
        var c = T.Console();
        Banner.Render(c, new Theme(useColor: false, unicode: true), "m", AgentMode.Execute, "/w", BannerSetting.None);
        Assert.Equal("", c.Output);
    }
}

using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

public class StatusBarTests
{
    private static (StatusBar Bar, StringWriter Out) Make(bool active = true, bool color = true, int height = 24, int width = 80)
    {
        var o = new StringWriter();
        return (new StatusBar(o, new Theme(color, unicode: true), active, () => height, () => width), o);
    }

    [Fact]
    public void Enable_reserves_the_last_row_by_restricting_the_scroll_region()
    {
        var (bar, o) = Make(height: 30);
        bar.Enable();
        Assert.True(bar.IsEnabled);
        Assert.Contains("\u001b[1;28r", o.ToString());
    }

    [Fact]
    public void Render_draws_mode_chip_model_and_workspace_on_the_last_row_and_restores_the_cursor()
    {
        var (bar, o) = Make(height: 30);
        bar.Enable();
        o.GetStringBuilder().Clear();
        bar.Render("gpt-x", AgentMode.Plan, "/home/u/Shop/");
        var s = o.ToString();
        Assert.Contains("\u001b[30;1H", s);          // last row
        Assert.Contains(" PLAN ", s);
        Assert.Contains(" gpt-x ", s);
        Assert.Contains("Shop", s);
        Assert.StartsWith("\u001b7", s);               // cursor saved ...
        Assert.EndsWith("\u001b8", s);                 // ... and restored
        o.GetStringBuilder().Clear();
        bar.Render("gpt-x", AgentMode.Execute, "/w");
        Assert.Contains(" EXECUTE ", o.ToString());
    }

    [Fact]
    public void Without_colour_the_chip_is_reverse_video()
    {
        var (bar, o) = Make(color: false);
        bar.Enable();
        bar.Render("m", AgentMode.Execute, "/w");
        Assert.Contains("\u001b[7;1m EXECUTE ", o.ToString());
    }

    [Fact]
    public void Disable_gives_the_screen_back()
    {
        var (bar, o) = Make(height: 30);
        bar.Enable();
        o.GetStringBuilder().Clear();
        bar.Disable();
        Assert.False(bar.IsEnabled);
        Assert.Contains("\u001b[r", o.ToString());
    }

    [Fact]
    public void Inactive_or_tiny_terminals_write_nothing()
    {
        var (bar, o) = Make(active: false);
        bar.Enable(); bar.Render("m", AgentMode.Plan, "/w"); bar.Disable();
        Assert.Equal("", o.ToString());
        var (tiny, o2) = Make(height: 5);
        tiny.Enable(); tiny.Render("m", AgentMode.Plan, "/w");
        Assert.Equal("", o2.ToString());
        Assert.False(tiny.IsEnabled);
    }
}

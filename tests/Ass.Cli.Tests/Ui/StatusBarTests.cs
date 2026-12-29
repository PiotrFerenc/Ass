using System.Text.RegularExpressions;
using Ass.Cli.Ui;
using Spectre.Console;

namespace Ass.Cli.Tests.Ui;

public class StatusBarTests
{
    private static (StatusBar Bar, StringWriter Out) Make(bool active = true, bool color = true, int height = 24, int width = 80, bool unicode = true)
    {
        var o = new StringWriter();
        return (new StatusBar(o, new Theme(color, unicode), active, () => height, () => width), o);
    }

    private static double Lum(Color c)
    {
        static double Ch(byte v) { var x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        var (l1, l2) = (Lum(a), Lum(b));
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static string Visible(string s)
    {
        // drop everything up to and including the row-select, then CSI/ESC sequences
        var idx = s.IndexOf("[2K", StringComparison.Ordinal);
        s = s[(idx + 3)..];
        return Regex.Replace(s, "\u001b(\\[[0-9;]*[A-Za-z]|[78])", "");
    }

    [Theory]
    [InlineData(20, true, true)]
    [InlineData(40, true, true)]
    [InlineData(80, true, true)]
    [InlineData(20, false, false)]
    [InlineData(40, true, false)]
    [InlineData(80, false, true)]
    public void Visible_line_never_exceeds_the_width_even_with_a_long_model(int width, bool color, bool unicode)
    {
        foreach (var mode in new[] { AgentMode.Plan, AgentMode.Execute })
        foreach (var usage in new[] { null, "12.3k tok $0.42" })
        {
            var (bar, o) = Make(width: width, color: color, unicode: unicode);
            bar.Enable();
            o.GetStringBuilder().Clear();
            bar.Render(new("anthropic/claude-sonnet-4-5-20250929-extended-thinking-preview", mode, "/home/u/some-quite-long-project-name", usage));
            var vis = Visible(o.ToString());
            Assert.True(vis.Length <= width, $"{vis.Length} > {width}: '{vis}'");
            Assert.Contains(mode == AgentMode.Plan ? " PLAN " : " EXECUTE ", vis);
        }
    }

    [Fact]
    public void Long_model_is_cut_with_an_ellipsis_ascii_when_unicode_is_off()
    {
        var (bar, o) = Make(width: 40, unicode: false);
        bar.Enable();
        o.GetStringBuilder().Clear();
        bar.Render(new("anthropic/claude-sonnet-4-5-20250929-extended", AgentMode.Plan, "/w/proj"));
        Assert.Contains("...", Visible(o.ToString()));
    }

    [Fact]
    public void Wide_terminal_keeps_everything()
    {
        var (bar, o) = Make(width: 120);
        bar.Enable();
        o.GetStringBuilder().Clear();
        bar.Render(new("gpt-x", AgentMode.Plan, "/w/proj", "1k tok"));
        var vis = Visible(o.ToString());
        Assert.Contains(" gpt-x ", vis);
        Assert.Contains("1k tok", vis);
        Assert.Contains("proj", vis);
        Assert.Contains("/help", vis);
        Assert.Equal(120, vis.Length);
    }

    [Fact]
    public void Bar_text_has_wcag_AA_contrast_in_both_themes()
    {
        Assert.True(Contrast(StatusBar.DarkBarFg, StatusBar.DarkBarBg) >= 4.5);
        Assert.True(Contrast(StatusBar.LightBarFg, StatusBar.LightBarBg) >= 4.5);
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
        bar.Render(new("gpt-x", AgentMode.Plan, "/home/u/Shop/"));
        var s = o.ToString();
        Assert.Contains("\u001b[30;1H", s);          // last row
        Assert.Contains(" PLAN ", s);
        Assert.Contains(" gpt-x ", s);
        Assert.Contains("Shop", s);
        Assert.StartsWith("\u001b7", s);               // cursor saved ...
        Assert.EndsWith("\u001b8", s);                 // ... and restored
        o.GetStringBuilder().Clear();
        bar.Render(new("gpt-x", AgentMode.Execute, "/w"));
        Assert.Contains(" EXECUTE ", o.ToString());
    }

    [Fact]
    public void Without_colour_the_chip_is_reverse_video()
    {
        var (bar, o) = Make(color: false);
        bar.Enable();
        bar.Render(new("m", AgentMode.Execute, "/w"));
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
        bar.Enable(); bar.Render(new("m", AgentMode.Plan, "/w")); bar.Disable();
        Assert.Equal("", o.ToString());
        var (tiny, o2) = Make(height: 5);
        tiny.Enable(); tiny.Render(new("m", AgentMode.Plan, "/w"));
        Assert.Equal("", o2.ToString());
        Assert.False(tiny.IsEnabled);
    }
}

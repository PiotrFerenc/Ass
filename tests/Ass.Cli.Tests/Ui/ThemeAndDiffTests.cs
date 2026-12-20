using Ass.Cli.Ui;
using Spectre.Console;

namespace Ass.Cli.Tests.Ui;

public class ThemeAndDiffTests
{
    private static double Lum(Color c)
    {
        static double F(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        var (x, y) = (Lum(a), Lum(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Alert_text_has_AA_contrast(bool light)
    {
        var t = new Theme(true, true, light);
        Assert.True(Contrast(t.Alert.Foreground, t.Alert.Background) >= 4.5);
        Assert.NotEqual(t.Warning.Foreground, t.Alert.Foreground);
        Assert.NotEqual(t.Accent.Foreground, t.Number.Foreground);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dim_gutter_is_readable_on_diff_backgrounds(bool light)
    {
        var t = new Theme(true, true, light);
        Assert.True(Contrast(t.Dim.Foreground, t.AddedLine.Background) >= 4.5);
        Assert.True(Contrast(t.Dim.Foreground, t.RemovedLine.Background) >= 4.5);
    }

    [Fact]
    public void No_color_alert_is_inverted_bold()
    {
        var t = new Theme(false, false);
        Assert.Equal(Decoration.Invert | Decoration.Bold, t.Alert.Decoration);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("auto", "0;15", true)]
    [InlineData(null, "0;7", true)]
    [InlineData(null, "15;default;15", true)]
    [InlineData(null, "15;0", false)]
    [InlineData(null, "7;8", false)]
    [InlineData(null, "garbage", false)]
    [InlineData("light", "15;0", true)]
    [InlineData("dark", "0;15", false)]
    [InlineData("LIGHT", null, true)]
    public void Theme_detection(string? assTheme, string? fgbg, bool expectedLight)
    {
        string? Env(string k) => k == "ASS_THEME" ? assTheme : k == "COLORFGBG" ? fgbg : null;
        Assert.Equal(expectedLight, Theme.DetectLight(Env));
        var c = T.Console();
        c.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        Assert.Equal(expectedLight, Theme.For(c, Env).Light);
    }

    [Fact]
    public void Context_gutter_is_dim_and_shares_width_with_banner()
    {
        var sw = new StringWriter();
        var c = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, ColorSystem = ColorSystemSupport.TrueColor,
            Out = new AnsiConsoleOutput(sw), Interactive = InteractionSupport.No,
        });
        c.Profile.Width = 80;
        new DiffRenderer(c, new Theme(true, true)).Render("@@ -1,2 +1,2 @@\n ctx\n-a\n+b");
        // dim gutter colour (A3A3AB) directly precedes the context line numbers
        Assert.Matches(@"38;2;163;163;171m\s+1\s+1 ", sw.ToString());
        Assert.Equal(79, DiffRenderer.ContentWidth(c));
        Assert.Equal(110, DiffRenderer.ContentWidth(T.Console(width: 300)));
    }

    [Fact]
    public void Changed_lines_fill_to_content_width()
    {
        var c = T.Console(width: 80);
        var theme = new Theme(true, false);
        c.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
        new DiffRenderer(c, theme).Render("@@ -1 +1 @@\n+b");
        var line = c.Output.Split('\n').First(l => l.Contains("+b")).TrimEnd('\r');
        Assert.Equal(DiffRenderer.ContentWidth(c), line.Length);
    }
}

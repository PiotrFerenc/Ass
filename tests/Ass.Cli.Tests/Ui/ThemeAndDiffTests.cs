using Ass.Application.Models;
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

    internal static double Contrast(Color a, Color b)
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
    public void Context_gutter_is_dim()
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
        Assert.Matches(@"38;2;163;163;171;48;2;30;30;33m\s+1\s+1 ", sw.ToString());
    }

    [Theory]
    [InlineData(80)]
    [InlineData(200)]
    public void Changed_lines_fill_the_terminal_width(int width)
    {
        var c = T.Console(width: width);
        var theme = new Theme(true, false);
        c.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
        new DiffRenderer(c, theme).Render("@@ -1 +1 @@\n+b");
        var line = c.Output.Split('\n').First(l => l.Contains("+b")).TrimEnd('\r');
        Assert.Equal(width, line.Length);
    }

    [Fact]
    public void Long_changed_line_continues_in_padded_rows_under_its_text()
    {
        var rows = ChangedRows(40, "+" + new string('x', 40));
        Assert.Equal(2, rows.Length);
        Assert.All(rows, r => Assert.Equal(40, r.Length));
        Assert.EndsWith(" +" + new string('x', 27), rows[0]);
        Assert.Equal(new string(' ', 12) + new string('x', 13), rows[1].TrimEnd());
    }

    [Fact]
    public void Changed_line_with_tabs_and_wide_characters_fills_exactly_the_width()
    {
        var row = Assert.Single(ChangedRows(40, "+\t漢字"));
        Assert.Contains("+    漢字", row);
        Assert.Equal(40, row.Length + 2);   // each of the two characters takes two cells
    }

    private static string[] ChangedRows(int width, string line)
    {
        var c = T.Console(width: width);
        c.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
        new DiffRenderer(c, new Theme(true, false)).Render("@@ -1 +1 @@\n" + line);
        return c.Output.TrimEnd('\n').Split('\n')[1..];
    }

    [Fact]
    public void Every_row_of_a_diff_fills_the_terminal_width()
    {
        var c = T.Console(width: 90);
        c.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
        new DiffRenderer(c, new Theme(true, false)).Render("--- a/x\n+++ b/x\n@@ -1,2 +1,2 @@\n ctx\n-a\n+b\n\\ No newline at end of file\n ctx", maxLines: 7);
        var rows = c.Output.TrimEnd('\n').Split('\n');
        Assert.Equal(8, rows.Length);
        Assert.All(rows, r => Assert.Equal(90, r.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_block_has_its_own_background_and_readable_text(bool light)
    {
        var t = new Theme(true, true, light);
        var backgrounds = new[]
        {
            light ? StatusBar.LightBarBg : StatusBar.DarkBarBg, t.Alert.Background, t.AddedLine.Background, t.RemovedLine.Background,
            t.DiffBlock.Background, t.CodeBlock.Background,
        };
        Assert.Equal(backgrounds.Length, backgrounds.Distinct().Count());
        Style[] inCode = [t.Plain, t.Dim, t.Keyword, t.StringLiteral, t.Comment, t.Number, t.Added, t.Removed, t.Hunk];
        Assert.All(inCode, s => Assert.True(Contrast(Theme.On(s, t.CodeBlock).Foreground, t.CodeBlock.Background) >= 4.5));
        Assert.All(new[] { t.Plain, t.Dim }, s => Assert.True(Contrast(Theme.On(s, t.DiffBlock).Foreground, t.DiffBlock.Background) >= 4.5));
    }

    [Theory]
    [InlineData(null, null, ThemeSetting.Light, true)]
    [InlineData(null, "0;15", ThemeSetting.Dark, false)]
    [InlineData(null, "0;15", ThemeSetting.Auto, true)]
    [InlineData("dark", null, ThemeSetting.Light, false)]
    [InlineData("auto", "0;15", ThemeSetting.Dark, true)]      // the variable wins over the setting, also when it asks for detection
    [InlineData("1", null, ThemeSetting.Auto, false)]          // not a name
    [InlineData("pink", null, ThemeSetting.Light, true)]
    public void Environment_wins_over_the_setting_and_the_setting_over_detection(string? assTheme, string? fgbg, ThemeSetting setting, bool light) =>
        Assert.Equal(light, Theme.DetectLight(k => k == "ASS_THEME" ? assTheme : k == "COLORFGBG" ? fgbg : null, setting));

    [Fact]
    public void Switching_changes_every_style_of_the_same_instance()
    {
        var theme = new Theme(true, true);
        var styles = typeof(Theme).GetProperties().Where(p => p.PropertyType == typeof(Style)).ToList();
        theme.SwitchTo(light: true);
        var fresh = new Theme(true, true, light: true);
        Assert.True(theme.Light);
        Assert.All(styles, p => Assert.Equal(p.GetValue(fresh), p.GetValue(theme)));
        Assert.NotEqual(new Theme(true, true).Accent, theme.Accent);
    }

    [Fact]
    public async Task Styles_read_during_a_switch_are_never_mixed()
    {
        var theme = new Theme(true, true);
        Style[] valid = [new Theme(true, true).Alert, new Theme(true, true, light: true).Alert];
        using var stop = new CancellationTokenSource();
        var switching = Task.Run(() => { for (var i = 0; !stop.IsCancellationRequested; i++) theme.SwitchTo(i % 2 == 0); });
        for (var i = 0; i < 200_000; i++) Assert.True(valid.Contains(theme.Alert));
        stop.Cancel();
        await switching;
    }
}

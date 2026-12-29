using System.Reflection;
using Ass.Application.Models;
using Spectre.Console;

namespace Ass.Cli.Ui;

public static class Banner
{
    /// <summary>Application version without the +commit suffix; empty when unknown.</summary>
    public static string Version()
    {
        var v = typeof(Banner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(v)) return "";
        var plus = v.IndexOf('+');
        return (plus >= 0 ? v[..plus] : v).Trim();
    }

    public static void Render(IAnsiConsole console, Theme theme, string model, AgentMode mode, string workspaceRoot, BannerSetting style = BannerSetting.Compact)
    {
        if (style == BannerSetting.None) return;
        console.WriteLine();
        if (style == BannerSetting.Full) RenderLogo(console, theme);
        console.Write(new Text("ass", theme.Accent));
        var version = Version();
        if (version.Length > 0) console.Write(new Text($" v{version}", theme.Dim));
        console.Write(new Text($"  {model}  ", theme.Dim));
        console.Write(new Text(StreamingRenderer.ModeBadge(mode), mode == AgentMode.Plan ? theme.Warning : theme.Success));
        console.WriteLine();
        console.Write(new Text(workspaceRoot, theme.Dim));
        console.WriteLine();
        console.Write(new Text($"/help for commands {theme.Bullet} /mode plan|execute or Shift+Tab {theme.Bullet} Esc or Ctrl+C cancels the turn", theme.Dim));
        console.WriteLine();
        console.WriteLine();
    }

    private static readonly string[] LogoUnicode =
    {
        " █████╗ ███████╗███████╗",
        "██╔══██╗██╔════╝██╔════╝",
        "███████║███████╗███████╗",
        "██╔══██║╚════██║╚════██║",
        "██║  ██║███████║███████║",
        "╚═╝  ╚═╝╚══════╝╚══════╝",
    };

    private static readonly string[] LogoAscii =
    {
        "    _    ____ ____ ",
        "   / \\  / ___/ ___|",
        "  / _ \\ \\___ \\___ \\",
        " / ___ \\ ___) |__) |",
        "/_/   \\_\\____/____/ ",
    };

    /// <summary>Big block-letter logo with a vertical warm gradient (accent → coral); plain bold when colourless.</summary>
    internal static void RenderLogo(IAnsiConsole console, Theme theme)
    {
        var lines = theme.Unicode ? LogoUnicode : LogoAscii;
        if (console.Profile.Width < lines.Max(l => l.Length) + 2) return;

        var from = theme.Accent.Foreground;
        var to = theme.Light ? new Color(0x8A, 0x2E, 0x1A) : new Color(0xD9, 0x6B, 0x4F);
        for (var i = 0; i < lines.Length; i++)
        {
            var style = theme.UseColor ? new Style(Lerp(from, to, lines.Length == 1 ? 0 : (double)i / (lines.Length - 1)), decoration: Decoration.Bold) : theme.Accent;
            console.Write(new Text(lines[i], style));
            console.WriteLine();
        }
        console.WriteLine();
    }

    private static Color Lerp(Color a, Color b, double t) => new(
        (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t),
        (byte)(a.B + (b.B - a.B) * t));
}

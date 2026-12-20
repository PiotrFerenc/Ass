using System.Text;
using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>
/// nvim-style statusline pinned to the last terminal row: a coloured mode chip (PLAN / EXECUTE), the model on the left,
/// the workspace and a hint on the right. Output scrolls in the rows above it (DECSTBM scroll region), so the normal
/// linear renderer keeps working. Inactive (every method is a no-op) when output is redirected or the terminal has no ANSI.
/// </summary>
public sealed class StatusBar
{
    private const string Esc = "\u001b";
    private readonly TextWriter _out;
    private readonly Theme _theme;
    private readonly Func<int> _height;
    private readonly Func<int> _width;
    private readonly bool _active;
    private bool _enabled;

    public StatusBar(TextWriter output, Theme theme, bool active, Func<int> height, Func<int> width)
    {
        _out = output;
        _theme = theme;
        _active = active;
        _height = height;
        _width = width;
    }

    public static StatusBar Create(IAnsiConsole console, Theme theme)
    {
        var caps = console.Profile.Capabilities;
        var active = !Console.IsOutputRedirected && caps.Ansi && caps.Interactive;
        return new StatusBar(Console.Out, theme, active, () => Console.WindowHeight, () => console.Profile.Width);
    }

    public bool IsEnabled => _enabled;

    /// <summary>Reserves the last row. Call once, at the start of an empty line (before the banner).</summary>
    public void Enable()
    {
        if (!_active || _enabled || _height() < 8) return;
        var h = _height();
        // make sure the cursor line is above the reserved row, then restrict scrolling to rows 1..h-2 (row h-1 stays blank as a gap above the bar)
        _out.Write("\n");
        _out.Write($"{Esc}7{Esc}[1;{h - 2}r{Esc}8{Esc}[{h - 2};1H");
        _out.Flush();
        _enabled = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Disable();
    }

    /// <summary>Redraws the bar without moving the cursor. Re-applies the scroll region so a resize is picked up.</summary>
    public void Render(string model, AgentMode mode, string workspace, string? usage = null)
    {
        if (!_enabled) return;
        var h = _height();
        var width = Math.Max(20, _width());
        var sb = new StringBuilder();
        sb.Append($"{Esc}7{Esc}[1;{h - 2}r{Esc}[{h};1H{Esc}[2K");

        var chip = mode == AgentMode.Plan ? " PLAN " : " EXECUTE ";
        var (left, right, gap) = Layout(chip, model, workspace, usage, width);
        if (_theme.UseColor)
        {
            var chipBg = mode == AgentMode.Plan ? _theme.Warning.Foreground : _theme.Success.Foreground;
            var barBg = _theme.Light ? LightBarBg : DarkBarBg;
            var chipFg = _theme.Light ? new Color(0xFF, 0xFF, 0xFF) : new Color(0x16, 0x16, 0x1A);
            sb.Append($"{Esc}[1;38;2;{chipFg.R};{chipFg.G};{chipFg.B};48;2;{chipBg.R};{chipBg.G};{chipBg.B}m{chip}");
            sb.Append($"{Esc}[22;39;48;2;{barBg.R};{barBg.G};{barBg.B}m");
            var dim = _theme.Light ? LightBarFg : DarkBarFg;
            sb.Append($"{Esc}[38;2;{dim.R};{dim.G};{dim.B}m{left}{new string(' ', gap)}{right}{Esc}[0m");
        }
        else
        {
            sb.Append($"{Esc}[7;1m{chip}{Esc}[22m{left}{new string(' ', gap)}{right}{Esc}[0m");
        }
        sb.Append($"{Esc}8");
        _out.Write(sb.ToString());
        _out.Flush();
    }

    // Bar colours are local (Theme.Dim is too faint on the bar background): both pairs have WCAG contrast >= 4.5:1.
    public static readonly Color DarkBarBg = new(0x2A, 0x2A, 0x31);
    public static readonly Color DarkBarFg = new(0xB4, 0xB4, 0xBC);
    public static readonly Color LightBarBg = new(0xE4, 0xE4, 0xDE);
    public static readonly Color LightBarFg = new(0x55, 0x55, 0x5D);

    /// <summary>Fits the text to <paramref name="max"/> visible characters, ending with an ellipsis when it had to be cut.</summary>
    private string Fit(string text, int max)
    {
        if (max <= 0) return "";
        if (text.Length <= max) return text;
        var ell = _theme.Ellipsis;
        return max <= ell.Length ? ell[..max] : text[..(max - ell.Length)] + ell;
    }

    /// <summary>Chooses left/right text and the gap so that chip + left + gap + right never exceeds the width (no ANSI involved).</summary>
    private (string Left, string Right, int Gap) Layout(string chip, string model, string workspace, string? usage, int width)
    {
        var remaining = width - chip.Length;
        var dir = Path.GetFileName(workspace.TrimEnd('/', '\\'));
        var dot = $"  {_theme.Bullet}  ";
        var usagePart = string.IsNullOrEmpty(usage) ? " " : $" {usage}{dot}";
        const int minLeft = 10;
        var candidates = new[]
        {
            usagePart + dir + dot + "/help ",   // full
            " " + dir + dot + "/help ",         // usage dropped
            " " + dir + " ",                    // /help dropped
            " " + Fit(dir, 8) + " ",            // directory shortened
            "",
        };
        foreach (var right in candidates)
        {
            var avail = remaining - right.Length - (right.Length > 0 ? 1 : 0);
            var fullLeft = $" {model} ";
            if (fullLeft.Length <= avail) return (fullLeft, right, remaining - fullLeft.Length - right.Length);
            if (avail >= minLeft || right.Length == 0)
            {
                var l = avail >= 3 ? " " + Fit(model, avail - 2) + " " : "";
                return (l, right, remaining - l.Length - right.Length);
            }
        }
        return ("", "", remaining);
    }

    /// <summary>Gives the whole screen back and clears the bar row.</summary>
    public void Disable()
    {
        if (!_enabled) return;
        _enabled = false;
        var h = _height();
        _out.Write($"{Esc}7{Esc}[r{Esc}[{h};1H{Esc}[2K{Esc}8");
        _out.Flush();
    }
}

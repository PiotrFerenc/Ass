using System.Text;
using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Everything the status bar shows. Values, not text: the bar decides what fits.</summary>
/// <param name="Context">Fill of the context window in percent; null when not known yet.</param>
/// <param name="ContextHigh">The fill is close to the point where compaction is offered.</param>
/// <param name="Branch">Git branch, or "@commit" with a detached HEAD; null outside a repository.</param>
public sealed record StatusBarContent(string Model, AgentMode Mode, string Workspace, string? Usage = null, int? Context = null, bool ContextHigh = false,
    string? Branch = null, int TodosDone = 0, int TodosTotal = 0,
    TypedText? Typed = null);

/// <summary>What the user typed while a turn runs: the unsent text and the number of messages waiting.</summary>
public sealed record TypedText(string Draft, int Queued);

/// <summary>
/// nvim-style statusline pinned to the last terminal row: a coloured mode chip (PLAN / EXECUTE), the model on the left, the state of
/// the session, the workspace and a hint on the right. Output scrolls in the rows above it (DECSTBM scroll region), so the normal
/// linear renderer keeps working. Inactive (every method is a no-op) when output is redirected or the terminal has no ANSI.
/// Every change is one single write that puts the cursor back, so it can happen while a line is being edited.
/// </summary>
public sealed class StatusBar
{
    private const string Esc = "\u001b";
    /// <summary>Below this many rows the bar gives its two rows back to the output; it returns when the terminal grows again.</summary>
    private const int MinHeight = 8;
    private readonly TextWriter _out;
    private readonly Theme _theme;
    private readonly Func<int> _height;
    private readonly Func<int> _width;
    private readonly bool _active;
    private bool _wanted;            // between Enable and Disable, also while the terminal is too small
    private bool _enabled;           // the scroll region is set and the bar can be drawn
    private bool _exitHooked;
    private bool _typedShown;        // the row above the bar is in use
    private (int Height, int Width) _applied;   // the size the screen was last laid out for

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

    /// <summary>True when the terminal has another size than the one the bar was last drawn for (also when it is hidden for lack of room).</summary>
    public bool SizeChanged => _wanted && (_height(), _width()) != _applied;

    /// <summary>Reserves the last row. Call once, at the start of an empty line (before the banner).</summary>
    public void Enable()
    {
        if (!_active || _wanted) return;
        _wanted = true;
        _applied = (_height(), _width());
        if (!_exitHooked) AppDomain.CurrentDomain.ProcessExit += (_, _) => Disable();
        _exitHooked = true;
        var h = _applied.Height;
        if (h < MinHeight) return;
        // make sure the cursor line is above the reserved row, then restrict scrolling to rows 1..h-2 (row h-1 stays blank as a gap above the bar)
        _out.Write($"\n{Esc}7{Esc}[1;{h - 2}r{Esc}8{Esc}[{h - 2};1H");
        _out.Flush();
        _enabled = true;
    }

    /// <summary>Redraws the bar without moving the cursor. A new terminal size is picked up first.</summary>
    public void Render(StatusBarContent content)
    {
        if (!_wanted) return;
        var size = (Height: _height(), Width: _width());
        var sb = new StringBuilder();
        if (size != _applied)
        {
            _applied = size;
            var room = size.Height >= MinHeight;
            if (_enabled || room) sb.Append(MakeRoom);
            _enabled = room;
        }
        if (_enabled) Draw(sb, content, size.Height, Math.Max(20, size.Width));
        if (sb.Length == 0) return;
        _out.Write(sb.ToString());
        _out.Flush();
    }

    /// <summary>
    /// After a resize nobody knows which row the cursor is on: terminals move the content in different ways, and asking for the position
    /// would compete with the key reader. So everything is relative to the cursor. The scroll region is lifted; two index steps down and
    /// two rows up scroll just enough to leave two free rows below the cursor, and keep its column (a line feed might not); then the rows
    /// below it are erased, which takes away the old bar wherever it ended up. The cursor's own row is never touched. What can be
    /// below it besides the bar, a completion menu or the end of a wrapped input line, is drawn again by the editor with the next key.
    /// </summary>
    private const string MakeRoom = $"{Esc}7{Esc}[r{Esc}8{Esc}D{Esc}D{Esc}[2A{Esc}7{Esc}[1B\r{Esc}[J{Esc}8";

    private void Draw(StringBuilder sb, StatusBarContent content, int h, int width)
    {
        sb.Append($"{Esc}7{Esc}[1;{h - 2}r");
        if (content.Typed is not null || _typedShown) sb.Append($"{Esc}[{h - 1};1H{Esc}[2K{Typed(content.Typed, width)}");
        _typedShown = content.Typed is not null;
        sb.Append($"{Esc}[{h};1H{Esc}[2K");
        var plan = content.Mode == AgentMode.Plan;
        var chip = plan ? " PLAN " : " EXECUTE ";
        var (left, right, gap) = Layout(chip, content, width);
        string fg = "", warnOn = $"{Esc}[1m", warnOff = $"{Esc}[22m";
        if (_theme.UseColor)
        {
            var chipBg = plan ? _theme.Warning.Foreground : _theme.Success.Foreground;
            var barBg = _theme.Light ? LightBarBg : DarkBarBg;
            var chipFg = _theme.Light ? new Color(0xFF, 0xFF, 0xFF) : new Color(0x16, 0x16, 0x1A);
            sb.Append($"{Esc}[1;38;2;{chipFg.R};{chipFg.G};{chipFg.B};48;2;{chipBg.R};{chipBg.G};{chipBg.B}m{chip}");
            sb.Append($"{Esc}[22;39;48;2;{barBg.R};{barBg.G};{barBg.B}m");
            fg = Foreground(_theme.Light ? LightBarFg : DarkBarFg);
            warnOn += Foreground(_theme.Light ? LightBarWarn : DarkBarWarn);
            warnOff += fg;
        }
        else sb.Append($"{Esc}[7;1m{chip}{Esc}[22m");
        sb.Append(fg).Append(left).Append(' ', gap);
        foreach (var (text, warn) in right) sb.Append(warn ? warnOn + text + warnOff : text);
        sb.Append($"{Esc}[0m{Esc}8");
    }

    /// <summary>One row: how many messages wait and the end of the unsent text, where the user is typing.</summary>
    private string Typed(TypedText? typed, int width)
    {
        if (typed is null) return "";
        var queued = typed.Queued > 0 ? $"{typed.Queued} queued  " : "";
        var room = width - 1 - queued.Length - _theme.Prompt.Length;
        var text = TerminalText.OneLine(typed.Draft);
        if (Band.Cells(text) > room)
        {
            var runes = text.EnumerateRunes().ToList();
            var used = Band.Cells(_theme.Ellipsis);
            var from = runes.Count;
            while (from > 0 && used + Band.Cells(runes[from - 1].ToString()) <= room) used += Band.Cells(runes[--from].ToString());
            text = _theme.Ellipsis + string.Concat(runes.Skip(from));
        }
        return $"{Esc}[2m{queued}{Esc}[22m{(typed.Draft.Length > 0 ? _theme.Prompt + text : "")}";
    }

    private static string Foreground(Color c) => $"{Esc}[38;2;{c.R};{c.G};{c.B}m";

    // Bar colours are local (Theme.Dim is too faint on the bar background): every pair has WCAG contrast >= 4.5:1.
    public static readonly Color DarkBarBg = new(0x2A, 0x2A, 0x31);
    public static readonly Color DarkBarFg = new(0xB4, 0xB4, 0xBC);
    public static readonly Color DarkBarWarn = new(0xE8, 0xB8, 0x6B);
    public static readonly Color LightBarBg = new(0xE4, 0xE4, 0xDE);
    public static readonly Color LightBarFg = new(0x55, 0x55, 0x5D);
    public static readonly Color LightBarWarn = new(0x8A, 0x4F, 0x00);

    /// <summary>The model may be cut down to this many cells before something on the right is dropped for it.</summary>
    private const int MinModel = 16;
    private const int MaxBranch = 24;

    /// <summary>
    /// Chooses the parts on the right and the length of the model so that chip + left + gap + right never exceeds the width (no ANSI
    /// involved). On a narrow terminal the parts go in this order: the /help hint, the branch, the directory, the todo progress, the
    /// token usage and, last, the context fill.
    /// </summary>
    private (string Left, IReadOnlyList<(string Text, bool Warn)> Right, int Gap) Layout(string chip, StatusBarContent c, int width)
    {
        var remaining = width - chip.Length;
        var model = TerminalText.OneLine(c.Model);
        // As shown, left to right; Rank says what stays longest.
        var parts = new List<(string Text, bool Warn, int Rank)>();
        if (c.Context is { } fill) parts.Add(($"ctx {fill}%", c.ContextHigh, 0));
        if (c.TodosTotal > 0) parts.Add(($"todo {c.TodosDone}/{c.TodosTotal}", false, 2));
        if (!string.IsNullOrEmpty(c.Usage)) parts.Add((c.Usage, false, 1));
        var dir = TerminalText.OneLine(Path.GetFileName(c.Workspace.TrimEnd('/', '\\')));
        if (dir.Length > 0) parts.Add((dir, false, 3));
        if (!string.IsNullOrEmpty(c.Branch)) parts.Add((Band.Fit(TerminalText.OneLine(c.Branch), MaxBranch, _theme.Ellipsis), false, 4));
        parts.Add(("/help", false, 5));

        while (true)
        {
            var right = new List<(string Text, bool Warn)>();
            foreach (var (text, warn, _) in parts)
            {
                right.Add((right.Count == 0 ? " " : $"  {_theme.Bullet}  ", false));
                right.Add((text, warn));
            }
            if (right.Count > 0) right.Add((" ", false));
            var used = right.Sum(r => Band.Cells(r.Text));
            var room = remaining - used - (used > 0 ? 1 : 0) - 2;   // for the model between its two spaces
            if (room >= Math.Min(Band.Cells(model), MinModel) || parts.Count == 0)
            {
                var left = room > 0 ? $" {Band.Fit(model, room, _theme.Ellipsis)} " : "";
                return (left, right, Math.Max(0, remaining - used - Band.Cells(left)));
            }
            parts.Remove(parts.MaxBy(p => p.Rank));
        }
    }

    /// <summary>Gives the whole screen back and clears the bar row.</summary>
    public void Disable()
    {
        if (!_wanted) return;
        _wanted = false;
        if (!_enabled) return;
        _enabled = false;
        _out.Write($"{Esc}7{Esc}[r{Esc}[{_height()};1H{Esc}[2K{Esc}8");
        _out.Flush();
    }
}

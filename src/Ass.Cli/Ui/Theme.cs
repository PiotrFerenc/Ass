using Ass.Application.Models;
using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>
/// The look of the user interface: glyphs and the current palette. There is one instance, which every component keeps, so /theme takes effect
/// everywhere at once. A style is several words long and could be read half-written by the spinner's timer; that is why
/// the palette is immutable and replaced as a whole. Read the styles when drawing, do not store them.
/// </summary>
public sealed class Theme(bool useColor, bool unicode, bool light = false)
{
    private volatile Palette _palette = new(useColor, light);

    public bool UseColor => useColor;
    public bool Unicode => unicode;
    public bool Light => _palette.Light;

    public Style Plain => _palette.Plain;
    public Style Accent => _palette.Accent;
    public Style Dim => _palette.Dim;
    public Style Success => _palette.Success;
    public Style Error => _palette.Error;
    public Style Warning => _palette.Warning;
    public Style Added => _palette.Added;
    public Style Removed => _palette.Removed;
    public Style Hunk => _palette.Hunk;
    public Style Heading => _palette.Heading;
    public Style Keyword => _palette.Keyword;
    public Style StringLiteral => _palette.StringLiteral;
    public Style Comment => _palette.Comment;
    public Style Number => _palette.Number;
    public Style Code => _palette.Code;
    public Style AddedLine => _palette.AddedLine;
    public Style RemovedLine => _palette.RemovedLine;
    public Style AddedWord => _palette.AddedWord;
    public Style RemovedWord => _palette.RemovedWord;
    public Style DiffBlock => _palette.DiffBlock;
    public Style CodeBlock => _palette.CodeBlock;
    public Style Alert => _palette.Alert;

    public string Bullet => Unicode ? "·" : "-";
    public string Check => Unicode ? "✓" : "v";
    public string Cross => Unicode ? "✗" : "x";
    public string Rule => Unicode ? "─" : "-";
    public string Prompt => Unicode ? "› " : "> ";
    public string Ellipsis => Unicode ? "…" : "...";

    public void SwitchTo(bool light) => _palette = new Palette(useColor, light);

    /// <summary>The style on the background of a block; the terminal's default text colour becomes the block's own.</summary>
    public static Style On(Style style, Style block) =>
        new(style.Foreground == Color.Default ? block.Foreground : style.Foreground, block.Background, style.Decoration);

    /// <param name="setting">Ass:Theme; the environment variable ASS_THEME wins over it.</param>
    public static Theme For(IAnsiConsole console, Func<string, string?>? getEnv = null, ThemeSetting setting = ThemeSetting.Auto)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var noColorEnv = !string.IsNullOrEmpty(getEnv("NO_COLOR"));
        var caps = console.Profile.Capabilities;
        var color = !noColorEnv && caps.ColorSystem != ColorSystem.NoColors;
        return new Theme(color, caps.Unicode, DetectLight(getEnv, setting));
    }

    /// <summary>The theme a start would use: ASS_THEME, then the setting, then what is known about the terminal.</summary>
    internal static bool DetectLight(Func<string, string?> getEnv, ThemeSetting setting = ThemeSetting.Auto) => IsLight(FromEnvironment(getEnv) ?? setting, getEnv);

    /// <summary>ASS_THEME=light|dark|auto; null when it is not set or has another value.</summary>
    internal static ThemeSetting? FromEnvironment(Func<string, string?> getEnv) => Parse(getEnv("ASS_THEME"));

    /// <summary>Only the names count: Enum.TryParse alone would take numbers too.</summary>
    internal static ThemeSetting? Parse(string? name) =>
        Enum.TryParse<ThemeSetting>(name?.Trim(), ignoreCase: true, out var setting) && string.Equals(setting.ToString(), name!.Trim(), StringComparison.OrdinalIgnoreCase) ? setting : null;

    /// <summary>Auto reads COLORFGBG ("fg;bg" or "fg;default;bg"); unknown means dark.</summary>
    internal static bool IsLight(ThemeSetting setting, Func<string, string?> getEnv)
    {
        if (setting == ThemeSetting.Light) return true;
        if (setting == ThemeSetting.Dark) return false;
        var fgbg = getEnv("COLORFGBG");
        if (string.IsNullOrWhiteSpace(fgbg)) return false;
        var parts = fgbg.Split(';');
        return int.TryParse(parts[^1], out var bg) && bg is 7 or 15;
    }
}

/// <summary>The styles of one variant of the theme. With NO_COLOR or colourless terminals only text decorations are used.</summary>
internal sealed class Palette
{
    public Style Plain { get; }
    public Style Accent { get; }
    public Style Dim { get; }
    public Style Success { get; }
    public Style Error { get; }
    public Style Warning { get; }
    public Style Added { get; }
    public Style Removed { get; }
    public Style Hunk { get; }
    public Style Heading { get; }
    public Style Keyword { get; }
    public Style StringLiteral { get; }
    public Style Comment { get; }
    public Style Number { get; }
    public Style Code { get; }
    public Style AddedLine { get; }
    public Style RemovedLine { get; }
    /// <summary>The changed words inside an added or removed line: a stronger background of the same hue with its own text colour.</summary>
    public Style AddedWord { get; }
    public Style RemovedWord { get; }
    /// <summary>Text and background of a diff outside its changed lines (gutter, context, headers).</summary>
    public Style DiffBlock { get; }
    /// <summary>Text and background of a fenced code block in the model's answer.</summary>
    public Style CodeBlock { get; }
    /// <summary>Banner for an approval request: inverted, bold band (text on the accent colour), distinct from PLAN mode text.</summary>
    public Style Alert { get; }
    public bool Light { get; }

    public Palette(bool useColor, bool light)
    {
        Light = light;
        Plain = Style.Plain;
        if (useColor)
        {
            // Minimal palette (design variant E): terminal-default text, grey secondary text, one warm accent.
            // Colours are true-colour values; Spectre downgrades them on 256/16-colour terminals.
            var dim = light ? new Color(0x55, 0x55, 0x5D) : new Color(0xA3, 0xA3, 0xAB);
            var acc = light ? new Color(0x9A, 0x5B, 0x00) : new Color(0xE8, 0xB8, 0x6B);
            var ok = light ? new Color(0x1F, 0x7A, 0x45) : new Color(0x8F, 0xC9, 0xA0);
            var err = light ? new Color(0xB3, 0x26, 0x1E) : new Color(0xE8, 0x8A, 0x8A);
            var addBg = light ? new Color(0xE6, 0xF2, 0xEA) : new Color(0x1F, 0x2B, 0x24);
            var delBg = light ? new Color(0xF8, 0xE5, 0xE3) : new Color(0x2E, 0x20, 0x22);
            Accent = new Style(acc);
            Dim = new Style(dim);
            Success = new Style(ok);
            Error = new Style(err);
            Warning = new Style(acc);
            Added = new Style(ok);
            Removed = new Style(err);
            AddedLine = new Style(ok, addBg);
            RemovedLine = new Style(err, delBg);
            AddedWord = light ? new Style(new Color(0x0F, 0x4A, 0x28), new Color(0xB4, 0xDF, 0xC2)) : new Style(new Color(0xE3, 0xF7, 0xE9), new Color(0x2F, 0x5A, 0x40));
            RemovedWord = light ? new Style(new Color(0x7A, 0x12, 0x0C), new Color(0xF2, 0xBD, 0xB8)) : new Style(new Color(0xFF, 0xE4, 0xE4), new Color(0x6A, 0x2F, 0x36));
            // Every block has its own background: diff neutral grey, code blue; the status bar and the approval band have theirs.
            // The text colour is explicit, because the terminal's default may be unreadable on a background chosen here.
            var text = light ? new Color(0x24, 0x24, 0x2A) : new Color(0xDC, 0xDC, 0xE2);
            DiffBlock = new Style(text, light ? new Color(0xF2, 0xF2, 0xEF) : new Color(0x1E, 0x1E, 0x21));
            CodeBlock = new Style(text, light ? new Color(0xE8, 0xEF, 0xF9) : new Color(0x1A, 0x23, 0x33));
            // Inverted band: light text on the accent (light theme) / dark text on the accent (dark theme).
            Alert = new Style(light ? new Color(0xFF, 0xFF, 0xFF) : new Color(0x1A, 0x1A, 0x1A), acc, Decoration.Bold);
            Hunk = new Style(dim);
            Heading = new Style(decoration: Decoration.Bold);
            Keyword = new Style(light ? new Color(0x6A, 0x4C, 0xC4) : new Color(0xB9, 0xA3, 0xFF));
            StringLiteral = new Style(light ? new Color(0xA0, 0x4A, 0x10) : new Color(0xF2, 0xB3, 0x8A));
            Comment = new Style(dim);
            Number = new Style(light ? new Color(0x1F, 0x6F, 0x8B) : new Color(0x7D, 0xB8, 0xC4));
            Code = Plain;
        }
        else
        {
            Accent = new Style(decoration: Decoration.Bold);
            Dim = new Style(decoration: Decoration.Dim);
            Success = Plain;
            Error = new Style(decoration: Decoration.Bold);
            Warning = new Style(decoration: Decoration.Bold);
            Added = Plain;
            Removed = Plain;
            Hunk = new Style(decoration: Decoration.Dim);
            Heading = new Style(decoration: Decoration.Bold);
            Keyword = new Style(decoration: Decoration.Bold);
            StringLiteral = Plain;
            Comment = new Style(decoration: Decoration.Dim);
            Number = Plain;
            Code = Plain;
            AddedLine = Plain;
            RemovedLine = Plain;
            AddedWord = Plain;
            RemovedWord = Plain;
            DiffBlock = Plain;
            CodeBlock = Plain;
            Alert = new Style(decoration: Decoration.Invert | Decoration.Bold);
        }
    }
}

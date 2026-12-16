using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Colour palette. With NO_COLOR or colourless terminals only text decorations are used.</summary>
public sealed class Theme
{
    public bool UseColor { get; }
    public bool Unicode { get; }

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

    public string Bullet => Unicode ? "●" : "*";
    public string Check => Unicode ? "✔" : "v";
    public string Cross => Unicode ? "✘" : "x";
    public string Ellipsis => Unicode ? "…" : "...";

    public Theme(bool useColor, bool unicode)
    {
        UseColor = useColor;
        Unicode = unicode;
        Plain = Style.Plain;
        if (useColor)
        {
            Accent = new Style(Color.DeepSkyBlue1, decoration: Decoration.Bold);
            Dim = new Style(Color.Grey);
            Success = new Style(Color.Green3);
            Error = new Style(Color.Red1);
            Warning = new Style(Color.Orange1);
            Added = new Style(Color.Green3);
            Removed = new Style(Color.Red1);
            Hunk = new Style(Color.Cyan1);
            Heading = new Style(Color.White, decoration: Decoration.Bold);
            Keyword = new Style(Color.MediumPurple1);
            StringLiteral = new Style(Color.DarkOrange3);
            Comment = new Style(Color.Grey);
            Number = new Style(Color.Yellow3);
            Code = new Style(Color.Grey85);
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
        }
    }

    public static Theme For(IAnsiConsole console, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var noColorEnv = !string.IsNullOrEmpty(getEnv("NO_COLOR"));
        var caps = console.Profile.Capabilities;
        var color = !noColorEnv && caps.ColorSystem != ColorSystem.NoColors;
        return new Theme(color, caps.Unicode);
    }
}

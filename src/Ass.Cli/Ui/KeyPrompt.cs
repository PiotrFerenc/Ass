using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Single-key y/n question in the style of the approval prompt. Anything but an explicit y is a no.</summary>
public static class KeyPrompt
{
    public static async Task<bool> ConfirmAsync(IAnsiConsole console, Theme theme, string question, CancellationToken ct)
    {
        console.Write(new Text(question + "  ", theme.Plain));
        if (!console.Profile.Capabilities.Interactive)
        {
            console.WriteLine();
            console.Write(new Text("Non-interactive console: answered no.", theme.Dim));
            console.WriteLine();
            return false;
        }
        console.Write(new Text("y", theme.Accent));
        console.Write(new Text(" yes   ", theme.Dim));
        console.Write(new Text("n", theme.Accent));
        console.Write(new Text(" no   ", theme.Dim));
        while (true)
        {
            var key = await console.Input.ReadKeyAsync(intercept: true, ct).ConfigureAwait(false);
            if (key is null) { console.WriteLine(); return false; }   // input closed
            var k = key.Value;
            if (char.ToLowerInvariant(k.KeyChar) == 'y') { console.WriteLine(); return true; }
            if (char.ToLowerInvariant(k.KeyChar) == 'n' || k.Key == ConsoleKey.Escape) { console.WriteLine(); return false; }
        }
    }

    /// <summary>A highlighted one-line band (theme.Alert), like the approval title.</summary>
    public static void Band(IAnsiConsole console, Theme theme, string text)
    {
        var width = Math.Clamp(console.Profile.Width - 1, 20, 110);
        var line = " " + text;
        console.Write(new Text(line.Length < width ? line.PadRight(width) : line, theme.Alert));
        console.WriteLine();
    }
}

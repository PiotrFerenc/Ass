using Spectre.Console;

namespace Ass.Cli.Ui;

public static class Banner
{
    public static void Render(IAnsiConsole console, Theme theme, string model, AgentMode mode, string workspaceRoot)
    {
        console.Write(new Text("Ass", theme.Accent));
        console.Write(new Text(" - C# coding agent", theme.Dim));
        console.WriteLine();
        console.Write(new Text($"  model:     {model}", theme.Plain));
        console.WriteLine();
        console.Write(new Text("  mode:      ", theme.Plain));
        console.Write(new Text(StreamingRenderer.ModeBadge(mode), mode == AgentMode.Plan ? theme.Warning : theme.Success));
        console.WriteLine();
        console.Write(new Text($"  workspace: {workspaceRoot}", theme.Plain));
        console.WriteLine();
        console.Write(new Text("  Type /help for commands. Ctrl+C cancels the current turn.", theme.Dim));
        console.WriteLine();
    }
}

using Spectre.Console;

namespace Ass.Cli.Ui;

public static class Banner
{
    public static void Render(IAnsiConsole console, Theme theme, string model, AgentMode mode, string workspaceRoot)
    {
        console.WriteLine();
        console.Write(new Text("ass", theme.Accent));
        console.Write(new Text($"  {model}  ", theme.Dim));
        console.Write(new Text(StreamingRenderer.ModeBadge(mode), mode == AgentMode.Plan ? theme.Warning : theme.Success));
        console.WriteLine();
        console.Write(new Text(workspaceRoot, theme.Dim));
        console.WriteLine();
        console.Write(new Text("/help for commands · Ctrl+C cancels the turn", theme.Dim));
        console.WriteLine();
        console.WriteLine();
    }
}

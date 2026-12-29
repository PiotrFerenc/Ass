using System.Globalization;

namespace Ass.Cli.Ui.Commands;

/// <summary>/output: the full result of a finished tool call, which the conversation only shows as one line.</summary>
internal sealed class OutputCommand : ISlashCommand
{
    public string Name => "output";
    public string Description => "Show the full result of the last (or n-th last) tool call";
    public string Usage => "/output [n]";

    public Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
    {
        var log = ctx.Services.Outputs;
        var back = 1;
        if (args.Count > 1 || args.Count == 1 && !(int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out back) && back > 0))
            ctx.Say($"Usage: {Usage}, where 1 is the last call.", ctx.Theme.Warning);
        else if (log is null || log.Count == 0)
            ctx.Say("No tool results yet.", ctx.Theme.Dim);
        else if (log.Get(back) is not { } entry)
            ctx.Say($"Only the last {log.Count} tool {(log.Count == 1 ? "result is" : "results are")} kept.", ctx.Theme.Warning);
        else
        {
            ctx.Say($"{(entry.Failed ? ctx.Theme.Cross : ctx.Theme.Check)} {entry.Call}", entry.Failed ? ctx.Theme.Error : ctx.Theme.Dim);
            ctx.Say(string.IsNullOrWhiteSpace(entry.Text) ? "(no output)" : entry.Text.TrimEnd());
        }
        return Task.CompletedTask;
    }
}

using System.ComponentModel;
using Ass.Application.Features.Shell;
using Ass.Application.Models;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Background process group: a server or watcher that keeps running while the agent works with it.</summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> BackgroundTools() =>
    [
        Fn(ToolNames.ShellStart, "Starts a command that keeps running, e.g. a web API to send requests to, and returns its process id. Requires user approval. Use run_shell for commands that end.", ShellStart),
        Fn(ToolNames.ShellOutput, "Output of a background process since the last call, and whether it still runs. Without id: lists the processes.", ShellOutput),
        Fn(ToolNames.ShellStop, "Stops a background process and everything it started.", ShellStop),
    ];

    private async Task<string> ShellStart([Description("Command line to run.")] string command,
        [Description("Workspace-relative, default: the root.")] string? working_directory = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new StartBackgroundCommand(command, Blank(working_directory)), ct), Background);

    private async Task<string> ShellOutput([Description("Process id.")] string? id = null,
        [Description("Seconds to wait for output (0-120).")] int wait_seconds = 0,
        [Description("Wait for this text, e.g. 'Now listening'.")] string? until = null, CancellationToken ct = default) =>
        Blank(id) is { } process
            ? Render(await mediator.Send(new ReadBackgroundQuery(process, TimeSpan.FromSeconds(wait_seconds), Blank(until)), ct), Background)
            : Render(await mediator.Send(new ListBackgroundQuery(), ct), l => ToolOutput.Lines(l.Select(p => $"{State(p)}: {p.Command}"), "No background processes."));

    private async Task<string> ShellStop([Description("Process id.")] string id, CancellationToken ct = default) =>
        Render(await mediator.Send(new StopBackgroundCommand(id), ct), Background);

    private static string State(BackgroundProcess p) => p.Running ? $"{p.Id} running" : $"{p.Id} ended with exit code {p.ExitCode}";

    private static string Background(BackgroundOutput o)
    {
        var notes = (o.SkippedChars > 0 ? $" ({o.SkippedChars} older characters dropped)" : "") + (o.Found == false ? " (the text to wait for did not appear)" : "");
        return ToolOutput.BoundHeadTail($"{State(o.Process)}{notes}\n{(o.Text.Length == 0 ? "(no new output)" : ToolOutput.CollapseRepeats(o.Text))}");
    }
}

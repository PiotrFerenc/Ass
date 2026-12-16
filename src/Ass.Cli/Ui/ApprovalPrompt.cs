using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Port used by the agent layer to ask the user for tool approval.</summary>
public interface IApprovalPresenter
{
    Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default);
}

public sealed class ApprovalPrompt : IApprovalPresenter
{
    private enum Option { Accept, Reject, Always, ShowFull }

    private readonly IAnsiConsole _console;
    private readonly Theme _theme;
    private readonly DiffRenderer _diff;

    public ApprovalPrompt(IAnsiConsole console, Theme theme)
    {
        _console = console;
        _theme = theme;
        _diff = new DiffRenderer(console, theme);
    }

    public async Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        _console.Write(new Text($"{_theme.Bullet} Approval required: {request.ToolName}", _theme.Warning));
        _console.WriteLine();
        if (!string.IsNullOrWhiteSpace(request.ArgumentsSummary))
        {
            _console.Write(new Text($"  {StreamingRenderer.Truncate(request.ArgumentsSummary, 200)}", _theme.Dim));
            _console.WriteLine();
        }

        var hidden = 0;
        if (!string.IsNullOrWhiteSpace(request.Diff)) hidden = _diff.Render(request.Diff);

        if (!_console.Profile.Capabilities.Interactive)
        {
            const string msg = "Non-interactive console: tool call rejected automatically.";
            _console.Write(new Text(msg, _theme.Error));
            _console.WriteLine();
            return new ApprovalDecision(ApprovalChoice.Reject, msg);
        }

        _console.Write(new Text("  Tip: to change the proposal, reject and describe the edit in your next message.", _theme.Dim));
        _console.WriteLine();

        while (true)
        {
            var prompt = new SelectionPrompt<Option>()
                .Title("Allow this action?")
                .UseConverter(o => o switch
                {
                    Option.Accept => "Accept",
                    Option.Reject => "Reject",
                    Option.Always => request.AlwaysAllowLabel ?? $"Always allow {request.ToolName}",
                    _ => $"Show full diff ({hidden} more lines)",
                })
                .AddChoices(Option.Accept, Option.Reject, Option.Always);
            if (hidden > 0) prompt.AddChoices(Option.ShowFull);

            var choice = await prompt.ShowAsync(_console, cancellationToken);
            switch (choice)
            {
                case Option.ShowFull:
                    _diff.Render(request.Diff!, maxLines: null);
                    hidden = 0;
                    continue;
                case Option.Accept: return new ApprovalDecision(ApprovalChoice.Accept);
                case Option.Always: return new ApprovalDecision(ApprovalChoice.AlwaysAllow);
                default: return new ApprovalDecision(ApprovalChoice.Reject, "Rejected by user.");
            }
        }
    }
}

using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Port used by the agent layer to ask the user for tool approval.</summary>
public interface IApprovalPresenter
{
    Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default);
}

public sealed class ApprovalPrompt : IApprovalPresenter
{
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
        // Approval lives in the stream: a highlighted band "tool  args  +3 -1", the diff, one line of keys.
        var (added, removed) = CountChanges(request.Diff);
        var width = DiffRenderer.ContentWidth(_console);
        var counts = "";
        if (added > 0) counts += $"  +{added}";
        if (removed > 0) counts += $" -{removed}";
        var title = $" {_theme.Bullet} approval  {request.ToolName}";
        if (!string.IsNullOrWhiteSpace(request.ArgumentsSummary)) title += $"  {StreamingRenderer.Truncate(request.ArgumentsSummary, 120)}";
        var room = width - counts.Length;
        if (title.Length > room)
        {
            var ell = _theme.Ellipsis;
            title = room > ell.Length ? title[..(room - ell.Length)] + ell : title[..Math.Max(0, room)];
        }
        title += counts;
        _console.Write(new Text(title.Length < width ? title.PadRight(width) : title, _theme.Alert));
        _console.WriteLine();

        var hidden = 0;
        if (!string.IsNullOrWhiteSpace(request.Diff)) hidden = _diff.Render(request.Diff);

        if (!_console.Profile.Capabilities.Interactive)
        {
            const string msg = "Non-interactive console: tool call rejected automatically.";
            _console.Write(new Text(msg, _theme.Error));
            _console.WriteLine();
            return new ApprovalDecision(ApprovalChoice.Reject, msg);
        }

        while (true)
        {
            WriteKeys(request, hidden);
            var key = await ReadKeyAsync(cancellationToken);
            _console.WriteLine();
            switch (char.ToLowerInvariant(key.KeyChar))
            {
                case 'y': return new ApprovalDecision(ApprovalChoice.Accept);
                case 'a': return new ApprovalDecision(ApprovalChoice.AlwaysAllow);
                case 'n': return new ApprovalDecision(ApprovalChoice.Reject, "Rejected by user.");
                case 'd' when hidden > 0:
                    _diff.Render(request.Diff!, maxLines: null);
                    hidden = 0;
                    continue;
            }
            if (key.Key == ConsoleKey.Escape) return new ApprovalDecision(ApprovalChoice.Reject, "Rejected by user.");
        }
    }

    private async Task<ConsoleKeyInfo> ReadKeyAsync(CancellationToken ct)
    {
        while (true)
        {
            var key = await _console.Input.ReadKeyAsync(intercept: true, ct);
            if (key is { } k && (char.ToLowerInvariant(k.KeyChar) is 'y' or 'a' or 'n' or 'd' || k.Key == ConsoleKey.Escape)) return k;
            if (key is null) return new ConsoleKeyInfo('n', ConsoleKey.N, false, false, false);   // input closed: reject
        }
    }

    private void WriteKeys(ApprovalRequest request, int hidden)
    {
        void Key(string key, string label)
        {
            _console.Write(new Text(key, _theme.Accent));
            _console.Write(new Text($" {label}   ", _theme.Dim));
        }
        Key("y", "accept");
        Key("a", request.AlwaysAllowLabel ?? "always");
        if (hidden > 0) Key("d", $"full diff ({hidden} more lines)");
        Key("n", "reject");
    }

    private static (int Added, int Removed) CountChanges(string? diff)
    {
        if (string.IsNullOrEmpty(diff)) return (0, 0);
        var added = 0;
        var removed = 0;
        foreach (var line in diff.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)) continue;
            if (line.StartsWith('+')) added++;
            else if (line.StartsWith('-')) removed++;
        }
        return (added, removed);
    }
}

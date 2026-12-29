using System.Text;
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
        // Approval lives in the stream: a highlighted band "tool  args  +3 -1", the preview, one line of keys.
        var width = Band.Width(_console);
        var counts = Counts(request);
        var title = $" {_theme.Bullet} approval  {request.ToolName}";
        if (!string.IsNullOrWhiteSpace(request.ArgumentsSummary)) title += $"  {StreamingRenderer.Truncate(request.ArgumentsSummary, 120)}";
        title = Band.Fit(VisibleText.Line(title), width - counts.Length, _theme.Ellipsis) + counts;
        _console.Write(new Text(Band.Pad(title, width), _theme.Alert));
        _console.WriteLine();

        var hidden = ShowPreview(request, DiffRenderer.DefaultMaxLines);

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
                case 'n': return Rejected();
                case 'c':
                    if (await ReadCommentAsync(cancellationToken) is { } comment) return Rejected(comment);
                    continue;
                case 'd' when hidden > 0:
                    hidden = ShowPreview(request, maxLines: null);
                    continue;
            }
            if (key.Key == ConsoleKey.Escape) return Rejected();
        }
    }

    private static ApprovalDecision Rejected(string? comment = null) => new(ApprovalChoice.Reject, "Rejected by user.", comment);

    /// <summary>Returns the number of lines that were folded away; a command is always shown in full.</summary>
    private int ShowPreview(ApprovalRequest request, int? maxLines)
    {
        if (string.IsNullOrWhiteSpace(request.Diff)) return 0;
        return request.Kind switch
        {
            PreviewKind.Diff => _diff.Render(request.Diff, maxLines),
            PreviewKind.Command => _diff.RenderText(request.Diff, maxLines: null),
            _ => _diff.RenderText(request.Diff, maxLines),
        };
    }

    /// <summary>Changed lines of a diff. The length of a command that may have scrolled its first lines off the screen.</summary>
    private static string Counts(ApprovalRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Diff)) return "";
        if (request.Kind == PreviewKind.Command) return request.Diff.AsSpan().TrimEnd('\n').Count('\n') is > 0 and var breaks ? $"  {breaks + 1} lines" : "";
        if (request.Kind != PreviewKind.Diff) return "";
        var changes = DiffSummary.Of(request.Diff);
        return (changes.Added > 0 ? $"  +{changes.Added}" : "") + (changes.Removed > 0 ? $" -{changes.Removed}" : "");
    }

    private async Task<ConsoleKeyInfo> ReadKeyAsync(CancellationToken ct)
    {
        while (true)
        {
            var key = await _console.Input.ReadKeyAsync(intercept: true, ct);
            if (key is { } k && (char.ToLowerInvariant(k.KeyChar) is 'y' or 'a' or 'n' or 'c' or 'd' || k.Key == ConsoleKey.Escape)) return k;
            if (key is null) return new ConsoleKeyInfo('n', ConsoleKey.N, false, false, false);   // input closed: reject
        }
    }

    /// <summary>
    /// Reads one line saying what the agent should do instead; null when the user went back with Esc or sent nothing. A line end with more input
    /// right behind it is part of a paste and becomes a space: the rest must not be taken for the keys of this or the next approval.
    /// </summary>
    private async Task<string?> ReadCommentAsync(CancellationToken ct)
    {
        _console.Write(new Text("Say what to do instead. ", _theme.Dim));
        WriteKey("Enter", "reject and send");
        WriteKey("Esc", "back");
        _console.WriteLine();
        var text = new StringBuilder();
        DrawComment("");
        while (true)
        {
            var key = await _console.Input.ReadKeyAsync(intercept: true, ct);
            var more = _console.Input.IsKeyAvailable();
            if (key is null || key.Value.Key == ConsoleKey.Escape && !more)
            {
                _console.WriteLine();
                return null;
            }
            var k = key.Value;
            if (k.Key == ConsoleKey.Enter || k.KeyChar is '\r' or '\n')
            {
                if (!more)
                {
                    DrawComment(text.ToString());
                    _console.WriteLine();
                    return text.ToString().Trim() is { Length: > 0 } comment ? comment : null;
                }
                text.Append(' ');
            }
            else if (k.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0) text.Length -= text.Length > 1 && char.IsSurrogatePair(text[^2], text[^1]) ? 2 : 1;
            }
            else if (!char.IsControl(k.KeyChar)) text.Append(k.KeyChar);
            if (!more) DrawComment(text.ToString());   // a paste is drawn once
        }
    }

    /// <summary>Redraws the comment in its one row: of a long text the end is shown, where the cursor is.</summary>
    private void DrawComment(string text)
    {
        var room = Band.Width(_console) - 1 - Band.Cells(_theme.Prompt);
        var line = VisibleText.Line(text);
        if (line.Length > room) line = line[^room..];   // a character takes at least one cell; the loop below handles those that take two
        while (Band.Cells(line) > room || line.Length > 0 && char.IsLowSurrogate(line[0])) line = line[1..];
        var output = _console.Profile.Out.Writer;
        output.Write('\r');
        _console.Write(new Text(_theme.Prompt + Band.Pad(line, room)));
        output.Write('\r');
        _console.Write(new Text(_theme.Prompt + line));
    }

    private void WriteKey(string key, string label)
    {
        _console.Write(new Text(key, _theme.Accent));
        _console.Write(new Text($" {label}   ", _theme.Dim));
    }

    private void WriteKeys(ApprovalRequest request, int hidden)
    {
        WriteKey("y", "accept");
        WriteKey("a", request.AlwaysAllowLabel ?? "always");
        if (hidden > 0) WriteKey("d", $"full {(request.Kind == PreviewKind.Diff ? "diff" : "text")} ({hidden} more lines)");
        WriteKey("n", "reject");
        WriteKey("c", "reject with a comment");
    }
}

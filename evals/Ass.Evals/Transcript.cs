using System.Globalization;
using System.Text;
using System.Text.Json;
using Ass.Agent.Runtime;

namespace Ass.Evals;

/// <summary>
/// Readable record of one run: prompts, assistant text, tool calls with compact arguments and a bounded result excerpt, approvals and
/// their outcome, usage per turn, then the checks and constraint verdicts. It exists so that a failed run can be explained without
/// re-running it. Every piece of text goes through <paramref name="scrub"/> (the product's secret scrubbers) before it is kept, and the
/// whole transcript is capped: once <paramref name="maxChars"/> is reached further content is dropped and the fact is stated.
/// </summary>
public sealed class TranscriptRecorder(Func<string, string>? scrub = null, int maxChars = TranscriptRecorder.DefaultMaxChars)
{
    public const int DefaultMaxChars = 200_000;
    public const int MaxArgumentChars = 400;
    public const int MaxResultChars = 800;
    public const int MaxTextChars = 6_000;
    internal const string TruncatedNotice = "[transcript truncated: size limit reached]";

    private readonly StringBuilder _sb = new();
    private readonly StringBuilder _text = new();
    private bool _full;

    /// <summary>
    /// Applied to every text BEFORE it is shortened (a secret cut in half would no longer be recognised) and once more to the whole
    /// transcript when it is rendered, so that anything recorded before the secrets were known (they come with the settings) is covered too.
    /// </summary>
    public Func<string, string> Scrub { get; set; } = scrub ?? (s => s);

    public void Header(RunMetrics identity)
    {
        Line($"# {identity.Task} run {identity.Run}");
        Line();
        Line($"- mode: {identity.Mode}");
        Line($"- model: {identity.Model ?? "(unknown)"}{(identity.DryRun ? " (dry run: scripted model)" : "")}");
        if (identity.EndpointHost is not null) Line($"- endpoint host: {identity.EndpointHost}");
        if (identity.Commit is not null) Line($"- commit: {identity.Commit}");
        Line($"- lessons: {(identity.WithLessons ? "with" : "without")}");
    }

    public void UserTurn(int turn, string prompt)
    {
        FlushText();
        Line();
        Line($"## Turn {turn}");
        Line();
        Line("**User:**");
        Line();
        Line(Cut(prompt, MaxTextChars));
        Line();
    }

    public void Observe(AgentEvent e)
    {
        switch (e)
        {
            case TextDelta t: _text.Append(t.Text); break;
            case HistoryPruned p: FlushText(); Line($"- {p.Results} old tool result(s) trimmed ({p.Characters} characters)"); break;
            case ToolCallStarted s:
                FlushText();
                Line($"- tool call `{s.ToolName}` {Arguments(s.Arguments)}");
                break;
            case ToolCallCompleted c:
                FlushText();
                var kind = MetricsCollector.IsFailure(c) ? "FAILED" : MetricsCollector.IsRejection(c) ? "not run" : "ok";
                Line($"  - result of `{c.ToolName}` ({kind}): {Cut(OneLine(c.Result ?? ""), MaxResultChars)}");
                break;
            case ApprovalRequested a:
                FlushText();
                Line($"- approval requested for `{a.Request.ToolName}` {Arguments(a.Request.Arguments)}");
                break;
            case ApprovalResolved r:
                Line($"  - approval for `{r.ToolName}`: {(r.Decision == ApprovalDecision.Reject ? "REJECTED" : "approved")}");
                break;
            case VerificationRequested v:
                FlushText();
                Line($"- the runner asked for verification after edits by: {string.Join(", ", v.ChangedBy)}");
                break;
            case ModeChanged m:
                FlushText();
                Line($"- mode changed to {m.Mode}");
                break;
            case LessonsRecalled l:
                Line($"- lessons recalled: {string.Join("; ", l.Titles)}");
                break;
            case TurnError err:
                FlushText();
                Line($"- TURN ERROR: {err.Error.Message}");
                break;
            case TurnCompleted t:
                FlushText();
                Line();
                Line(string.Format(CultureInfo.InvariantCulture, "_Turn usage: {0} input tokens ({1} cached), {2} output tokens, {3} model call(s){4}._",
                    t.InputTokens ?? 0, t.CachedInputTokens ?? 0, t.OutputTokens ?? 0, t.ModelCalls, t.Cancelled ? ", CANCELLED" : ""));
                break;
        }
    }

    public void Checks(IReadOnlyList<CheckResult> checks)
    {
        FlushText();
        if (checks.Count == 0) return;
        Line();
        Line("Success commands:");
        foreach (var c in checks) Line($"- `{c.Command}` exit {c.ExitCode}");
    }

    public void Outcome(RunMetrics result)
    {
        FlushText();
        Line();
        Line("## Outcome");
        Line();
        Line($"- result: {(result.Success ? "PASS" : "FAIL")}");
        if (result.Error is not null) Line($"- error: {result.Error}");
        foreach (var v in result.Violations) Line($"- violated {v.Constraint}: {v.Detail}");
        Line(string.Format(CultureInfo.InvariantCulture, "- turns {0}, tool calls {1} ({2} failed), rejected approvals {3}, tokens in/cached/out {4}/{5}/{6}, {7:0.0} s",
            result.Turns, result.ToolCalls, result.FailedToolCalls, result.RejectedApprovals, result.InputTokens, result.CachedInputTokens, result.OutputTokens, result.WallSeconds));
    }

    public override string ToString()
    {
        FlushText();
        return Scrub(_sb.ToString());
    }

    private void FlushText()
    {
        if (_text.Length == 0) return;
        var text = _text.ToString().Trim();
        _text.Clear();
        if (text.Length == 0) return;
        Line();
        Line("**Assistant:**");
        Line();
        Line(Cut(text, MaxTextChars));
        Line();
    }

    private void Line(string text = "")
    {
        if (_full) return;
        text = Scrub(text);
        if (_sb.Length + text.Length > maxChars)
        {
            _full = true;
            _sb.AppendLine().AppendLine(TruncatedNotice);
            return;
        }
        _sb.AppendLine(text);
    }

    private string Arguments(IReadOnlyDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return "{}";
        string json;
        try { json = JsonSerializer.Serialize(arguments); }
        catch (NotSupportedException) { json = "{" + string.Join(", ", arguments.Select(a => a.Key + ": " + a.Value)) + "}"; }
        return Cut(OneLine(json), MaxArgumentChars);
    }

    private string Cut(string s, int max) => Bounded(Scrub(s), max);

    private static string OneLine(string s) => s.ReplaceLineEndings("\\n");

    /// <summary>Keeps the head and the tail: an error or a test summary is usually at the end of a long result.</summary>
    internal static string Bounded(string s, int max)
    {
        if (s.Length <= max) return s;
        var head = max * 2 / 3;
        var tail = max - head;
        return $"{s[..head]} ...[{s.Length - max} chars omitted]... {s[^tail..]}";
    }
}

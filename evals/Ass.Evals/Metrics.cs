using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ass.Agent.Runtime;

namespace Ass.Evals;

public sealed record CheckResult(string Command, int ExitCode);

/// <summary>
/// Calls of one tool in one run. <see cref="Calls"/> is every call the model made; it ends as exactly one of succeeded, failed
/// (exception or an <c>ERROR</c> result) or rejected (the approval was refused or plan mode blocked it), unless the turn was cut short.
/// "Succeeded" is about the call, not about what it found: <c>run_shell</c> with a non-zero exit code, a build with errors or a test run
/// with failing tests all returned their result and count as succeeded.
/// </summary>
public sealed record ToolStat(int Calls, int Succeeded, int Failures, int Rejected)
{
    /// <summary>Calls that actually ran (succeeded or failed); a rejected or blocked call never executed.</summary>
    [JsonIgnore] public int Executed => Succeeded + Failures;
}

/// <summary>Result of one run of one task.</summary>
public sealed record RunMetrics
{
    public string Task { get; init; } = "";
    public int Run { get; init; }
    public string Mode { get; init; } = "execute";
    public bool WithLessons { get; init; }
    /// <summary>The model the agent actually used: resolved from the settings when <c>--model</c> was not passed.</summary>
    public string? Model { get; init; }
    /// <summary>Host name of the endpoint only; never the path, headers or key.</summary>
    public string? EndpointHost { get; init; }
    /// <summary>Short commit of the repository under test (with "+dirty" for uncommitted changes), when it could be read.</summary>
    public string? Commit { get; init; }
    /// <summary>True when a scripted model replaced the endpoint: the numbers say nothing about a real model.</summary>
    public bool DryRun { get; init; }
    public bool Success { get; init; }
    public int Turns { get; init; }
    public int ToolCalls { get; init; }
    public int FailedToolCalls { get; init; }
    public int RejectedApprovals { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    /// <summary>Part of <see cref="InputTokens"/> the endpoint reported as read from its prompt cache (0 = not cached or not reported).</summary>
    public long CachedInputTokens { get; init; }
    /// <summary>Old tool results the agent left out to stay inside the context window.</summary>
    public int TrimmedResults { get; init; }
    public double WallSeconds { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<CheckResult> Checks { get; init; } = [];
    /// <summary>Constraints of the task that did not hold (empty = all held or none declared).</summary>
    public IReadOnlyList<ConstraintViolation> Violations { get; init; } = [];
    /// <summary>Per tool name, sorted by name.</summary>
    public IReadOnlyDictionary<string, ToolStat> Tools { get; init; } = new SortedDictionary<string, ToolStat>(StringComparer.Ordinal);
    /// <summary>File name of the transcript, relative to the directory of the results file.</summary>
    public string? Transcript { get; init; }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false,
        // A local results file, never HTML: keep "+", quotes in regexes and non-ASCII paths readable instead of \uXXXX.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    public string ToJsonLine() => JsonSerializer.Serialize(this, Options);

    /// <summary>Reads a results file; lines written by an older harness lack the newer fields and get their defaults.</summary>
    public static IReadOnlyList<RunMetrics> ReadJsonLines(string path)
    {
        var runs = new List<RunMetrics>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { if (JsonSerializer.Deserialize<RunMetrics>(line, ReadOptions) is { Task.Length: > 0 } m) runs.Add(m); }
            catch (JsonException) { /* a damaged line (interrupted run) must not make the rest unusable */ }
        }
        return runs;
    }
}

/// <summary>Folds the event stream of one or more turns into counters.</summary>
public sealed class MetricsCollector
{
    private sealed class Counter { public int Calls, Succeeded, Failures, Rejected; }

    private readonly SortedDictionary<string, Counter> _tools = new(StringComparer.Ordinal);
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Counter> _succeededCalls = new(StringComparer.Ordinal);
    private readonly StringBuilder _turnText = new();
    private readonly StringBuilder _tailText = new();

    public int Turns { get; private set; }
    public int ToolCalls { get; private set; }
    public int FailedToolCalls { get; private set; }
    public int RejectedApprovals { get; private set; }
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public long CachedInputTokens { get; private set; }
    public int TrimmedResults { get; private set; }
    public string? Error { get; private set; }

    public IReadOnlyDictionary<string, ToolStat> Tools
    {
        get
        {
            var map = new SortedDictionary<string, ToolStat>(StringComparer.Ordinal);
            foreach (var (name, c) in _tools) map[name] = new ToolStat(c.Calls, c.Succeeded, c.Failures, c.Rejected);
            return map;
        }
    }

    /// <summary>
    /// The final assistant text of the turn in progress (after <see cref="BeginTurn"/>): what the model wrote after its last tool call.
    /// When it ended on a tool call without a closing message, everything it wrote in the turn is used instead.
    /// </summary>
    public string FinalResponse
    {
        get
        {
            var tail = _tailText.ToString().Trim();
            return tail.Length > 0 ? tail : _turnText.ToString().Trim();
        }
    }

    /// <summary>Call before each user turn: the final response is that of the last turn only.</summary>
    public void BeginTurn() { _turnText.Clear(); _tailText.Clear(); }

    /// <summary>A result the product treats as a failed call: thrown, or the "ERROR [code]: ..." text tools return instead of throwing.</summary>
    public static bool IsFailure(ToolCallCompleted c) => c.IsError || (c.Result ?? "").StartsWith("ERROR", StringComparison.Ordinal);

    /// <summary>
    /// A call that never ran: the user (here: the harness) refused the approval, or plan mode blocked it without asking. The agent
    /// framework reports both as a normal result that starts with its own rejection marker, followed by the reason the runner gave
    /// ("Rejected by the user." / "Blocked: ..."); the bare reasons are accepted too in case the marker's wording changes.
    /// </summary>
    public static bool IsRejection(ToolCallCompleted c) =>
        !c.IsError && c.Result is { } r && RejectionPrefixes.Any(p => r.StartsWith(p, StringComparison.Ordinal));

    private static readonly string[] RejectionPrefixes = ["Tool call invocation rejected", "Rejected by the user.", "Blocked:"];

    public void Observe(AgentEvent e)
    {
        switch (e)
        {
            case TextDelta t: _turnText.Append(t.Text); _tailText.Append(t.Text); break;
            case ToolCallStarted s:
                _tailText.Clear();
                if (_started.Add(s.CallId)) { ToolCalls++; Tool(s.ToolName).Calls++; }
                break;
            case ToolCallCompleted c:
                _tailText.Clear();
                var tool = Tool(c.ToolName);
                if (_started.Add(c.CallId)) { ToolCalls++; tool.Calls++; } // a result without a start event is still a call the model made
                if (IsFailure(c)) { FailedToolCalls++; tool.Failures++; }
                else if (IsRejection(c)) tool.Rejected++;
                else { tool.Succeeded++; _succeededCalls[c.CallId] = tool; }
                break;
            case ApprovalResolved { Decision: ApprovalDecision.Reject } r:
                RejectedApprovals++;
                // mode_set is gated AFTER its call returned: the runner asks (with the call id as the request id) and, on a refusal,
                // reverts the mode. The call was counted as succeeded a moment ago; it did not take effect, so it is a rejected one.
                if (_succeededCalls.Remove(r.RequestId, out var undone)) { undone.Succeeded--; undone.Rejected++; }
                break;
            case TurnCompleted t:
                Turns++;
                InputTokens += t.InputTokens ?? 0;
                OutputTokens += t.OutputTokens ?? 0;
                CachedInputTokens += t.CachedInputTokens ?? 0;
                break;
            // The model answered, was sent back to verify and answered again: keep the two answers apart.
            case VerificationRequested when _tailText.Length > 0: _turnText.Append('\n'); _tailText.Append('\n'); break;
            case HistoryPruned p: TrimmedResults += p.Results; break;
            case TurnError err: Error = err.Error.Message; break;
        }
    }

    private Counter Tool(string name) => _tools.TryGetValue(name, out var c) ? c : _tools[name] = new Counter();
}

/// <summary>Median and range of one number over the runs of a task: with a handful of runs an average hides the one run that went wrong.</summary>
public sealed record Spread(double Median, double Min, double Max)
{
    public static readonly Spread Empty = new(0, 0, 0);

    public static Spread Of(IEnumerable<double> values)
    {
        var v = values.Order().ToList();
        if (v.Count == 0) return Empty;
        var mid = v.Count / 2;
        return new Spread(v.Count % 2 == 1 ? v[mid] : (v[mid - 1] + v[mid]) / 2, v[0], v[^1]);
    }

    public string Render(string format) =>
        Min == Max ? Median.ToString(format, CultureInfo.InvariantCulture)
                   : string.Format(CultureInfo.InvariantCulture, "{0} ({1}–{2})", Median.ToString(format, CultureInfo.InvariantCulture), Min.ToString(format, CultureInfo.InvariantCulture), Max.ToString(format, CultureInfo.InvariantCulture));
}

public sealed record TaskSummary(string Task, int Runs, int Successes, double AvgTurns, double AvgToolCalls, double AvgFailedToolCalls,
    double AvgRejectedApprovals, double AvgInputTokens, double AvgOutputTokens, double AvgWallSeconds, double AvgCachedInputTokens = 0)
{
    public double SuccessRate => Runs == 0 ? 0 : (double)Successes / Runs;
    public Spread InputTokens { get; init; } = Spread.Empty;
    public Spread OutputTokens { get; init; } = Spread.Empty;
    public Spread CachedInputTokens { get; init; } = Spread.Empty;
    public Spread ToolCalls { get; init; } = Spread.Empty;
    public Spread WallSeconds { get; init; } = Spread.Empty;
    /// <summary>Calls and failures per tool, summed over the runs; most used first.</summary>
    public IReadOnlyList<KeyValuePair<string, ToolStat>> Tools { get; init; } = [];
}

/// <summary>What the summary says about the run as a whole.</summary>
public sealed record SummaryHeader(string Title, DateTimeOffset When, bool WithLessons)
{
    public string? Model { get; init; }
    public string? EndpointHost { get; init; }
    public string? Commit { get; init; }
    public bool DryRun { get; init; }
    public int Parallel { get; init; } = 1;
}

/// <summary>Change of one task against a baseline results file. Deltas are current minus baseline, of the per-run averages.</summary>
public sealed record BaselineDelta(string Task, TaskSummary? Baseline, TaskSummary Current)
{
    /// <summary>Only a lower success rate is a regression: tokens and time move with the endpoint's load and the model's mood.</summary>
    public bool Regression => Baseline is not null && Current.SuccessRate < Baseline.SuccessRate - 1e-9;
    public bool Improvement => Baseline is not null && Current.SuccessRate > Baseline.SuccessRate + 1e-9;
}

public static class Summary
{
    public const int MaxListedTools = 6;

    public static IReadOnlyList<TaskSummary> Aggregate(IEnumerable<RunMetrics> runs) =>
        runs.GroupBy(r => r.Task).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => Of(g.Key, g.ToList())).ToList();

    public static TaskSummary Total(IReadOnlyList<RunMetrics> runs) => Of("TOTAL", runs);

    private static TaskSummary Of(string name, IReadOnlyList<RunMetrics> r)
    {
        double Avg(Func<RunMetrics, double> f) => r.Count == 0 ? 0 : r.Average(f);
        var tools = r.SelectMany(x => x.Tools).GroupBy(t => t.Key, StringComparer.Ordinal)
            .Select(g => KeyValuePair.Create(g.Key, new ToolStat(g.Sum(t => t.Value.Calls), g.Sum(t => t.Value.Succeeded), g.Sum(t => t.Value.Failures), g.Sum(t => t.Value.Rejected))))
            .OrderByDescending(t => t.Value.Calls).ThenBy(t => t.Key, StringComparer.Ordinal).ToList();
        return new TaskSummary(name, r.Count, r.Count(x => x.Success), Avg(x => x.Turns), Avg(x => x.ToolCalls), Avg(x => x.FailedToolCalls),
            Avg(x => x.RejectedApprovals), Avg(x => x.InputTokens), Avg(x => x.OutputTokens), Avg(x => x.WallSeconds), Avg(x => x.CachedInputTokens))
        {
            InputTokens = Spread.Of(r.Select(x => (double)x.InputTokens)),
            OutputTokens = Spread.Of(r.Select(x => (double)x.OutputTokens)),
            CachedInputTokens = Spread.Of(r.Select(x => (double)x.CachedInputTokens)),
            ToolCalls = Spread.Of(r.Select(x => (double)x.ToolCalls)),
            WallSeconds = Spread.Of(r.Select(x => x.WallSeconds)),
            Tools = tools,
        };
    }

    /// <summary>Per task of <paramref name="current"/> (sorted by name), compared with the same task in <paramref name="baseline"/>; a task the baseline lacks has no baseline.</summary>
    public static IReadOnlyList<BaselineDelta> Compare(IEnumerable<RunMetrics> baseline, IEnumerable<RunMetrics> current)
    {
        var old = Aggregate(baseline).ToDictionary(s => s.Task, StringComparer.Ordinal);
        return Aggregate(current).Select(s => new BaselineDelta(s.Task, old.GetValueOrDefault(s.Task), s)).ToList();
    }

    public static string RenderMarkdown(IReadOnlyList<RunMetrics> runs, string title, string? model, bool withLessons, DateTimeOffset when) =>
        RenderMarkdown(runs, new SummaryHeader(title, when, withLessons) { Model = model });

    public static string RenderMarkdown(IReadOnlyList<RunMetrics> runs, SummaryHeader header)
    {
        var f = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"# {header.Title}").AppendLine();
        sb.AppendLine($"- date: {header.When.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine($"- model: {header.Model ?? "(from settings)"}{(header.DryRun ? " (dry run: scripted model, no endpoint was called)" : "")}");
        if (header.EndpointHost is not null) sb.AppendLine($"- endpoint host: {header.EndpointHost}");
        if (header.Commit is not null) sb.AppendLine($"- commit: {header.Commit}");
        sb.AppendLine($"- lessons: {(header.WithLessons ? "with" : "without")}");
        if (header.Parallel > 1) sb.AppendLine($"- parallel: {header.Parallel}");
        sb.AppendLine($"- runs: {runs.Count}").AppendLine();

        var perTask = Aggregate(runs);
        sb.AppendLine("| Task | Runs | Success | Avg turns | Avg tool calls | Avg failed | Avg rejected | Avg in tokens | Avg cached in | Avg out tokens | Avg time (s) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var s in perTask.Append(Total(runs)))
            sb.AppendLine(string.Format(f, "| {0} | {1} | {2}/{1} ({3:0}%) | {4:0.0} | {5:0.0} | {6:0.0} | {7:0.0} | {8:0} | {11:0} | {9:0} | {10:0.0} |",
                s.Task, s.Runs, s.Successes, s.SuccessRate * 100, s.AvgTurns, s.AvgToolCalls, s.AvgFailedToolCalls, s.AvgRejectedApprovals, s.AvgInputTokens, s.AvgOutputTokens, s.AvgWallSeconds, s.AvgCachedInputTokens));

        // With one run per task the median is the value already shown; the table only earns its place once there is a spread to show.
        if (perTask.Any(s => s.Runs > 1))
        {
            sb.AppendLine().AppendLine("## Spread over repeats: median (min–max)").AppendLine();
            sb.AppendLine("| Task | Success | In tokens | Cached in | Out tokens | Tool calls | Time (s) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            foreach (var s in perTask)
                sb.AppendLine($"| {s.Task} | {s.Successes}/{s.Runs} | {s.InputTokens.Render("0")} | {s.CachedInputTokens.Render("0")} | {s.OutputTokens.Render("0")} | {s.ToolCalls.Render("0.#")} | {s.WallSeconds.Render("0.0")} |");
        }

        if (perTask.Any(s => s.Tools.Count > 0))
        {
            sb.AppendLine().AppendLine("## Tools used (calls summed over the runs of a task)").AppendLine();
            sb.AppendLine("| Task | Tools |");
            sb.AppendLine("|---|---|");
            foreach (var s in perTask) sb.AppendLine($"| {s.Task} | {RenderTools(s.Tools)} |");
        }

        var failed = runs.Where(r => !r.Success).ToList();
        if (failed.Count > 0)
        {
            sb.AppendLine().AppendLine("## Failed runs").AppendLine();
            foreach (var r in failed) sb.AppendLine($"- {r.Task} #{r.Run}: {Why(r)}{(r.Transcript is null ? "" : $" (transcript: {r.Transcript})")}");
        }
        return sb.ToString();
    }

    /// <summary>Why a run failed, in one line: the error, the failing commands and every violated constraint.</summary>
    public static string Why(RunMetrics r)
    {
        var parts = new List<string>();
        if (r.Error is not null) parts.Add(r.Error);
        parts.AddRange(r.Checks.Where(c => c.ExitCode != 0).Select(c => $"`{c.Command}` exit {c.ExitCode}"));
        parts.AddRange(r.Violations.Select(v => v.ToString()));
        return parts.Count > 0 ? string.Join("; ", parts) : "no checks ran";
    }

    private static string RenderTools(IReadOnlyList<KeyValuePair<string, ToolStat>> tools)
    {
        if (tools.Count == 0) return "(none)";
        var shown = tools.Take(MaxListedTools).Select(t =>
        {
            var notes = new List<string>();
            if (t.Value.Failures > 0) notes.Add($"{t.Value.Failures} failed");
            if (t.Value.Rejected > 0) notes.Add($"{t.Value.Rejected} rejected");
            return $"{t.Key} ×{t.Value.Calls}{(notes.Count > 0 ? $" ({string.Join(", ", notes)})" : "")}";
        });
        var rest = tools.Skip(MaxListedTools).Sum(t => t.Value.Calls);
        return string.Join(", ", shown) + (tools.Count > MaxListedTools ? $", +{tools.Count - MaxListedTools} more tools ×{rest}" : "");
    }

    /// <summary>The baseline section of the summary: one row per task, deltas as current minus baseline.</summary>
    public static string RenderBaseline(IReadOnlyList<BaselineDelta> deltas, string baselineName)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Against baseline `{baselineName}`").AppendLine();
        sb.AppendLine("Deltas are this run minus the baseline, of the per-run averages. Only a lower success rate is marked as a regression.").AppendLine();
        sb.AppendLine("| Task | Success (baseline → now) | Δ in tokens | Δ cached in | Δ out tokens | Δ tool calls | Δ time (s) | |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---|");
        foreach (var d in deltas)
        {
            var c = d.Current;
            if (d.Baseline is not { } b)
            {
                sb.AppendLine($"| {d.Task} | (new) → {c.Successes}/{c.Runs} | | | | | | new task |");
                continue;
            }
            sb.AppendLine($"| {d.Task} | {b.Successes}/{b.Runs} → {c.Successes}/{c.Runs} | {Signed(c.AvgInputTokens - b.AvgInputTokens, "0")} | {Signed(c.AvgCachedInputTokens - b.AvgCachedInputTokens, "0")} | " +
                          $"{Signed(c.AvgOutputTokens - b.AvgOutputTokens, "0")} | {Signed(c.AvgToolCalls - b.AvgToolCalls, "0.0")} | {Signed(c.AvgWallSeconds - b.AvgWallSeconds, "0.0")} | " +
                          $"{(d.Regression ? "REGRESSION" : d.Improvement ? "improved" : "")} |");
        }
        var regressions = deltas.Count(d => d.Regression);
        sb.AppendLine().AppendLine(regressions == 0 ? "No regressions." : $"Regressions: {regressions} ({string.Join(", ", deltas.Where(d => d.Regression).Select(d => d.Task))}).");
        return sb.ToString();
    }

    private static string Signed(double value, string format)
    {
        var text = Math.Abs(value).ToString(format, CultureInfo.InvariantCulture);
        if (double.Parse(text, CultureInfo.InvariantCulture) == 0) return "0";
        return (value < 0 ? "-" : "+") + text;
    }
}

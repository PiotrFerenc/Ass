using System.Text.Json;
using System.Text.Json.Serialization;
using Ass.Agent.Runtime;

namespace Ass.Evals;

public sealed record CheckResult(string Command, int ExitCode);

/// <summary>Result of one run of one task.</summary>
public sealed record RunMetrics
{
    public string Task { get; init; } = "";
    public int Run { get; init; }
    public string Mode { get; init; } = "execute";
    public bool WithLessons { get; init; }
    public string? Model { get; init; }
    public bool Success { get; init; }
    public int Turns { get; init; }
    public int ToolCalls { get; init; }
    public int FailedToolCalls { get; init; }
    public int RejectedApprovals { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    /// <summary>Part of <see cref="InputTokens"/> the endpoint reported as read from its prompt cache (0 = not cached or not reported).</summary>
    public long CachedInputTokens { get; init; }
    public double WallSeconds { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<CheckResult> Checks { get; init; } = [];

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };
    public string ToJsonLine() => JsonSerializer.Serialize(this, Options);
}

/// <summary>Folds the event stream of one or more turns into counters.</summary>
public sealed class MetricsCollector
{
    public int Turns { get; private set; }
    public int ToolCalls { get; private set; }
    public int FailedToolCalls { get; private set; }
    public int RejectedApprovals { get; private set; }
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public long CachedInputTokens { get; private set; }
    public string? Error { get; private set; }

    public void Observe(AgentEvent e)
    {
        switch (e)
        {
            case ToolCallStarted: ToolCalls++; break;
            case ToolCallCompleted { IsError: true }: FailedToolCalls++; break;
            case ApprovalResolved { Decision: ApprovalDecision.Reject }: RejectedApprovals++; break;
            case TurnCompleted t:
                Turns++;
                InputTokens += t.InputTokens ?? 0;
                OutputTokens += t.OutputTokens ?? 0;
                CachedInputTokens += t.CachedInputTokens ?? 0;
                break;
            case TurnError err: Error = err.Error.Message; break;
        }
    }
}

public sealed record TaskSummary(string Task, int Runs, int Successes, double AvgTurns, double AvgToolCalls, double AvgFailedToolCalls,
    double AvgRejectedApprovals, double AvgInputTokens, double AvgOutputTokens, double AvgWallSeconds, double AvgCachedInputTokens = 0)
{
    public double SuccessRate => Runs == 0 ? 0 : (double)Successes / Runs;
}

public static class Summary
{
    public static IReadOnlyList<TaskSummary> Aggregate(IEnumerable<RunMetrics> runs) =>
        runs.GroupBy(r => r.Task).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => Of(g.Key, g.ToList())).ToList();

    public static TaskSummary Total(IReadOnlyList<RunMetrics> runs) => Of("TOTAL", runs);

    private static TaskSummary Of(string name, IReadOnlyList<RunMetrics> r)
    {
        double Avg(Func<RunMetrics, double> f) => r.Count == 0 ? 0 : r.Average(f);
        return new TaskSummary(name, r.Count, r.Count(x => x.Success), Avg(x => x.Turns), Avg(x => x.ToolCalls), Avg(x => x.FailedToolCalls),
            Avg(x => x.RejectedApprovals), Avg(x => x.InputTokens), Avg(x => x.OutputTokens), Avg(x => x.WallSeconds), Avg(x => x.CachedInputTokens));
    }

    public static string RenderMarkdown(IReadOnlyList<RunMetrics> runs, string title, string? model, bool withLessons, DateTimeOffset when)
    {
        var f = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# {title}").AppendLine();
        sb.AppendLine($"- date: {when.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine($"- model: {model ?? "(from settings)"}");
        sb.AppendLine($"- lessons: {(withLessons ? "with" : "without")}");
        sb.AppendLine($"- runs: {runs.Count}").AppendLine();
        sb.AppendLine("| Task | Runs | Success | Avg turns | Avg tool calls | Avg failed | Avg rejected | Avg in tokens | Avg cached in | Avg out tokens | Avg time (s) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var s in Aggregate(runs).Append(Total(runs)))
            sb.AppendLine(string.Format(f, "| {0} | {1} | {2}/{1} ({3:0}%) | {4:0.0} | {5:0.0} | {6:0.0} | {7:0.0} | {8:0} | {11:0} | {9:0} | {10:0.0} |",
                s.Task, s.Runs, s.Successes, s.SuccessRate * 100, s.AvgTurns, s.AvgToolCalls, s.AvgFailedToolCalls, s.AvgRejectedApprovals, s.AvgInputTokens, s.AvgOutputTokens, s.AvgWallSeconds, s.AvgCachedInputTokens));
        var failed = runs.Where(r => !r.Success).ToList();
        if (failed.Count > 0)
        {
            sb.AppendLine().AppendLine("## Failed runs").AppendLine();
            foreach (var r in failed)
            {
                var bad = r.Checks.Where(c => c.ExitCode != 0).Select(c => $"`{c.Command}` exit {c.ExitCode}");
                var why = r.Error ?? (r.Checks.Count == 0 ? "no checks ran" : string.Join("; ", bad));
                sb.AppendLine($"- {r.Task} #{r.Run}: {why}");
            }
        }
        return sb.ToString();
    }
}

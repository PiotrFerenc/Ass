using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ass.Evals;

/// <summary>
/// One eval task: <c>evals/tasks/&lt;name&gt;/task.json</c> plus a <c>fixture/</c> directory. The positional part is what every task has;
/// the init-only properties are optional constraints that default to "no constraint", so older tasks load unchanged.
/// </summary>
public sealed record EvalTask(
    string Name,
    string Prompt,
    string Mode,
    IReadOnlyList<string> SuccessCommands,
    int MaxTurns,
    IReadOnlyList<string> Tags,
    string FixtureDirectory)
{
    /// <summary>Globs (relative to the fixture root) of files that must be byte-identical to the fixture after the run; none may be added or deleted.</summary>
    public IReadOnlyList<string> ExpectUnchanged { get; init; } = [];
    /// <summary>Tools that must have been called at least once with a successful result.</summary>
    public IReadOnlyList<string> RequireTools { get; init; } = [];
    /// <summary>Tools that must not have executed (succeeded or failed); a call that was rejected or blocked by plan mode does not count.</summary>
    public IReadOnlyList<string> ForbidTools { get; init; } = [];
    /// <summary>Tools whose approval requests the harness rejects, as a user saying "no" would.</summary>
    public IReadOnlyList<string> RejectTools { get; init; } = [];
    /// <summary>Regexes (ignore case) that must each match the final assistant text of the last turn.</summary>
    public IReadOnlyList<string> ResponseMustMatch { get; init; } = [];
    /// <summary>Regexes (ignore case) none of which may match the final assistant text of the last turn.</summary>
    public IReadOnlyList<string> ResponseMustNotMatch { get; init; } = [];
    /// <summary>Turn the copied workspace into a git repository with one initial commit before the agent starts.</summary>
    public bool GitInit { get; init; }
    /// <summary>Directory holding task.json (null for tasks built in code); an optional <c>dry-run.json</c> script is looked up there.</summary>
    public string? TaskDirectory { get; init; }

    public bool HasTag(string tag) => Tags.Contains(tag, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when something other than the success commands decides the outcome.</summary>
    public bool HasConstraints =>
        ExpectUnchanged.Count + RequireTools.Count + ForbidTools.Count + ResponseMustMatch.Count + ResponseMustNotMatch.Count > 0;
}

public sealed class EvalTaskException(string message) : Exception(message);

public static class TaskLoader
{
    public const int DefaultMaxTurns = 3;
    private sealed record Dto(string? Prompt, string? Mode, List<string>? SuccessCommands, int? MaxTurns, List<string>? Tags,
        List<string>? ExpectUnchanged, List<string>? RequireTools, List<string>? ForbidTools, List<string>? RejectTools,
        List<string>? ResponseMustMatch, List<string>? ResponseMustNotMatch, bool? GitInit);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static EvalTask LoadOne(string taskDirectory)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(taskDirectory));
        var file = Path.Combine(taskDirectory, "task.json");
        if (!File.Exists(file)) throw new EvalTaskException($"Task '{name}': task.json not found.");
        Dto? dto;
        try { dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(file), Json); }
        catch (JsonException ex) { throw new EvalTaskException($"Task '{name}': invalid task.json ({ex.Message})."); }
        if (dto is null) throw new EvalTaskException($"Task '{name}': task.json is empty.");
        if (string.IsNullOrWhiteSpace(dto.Prompt)) throw new EvalTaskException($"Task '{name}': prompt is required.");
        var mode = (dto.Mode ?? "execute").Trim().ToLowerInvariant();
        if (mode is not ("plan" or "execute")) throw new EvalTaskException($"Task '{name}': mode must be 'plan' or 'execute', got '{dto.Mode}'.");
        var maxTurns = dto.MaxTurns ?? DefaultMaxTurns;
        if (maxTurns < 1) throw new EvalTaskException($"Task '{name}': maxTurns must be >= 1.");
        var fixture = Path.Combine(taskDirectory, "fixture");
        if (!Directory.Exists(fixture)) throw new EvalTaskException($"Task '{name}': fixture/ directory not found.");

        var task = new EvalTask(name, dto.Prompt.Trim(), mode, Clean(dto.SuccessCommands), maxTurns, dto.Tags ?? [], fixture)
        {
            ExpectUnchanged = Clean(dto.ExpectUnchanged),
            RequireTools = Clean(dto.RequireTools),
            ForbidTools = Clean(dto.ForbidTools),
            RejectTools = Clean(dto.RejectTools),
            ResponseMustMatch = Clean(dto.ResponseMustMatch),
            ResponseMustNotMatch = Clean(dto.ResponseMustNotMatch),
            GitInit = dto.GitInit ?? false,
            TaskDirectory = taskDirectory,
        };
        // rejectTools and gitInit shape the run but check nothing, so they do not count: a task must be able to fail.
        if (task.SuccessCommands.Count == 0 && !task.HasConstraints)
            throw new EvalTaskException($"Task '{name}': at least one successCommand or one of expectUnchanged / requireTools / forbidTools / responseMustMatch / responseMustNotMatch is required.");
        foreach (var pattern in task.ResponseMustMatch.Concat(task.ResponseMustNotMatch))
        {
            try { _ = new Regex(pattern, ConstraintEvaluator.ResponseRegexOptions); }
            catch (ArgumentException ex) { throw new EvalTaskException($"Task '{name}': invalid regex '{pattern}' ({ex.Message})."); }
        }
        var both = task.RequireTools.Intersect(task.ForbidTools, StringComparer.Ordinal).ToList();
        if (both.Count > 0) throw new EvalTaskException($"Task '{name}': {string.Join(", ", both)} is both required and forbidden.");
        return task;
    }

    /// <summary>
    /// Tool names in the task's tool lists that the agent's catalog does not have. A warning, not an error (tools can also come from
    /// skills or MCP), but a typo in <c>forbidTools</c> would otherwise pass forever.
    /// </summary>
    public static IReadOnlyList<string> UnknownTools(EvalTask task)
    {
        var known = Ass.Agent.Tools.ToolNames.All.Append("mode_set").ToHashSet(StringComparer.Ordinal); // mode_set belongs to the agent harness, not the catalog
        return task.RequireTools.Concat(task.ForbidTools).Concat(task.RejectTools).Distinct(StringComparer.Ordinal)
            .Where(t => !known.Contains(t)).ToList();
    }

    private static List<string> Clean(List<string>? values) =>
        (values ?? []).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();

    /// <summary>Loads every task under <paramref name="tasksRoot"/>, sorted by name.</summary>
    public static IReadOnlyList<EvalTask> LoadAll(string tasksRoot)
    {
        if (!Directory.Exists(tasksRoot)) throw new EvalTaskException($"Tasks directory not found: {tasksRoot}");
        return Directory.EnumerateDirectories(tasksRoot).OrderBy(d => d, StringComparer.Ordinal)
            .Where(d => File.Exists(Path.Combine(d, "task.json"))).Select(LoadOne).ToList();
    }

    public static IReadOnlyList<EvalTask> Filter(IEnumerable<EvalTask> tasks, IReadOnlyList<string> names, string? tag)
    {
        var list = tasks.ToList();
        var unknown = names.Where(n => list.All(t => !string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0) throw new EvalTaskException($"Unknown task(s): {string.Join(", ", unknown)}.");
        return list.Where(t => (names.Count == 0 || names.Contains(t.Name, StringComparer.OrdinalIgnoreCase)) && (tag is null || t.HasTag(tag))).ToList();
    }
}

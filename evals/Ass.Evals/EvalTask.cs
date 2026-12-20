using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ass.Evals;

/// <summary>One eval task: <c>evals/tasks/&lt;name&gt;/task.json</c> plus a <c>fixture/</c> directory.</summary>
public sealed record EvalTask(
    string Name,
    string Prompt,
    string Mode,
    IReadOnlyList<string> SuccessCommands,
    int MaxTurns,
    IReadOnlyList<string> Tags,
    string FixtureDirectory)
{
    public bool HasTag(string tag) => Tags.Contains(tag, StringComparer.OrdinalIgnoreCase);
}

public sealed class EvalTaskException(string message) : Exception(message);

public static class TaskLoader
{
    public const int DefaultMaxTurns = 3;
    private sealed record Dto(string? Prompt, string? Mode, List<string>? SuccessCommands, int? MaxTurns, List<string>? Tags);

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
        var commands = (dto.SuccessCommands ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (commands.Count == 0) throw new EvalTaskException($"Task '{name}': at least one successCommand is required.");
        var maxTurns = dto.MaxTurns ?? DefaultMaxTurns;
        if (maxTurns < 1) throw new EvalTaskException($"Task '{name}': maxTurns must be >= 1.");
        var fixture = Path.Combine(taskDirectory, "fixture");
        if (!Directory.Exists(fixture)) throw new EvalTaskException($"Task '{name}': fixture/ directory not found.");
        return new EvalTask(name, dto.Prompt.Trim(), mode, commands, maxTurns, dto.Tags ?? [], fixture);
    }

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

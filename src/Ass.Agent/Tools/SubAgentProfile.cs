using Ass.Agent.Prompt;
using Ass.Domain.Common;

namespace Ass.Agent.Tools;

/// <summary>
/// What a sub-agent of one kind is and may do. The main agent chooses a profile by name and writes the task. It may also shape the sub-agent
/// (own role, fewer or other read-only tools, more or less effort, see <see cref="For"/>), but only within the permissions and limits fixed here. <paramref name="AllowedTools"/> is a structural allow-list, not a prompt rule: every entry must be read-only and must never
/// need approval (so every profile is also safe in plan mode), and <c>delegate</c> itself is never in it, so sub-agents cannot nest.
/// </summary>
/// <param name="MaxToolResultChars">Tool results inside the sub-agent are cut to this size (the main agent's limit is <see cref="ToolOutput.MaxChars"/>).</param>
internal sealed record SubAgentProfile(string Name, string Instructions, IReadOnlySet<string> AllowedTools, TimeSpan Timeout,
    int MaxIterations, int MaxOutputTokens, int MaxAnswerChars, int MaxToolResultChars)
{
    // "lessons_search" belongs to the lessons feature and is simply absent when that feature is not registered.
    private static readonly string[] ReadOnly =
    [
        ToolNames.ReadFile, ToolNames.ReadFiles, ToolNames.SearchCode, ToolNames.RepoMap, ToolNames.ListDirectory, ToolNames.Glob, ToolNames.Grep, ToolNames.FindSymbols, ToolNames.GoToDefinition, ToolNames.FindReferences,
        ToolNames.GetOutline, ToolNames.GetTypeHierarchy, ToolNames.KnowledgeSearch, ToolNames.KnowledgeRead, ToolNames.KnowledgeList,
        "lessons_search", ToolNames.GitStatus, ToolNames.GitDiff,
    ];

    /// <summary>Finds something out about the workspace.</summary>
    public static SubAgentProfile Research { get; } = new("research", SystemPromptBuilder.ResearchAgent, Set(ReadOnly),
        TimeSpan.FromSeconds(120), MaxIterations: 12, MaxOutputTokens: 1500, MaxAnswerChars: 1500, MaxToolResultChars: 6_000);

    /// <summary>Looks for defects in changes: needs more of a diff at once, more time, and room for several findings.</summary>
    public static SubAgentProfile Review { get; } = new("review", SystemPromptBuilder.ReviewAgent, Set([..ReadOnly, ToolNames.GetDiagnostics]),
        TimeSpan.FromSeconds(120), MaxIterations: 16, MaxOutputTokens: 2500, MaxAnswerChars: 3000, MaxToolResultChars: 12_000);

    public static IReadOnlyList<SubAgentProfile> All { get; } = [Research, Review];

    /// <summary>
    /// Changes files, in a worktree of its own only (see <see cref="EditAgents"/>). Deliberately not in <see cref="All"/>: no name given to
    /// delegate can lead to it. No shell, git, packages or further delegation.
    /// </summary>
    public static SubAgentProfile Edit { get; } = new("edit", "", Set(
        [..ReadOnly, ToolNames.GetDiagnostics, ToolNames.WriteFile, ToolNames.EditFile, ToolNames.EditFiles,
         ToolNames.CopyPaths, ToolNames.MovePaths, ToolNames.DeletePaths, ToolNames.CreateDirectory,
         ToolNames.PreviewRename, ToolNames.PreviewChangeSignature, ToolNames.PreviewOrganizeUsings, ToolNames.PreviewMoveFiles, ToolNames.ApplyRefactoring,
         ToolNames.PreviewEditMembers, ToolNames.ApplySyntaxEdit, ToolNames.PreviewEditProjectFiles, ToolNames.ApplyProjectEdit,
         ToolNames.BuildProject, ToolNames.RunTests]),
        TimeSpan.FromMinutes(10), MaxIterations: 40, MaxOutputTokens: 16_000, MaxAnswerChars: 3000, MaxToolResultChars: 12_000);

    /// <summary>Tools after which a loaded solution may be out of date; building restores packages.</summary>
    internal static IReadOnlySet<string> ChangesFiles { get; } = Set(Edit.AllowedTools.Where(ToolNames.AlwaysApproval.Contains).Concat([ToolNames.BuildProject, ToolNames.RunTests]));

    /// <summary>The profile of that name (no name: research), or null.</summary>
    public static SubAgentProfile? Find(string? name) =>
        name is null ? Research : All.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Every tool a sub-agent can be given, whatever its profile.</summary>
    internal static IReadOnlySet<string> Permitted { get; } = Set(All.SelectMany(p => p.AllowedTools));

    internal static IReadOnlyList<string> Efforts { get; } = ["short", "normal", "long"];

    /// <summary>
    /// The profile for one task: the named one, changed as the task asks. The role replaces the profile's instructions, not the rules every
    /// sub-agent has; tools must be among <see cref="Permitted"/> and present in this workspace (<paramref name="available"/>).
    /// </summary>
    public static Result<SubAgentProfile> For(SubAgentTask task, IEnumerable<string> available)
    {
        static Result<SubAgentProfile> Fail(string message) => Result<SubAgentProfile>.Fail(Error.Of("delegate.failed", message));

        if (Find(task.Profile) is not { } profile)
            return Fail($"unknown profile '{task.Profile}'; use one of: {string.Join(", ", All.Select(p => p.Name))}.");
        if (task.Instructions is { } role) profile = profile with { Instructions = SystemPromptBuilder.CustomAgent(role, profile.MaxAnswerChars) };
        if (task.Tools is { Count: > 0 } asked)
        {
            var usable = available.Where(Permitted.Contains).ToList();
            var refused = asked.Where(t => !usable.Contains(t, StringComparer.Ordinal)).ToList();
            if (refused.Count > 0) return Fail($"a sub-agent cannot have: {string.Join(", ", refused.Select(t => $"'{t}'"))}; use some of: {string.Join(", ", usable)}.");
            profile = profile with { AllowedTools = Set(asked) };
        }
        return profile.WithEffort(task.Effort);
    }

    /// <summary>Half or twice the time and iterations of the profile; no effort given: the profile as it is.</summary>
    public Result<SubAgentProfile> WithEffort(string? effort) => effort?.Trim().ToLowerInvariant() switch
    {
        null or "normal" => Result<SubAgentProfile>.Ok(this),
        "short" => Result<SubAgentProfile>.Ok(this with { Timeout = Timeout / 2, MaxIterations = MaxIterations / 2 }),
        "long" => Result<SubAgentProfile>.Ok(this with { Timeout = Timeout * 2, MaxIterations = MaxIterations * 2 }),
        _ => Result<SubAgentProfile>.Fail(Error.Of("delegate.failed", $"unknown effort '{effort}'; use one of: {string.Join(", ", Efforts)}.")),
    };

    private static HashSet<string> Set(IEnumerable<string> names) => new(names, StringComparer.Ordinal);
}

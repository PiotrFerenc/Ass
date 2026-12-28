using Ass.Agent.Prompt;

namespace Ass.Agent.Tools;

/// <summary>
/// What a sub-agent of one kind is and may do. The main agent chooses a profile by name and writes the task; permissions and limits are
/// fixed here. <paramref name="AllowedTools"/> is a structural allow-list, not a prompt rule: every entry must be read-only and must never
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

    /// <summary>The profile of that name (no name: research), or null.</summary>
    public static SubAgentProfile? Find(string? name) =>
        name is null ? Research : All.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> Set(IEnumerable<string> names) => new(names, StringComparer.Ordinal);
}

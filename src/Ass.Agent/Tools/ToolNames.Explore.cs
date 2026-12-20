namespace Ass.Agent.Tools;

/// <summary>Explore group: the read-only sub-agent tool. Part of <see cref="ToolNames"/>.</summary>
public static partial class ToolNames
{
    public const string Explore = "explore";

    public static IReadOnlyList<string> ExploreAll => [Explore];

    /// <summary>
    /// The ONLY tools the explore sub-agent may use (structural allow-list, not a prompt rule). Every entry is read-only and never needs
    /// approval; "lessons_search" belongs to the lessons feature and is simply absent when that feature is not registered.
    /// </summary>
    public static IReadOnlySet<string> ExploreAllowed { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        ReadFile, Glob, Grep, FindSymbols, GoToDefinition, FindReferences, GetOutline, GetTypeHierarchy,
        KnowledgeSearch, KnowledgeRead, KnowledgeList, "lessons_search", GitStatus, GitDiff,
    };
}

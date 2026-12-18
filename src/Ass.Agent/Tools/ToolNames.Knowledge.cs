namespace Ass.Agent.Tools;

/// <summary>Knowledge-base group: tool names. Part of <see cref="ToolNames"/>. All read-only, none needs approval.</summary>
public static partial class ToolNames
{
    public const string KnowledgeSearch = "knowledge_search", KnowledgeRead = "knowledge_read", KnowledgeList = "knowledge_list";

    public static IReadOnlyList<string> KnowledgeAll => [KnowledgeSearch, KnowledgeRead, KnowledgeList];
}

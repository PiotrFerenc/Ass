namespace Ass.Agent.Tools;

/// <summary>Lessons group: tool names. Part of <see cref="ToolNames"/>. Read-only, needs no approval (lessons are written only by the user's /learn).</summary>
public static partial class ToolNames
{
    public const string LessonsSearch = "lessons_search";

    public static IReadOnlyList<string> LessonsAll => [LessonsSearch];
}

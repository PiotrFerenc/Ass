namespace Ass.Agent.Tools;

/// <summary>Batch reading: tool names. Part of <see cref="ToolNames"/>. Read-only, needs no approval.</summary>
public static partial class ToolNames
{
    public const string ReadFiles = "read_files";

    public static IReadOnlyList<string> ReadingAll => [ReadFiles];
}

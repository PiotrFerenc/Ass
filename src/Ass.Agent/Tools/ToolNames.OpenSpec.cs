namespace Ass.Agent.Tools;

/// <summary>OpenSpec group: tool names. Part of <see cref="ToolNames"/>. Only archiving changes files, so only it needs approval.</summary>
public static partial class ToolNames
{
    public const string OpenSpecList = "openspec_list", OpenSpecValidate = "openspec_validate", OpenSpecArchive = "openspec_archive";

    public static IReadOnlyList<string> OpenSpecAll => [OpenSpecList, OpenSpecValidate, OpenSpecArchive];

    public static IReadOnlyList<string> OpenSpecApproval => [OpenSpecArchive];
}

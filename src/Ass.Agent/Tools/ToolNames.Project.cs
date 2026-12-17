namespace Ass.Agent.Tools;

/// <summary>Project group: project metadata, dependency graph and structured project-file edits.</summary>
public static partial class ToolNames
{
    public const string GetProjectInfo = "get_project_info", GetDependencyGraph = "get_dependency_graph",
        PreviewEditProjectFile = "preview_edit_project_file", ApplyProjectEdit = "apply_project_edit";

    public static IReadOnlyList<string> ProjectAll => [GetProjectInfo, GetDependencyGraph, PreviewEditProjectFile, ApplyProjectEdit];

    /// <summary>Project tools that always require user approval.</summary>
    public static IReadOnlyList<string> ProjectApproval => [ApplyProjectEdit];
}

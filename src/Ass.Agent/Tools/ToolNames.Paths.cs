namespace Ass.Agent.Tools;

/// <summary>Whole files and directories: tool names. Part of <see cref="ToolNames"/>. All but list_directory need approval.</summary>
public static partial class ToolNames
{
    public const string CopyPath = "copy_path", MovePath = "move_path", DeletePath = "delete_path",
        CreateDirectory = "create_directory", ListDirectory = "list_directory";

    public static IReadOnlyList<string> PathsAll => [CopyPath, MovePath, DeletePath, CreateDirectory, ListDirectory];
    public static IReadOnlyList<string> PathsApproval => [CopyPath, MovePath, DeletePath, CreateDirectory];
}

namespace Ass.Agent.Tools;

/// <summary>Background process group: tool names. Part of <see cref="ToolNames"/>. Only starting one needs approval; the others reach nothing but these processes.</summary>
public static partial class ToolNames
{
    public const string ShellStart = "shell_start", ShellOutput = "shell_output", ShellStop = "shell_stop";

    public static IReadOnlyList<string> BackgroundAll => [ShellStart, ShellOutput, ShellStop];
    public static IReadOnlyList<string> BackgroundApproval => [ShellStart];
}

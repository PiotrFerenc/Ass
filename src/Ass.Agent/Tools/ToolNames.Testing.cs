namespace Ass.Agent.Tools;

/// <summary>Testing group: tool names. Part of <see cref="ToolNames"/>.</summary>
public static partial class ToolNames
{
    public const string ListTests = "list_tests", RunAffectedTests = "run_affected_tests",
        PreviewFormatCode = "preview_format_code", ApplyFormatCode = "apply_format_code";

    // Properties (not fields) so the result does not depend on static initializer order across partial files.
    public static IReadOnlyList<string> TestingAll => [ListTests, RunAffectedTests, PreviewFormatCode, ApplyFormatCode];

    /// <summary>Testing tools that always require user approval.</summary>
    public static IReadOnlyList<string> TestingApproval => [ApplyFormatCode];
}

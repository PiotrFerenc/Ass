namespace Ass.Agent.Tools;

public static partial class ToolNames
{
    public const string PreviewImplementInterface = "preview_implement_interface", PreviewGenerateConstructor = "preview_generate_constructor",
        PreviewAddNullChecks = "preview_add_null_checks", PreviewConvertToPrimaryConstructor = "preview_convert_to_primary_constructor";

    /// <summary>Generator previews (applied with apply_refactoring).</summary>
    public static IReadOnlyList<string> GeneratorsAll =>
        [PreviewImplementInterface, PreviewGenerateConstructor, PreviewAddNullChecks, PreviewConvertToPrimaryConstructor];
    internal static IReadOnlyList<string> GeneratorsApproval => [];
}

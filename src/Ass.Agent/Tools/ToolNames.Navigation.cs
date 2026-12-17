namespace Ass.Agent.Tools;

public static partial class ToolNames
{
    public const string FindImplementations = "find_implementations", GetCallHierarchy = "get_call_hierarchy",
        GetSymbolInfo = "get_symbol_info", GetTypeMembers = "get_type_members";

    // Property (not a field) so that the initialization order across partial files does not matter.
    public static IReadOnlyList<string> NavigationAll => [FindImplementations, GetCallHierarchy, GetSymbolInfo, GetTypeMembers];
    internal static IReadOnlyList<string> NavigationApproval => [];
}

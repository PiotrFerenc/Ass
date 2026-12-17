namespace Ass.Agent.Tools;

/// <summary>NuGet tools (kept in a separate file to avoid merge conflicts).</summary>
public static partial class ToolNames
{
    public const string NuGetSearch = "nuget_search", NuGetListOutdated = "nuget_list_outdated", NuGetAdd = "nuget_add";

    // Properties (not static fields) so that initialisation order across partial files does not matter.
    public static IReadOnlyList<string> NuGetAll => [NuGetSearch, NuGetListOutdated, NuGetAdd];

    /// <summary>NuGet tools that need user approval.</summary>
    public static IReadOnlyList<string> NuGetApproval => [NuGetAdd];
}

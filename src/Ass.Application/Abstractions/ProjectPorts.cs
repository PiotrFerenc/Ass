using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

public sealed record PackageRefInfo(string Id, string? Version, bool CentrallyManaged);

/// <summary>Evaluated view of one project file (properties merged from Directory.Build.props files in the workspace).</summary>
public sealed record ProjectDescription(
    string Path, string Name, string Sdk, IReadOnlyList<string> TargetFrameworks, string? OutputType, string? LangVersion,
    string? Nullable, string? ImplicitUsings, bool IsTestProject, bool ManagePackagesCentrally,
    IReadOnlyList<string> ProjectReferences, IReadOnlyList<PackageRefInfo> PackageReferences, IReadOnlyList<string> Notes);

public sealed record GraphEdge(string From, string To);
public sealed record NamespaceUse(string FromProject, string FromNamespace, string ToProject, string ToNamespace);

/// <summary>Project-to-project graph. Layers/Violations are only filled when a layer order was supplied.</summary>
public sealed record DependencyGraph(
    IReadOnlyList<string> Projects, IReadOnlyList<GraphEdge> Edges, IReadOnlyList<IReadOnlyList<string>> Cycles,
    IReadOnlyList<string> LayerFindings, IReadOnlyList<NamespaceUse> NamespaceUses, IReadOnlyList<string> Notes);

/// <summary>One structured edit: set_property, add_package_reference, remove_package_reference, add_project_reference,
/// remove_project_reference, add_item, remove_item. Name = property/package id/item type; Value = property value/version/path/Include.</summary>
public sealed record ProjectEditOperation(string Op, string Name, string? Value = null, string? Include = null);

/// <summary>The same operations for one or more files.</summary>
public sealed record ProjectFileEdit(IReadOnlyList<string> Paths, IReadOnlyList<ProjectEditOperation> Operations);

public interface IProjectService
{
    /// <summary>Path: null (all projects in the workspace), a .sln/.slnx/.csproj file or a directory.</summary>
    Task<Result<IReadOnlyList<ProjectDescription>>> GetProjectInfoAsync(string? path, CancellationToken ct);
    Task<Result<DependencyGraph>> GetDependencyGraphAsync(string? path, IReadOnlyList<string>? layers, bool includeNamespaces, CancellationToken ct);
    /// <summary>One preview for all files. Edits of the same file apply in order; nothing is previewed when one does not apply.</summary>
    Task<Result<RefactoringPreview>> PreviewEditAsync(IReadOnlyList<ProjectFileEdit> edits, CancellationToken ct);
    Task<Result<AppliedRefactoring>> ApplyEditAsync(string previewId, CancellationToken ct);

    /// <summary>Drops every pending edit preview (a new or resumed conversation must not apply previews of another one).</summary>
    void ClearPreviews() { }
}

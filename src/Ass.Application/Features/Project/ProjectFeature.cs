using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Project;

/// <summary>Read-only: TargetFramework(s), references, packages and flags of the projects under Path (null = whole workspace).</summary>
public sealed record GetProjectInfoQuery(string? Path = null) : IRequest<Result<IReadOnlyList<ProjectDescription>>>, IValidatableRequest
{
    public Error? Validate() => Guard.NoNul(Path, nameof(Path));
}

/// <summary>Read-only: project reference graph with cycles, optional layer-rule findings and namespace-level uses.</summary>
public sealed record GetDependencyGraphQuery(string? Path = null, string? Layers = null, bool IncludeNamespaces = false)
    : IRequest<Result<DependencyGraph>>, IValidatableRequest
{
    public IReadOnlyList<string> LayerList => string.IsNullOrWhiteSpace(Layers)
        ? [] : Layers.Split([',', '>'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public Error? Validate() => Guard.First(Guard.NoNul(Path, nameof(Path)), Guard.NoNul(Layers, nameof(Layers)));
}

public sealed record PreviewEditProjectFilesQuery(IReadOnlyList<ProjectFileEdit> Edits)
    : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public static readonly IReadOnlySet<string> Ops = new HashSet<string>(StringComparer.Ordinal)
    {
        "set_property", "add_package_reference", "remove_package_reference", "add_project_reference", "remove_project_reference", "add_item", "remove_item",
    };

    private const int MaxFiles = 100;

    public Error? Validate()
    {
        if (Guard.List(Edits, "edits", MaxFiles) is { } invalid) return invalid;
        for (var i = 0; i < Edits.Count; i++)
            if (Validate(Edits[i]) is { } error) return Edits.Count == 1 ? error : Error.Of(error.Code, $"Edit {i + 1}: {error.Message}");
        return Edits.Sum(e => e.Paths.Count) > MaxFiles ? Error.Of(Guard.InvalidCode, $"At most {MaxFiles} files per call.") : null;
    }

    private static Error? Validate(ProjectFileEdit? edit)
    {
        if (edit is null) return Error.Of(Guard.InvalidCode, "The entry is empty.");
        if ((Guard.List(edit.Paths, "paths", MaxFiles) ?? Guard.First([.. edit.Paths.Select(p => Guard.Path(p, "paths"))])) is { } e) return e;
        if (edit.Operations is null || edit.Operations.Count == 0) return Error.Of(Guard.InvalidCode, "'operations' must contain at least one operation.");
        if (edit.Operations.Count > 50) return Error.Of(Guard.InvalidCode, "At most 50 operations per entry.");
        foreach (var o in edit.Operations)
        {
            if (o is null || string.IsNullOrWhiteSpace(o.Op) || !Ops.Contains(o.Op))
                return Error.Of(Guard.InvalidCode, $"Unknown operation '{o?.Op}'. Allowed: {string.Join(", ", Ops.Order())}.");
            if (Guard.NotBlank(o.Name, "name") is { } n) return n;
            if (Guard.First(Guard.NoNul(o.Name, "name"), Guard.NoNul(o.Value, "value"), Guard.NoNul(o.Include, "include")) is { } nul) return nul;
            var needsValue = o.Op is "set_property" or "add_project_reference" or "remove_project_reference";
            if (needsValue && string.IsNullOrWhiteSpace(o.Value)) return Error.Of(Guard.InvalidCode, $"Operation '{o.Op}' requires 'value'.");
            if (o.Op is "add_item" or "remove_item" && string.IsNullOrWhiteSpace(o.Value) && string.IsNullOrWhiteSpace(o.Include))
                return Error.Of(Guard.InvalidCode, $"Operation '{o.Op}' requires 'value' (the Include).");
        }
        return null;
    }
}

public sealed record ApplyProjectEditCommand(string PreviewId) : IRequest<Result<AppliedRefactoring>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(PreviewId, nameof(PreviewId)), Guard.NoNul(PreviewId, nameof(PreviewId)));
}

internal sealed class GetProjectInfoHandler(IProjectService svc) : IRequestHandler<GetProjectInfoQuery, Result<IReadOnlyList<ProjectDescription>>>
{
    public async ValueTask<Result<IReadOnlyList<ProjectDescription>>> Handle(GetProjectInfoQuery r, CancellationToken ct) =>
        await svc.GetProjectInfoAsync(r.Path, ct);
}

internal sealed class GetDependencyGraphHandler(IProjectService svc) : IRequestHandler<GetDependencyGraphQuery, Result<DependencyGraph>>
{
    public async ValueTask<Result<DependencyGraph>> Handle(GetDependencyGraphQuery r, CancellationToken ct) =>
        await svc.GetDependencyGraphAsync(r.Path, r.LayerList, r.IncludeNamespaces, ct);
}

internal sealed class PreviewEditProjectFilesHandler(IProjectService svc) : IRequestHandler<PreviewEditProjectFilesQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewEditProjectFilesQuery r, CancellationToken ct) =>
        await svc.PreviewEditAsync(r.Edits, ct);
}

internal sealed class ApplyProjectEditHandler(IProjectService svc) : IRequestHandler<ApplyProjectEditCommand, Result<AppliedRefactoring>>
{
    public async ValueTask<Result<AppliedRefactoring>> Handle(ApplyProjectEditCommand r, CancellationToken ct) => await svc.ApplyEditAsync(r.PreviewId, ct);
}

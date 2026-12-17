using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

internal sealed class FakeProjectService : IProjectService
{
    public Error? Fail { get; set; }
    public string? LastGraphPath { get; private set; }
    public IReadOnlyList<string>? LastLayers { get; private set; }

    public Task<Result<IReadOnlyList<ProjectDescription>>> GetProjectInfoAsync(string? path, CancellationToken ct) =>
        Task.FromResult(Fail is null
            ? Result<IReadOnlyList<ProjectDescription>>.Ok([new ProjectDescription("src/A/A.csproj", "A", "Microsoft.NET.Sdk", ["net10.0"], "Exe", "latest", "enable", "enable", false, false, [], [new PackageRefInfo("X", "1.0", false)], [])])
            : Result<IReadOnlyList<ProjectDescription>>.Fail(Fail));

    public Task<Result<DependencyGraph>> GetDependencyGraphAsync(string? path, IReadOnlyList<string>? layers, bool includeNamespaces, CancellationToken ct)
    {
        LastGraphPath = path; LastLayers = layers;
        return Task.FromResult(Fail is null ? Result<DependencyGraph>.Ok(new DependencyGraph(["A", "B"], [new GraphEdge("A", "B")], [], [], [], [])) : Result<DependencyGraph>.Fail(Fail));
    }

    public Task<Result<RefactoringPreview>> PreviewEditAsync(string path, IReadOnlyList<ProjectEditOperation> operations, CancellationToken ct) =>
        Task.FromResult(Fail is null ? Result<RefactoringPreview>.Ok(new RefactoringPreview("pe-1", "edit", [new FileDiff(path, "PROJECT-DIFF", 1, 0)])) : Result<RefactoringPreview>.Fail(Fail));

    public Task<Result<AppliedRefactoring>> ApplyEditAsync(string previewId, CancellationToken ct) =>
        Task.FromResult(Fail is null ? Result<AppliedRefactoring>.Ok(new AppliedRefactoring(previewId, ["a.csproj"])) : Result<AppliedRefactoring>.Fail(Fail));
}

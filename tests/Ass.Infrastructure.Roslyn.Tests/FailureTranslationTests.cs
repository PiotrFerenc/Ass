using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Diagnostics;
using Ass.Infrastructure.Roslyn.Navigation;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// Every Roslyn-backed port answers with a Result: a workspace that cannot be loaded keeps its error code, anything
/// unexpected becomes roslyn.internal, and only cancellation is allowed out as an exception.
/// </summary>
public sealed class FailureTranslationTests
{
    private static readonly TestRoot Root = new(InMemorySolution.Root);
    private static readonly SymbolRef ByName = new(null, null, null, "Lib.Thing");
    private static readonly SymbolRef Method = new(null, null, null, "Lib.Thing.Run");

    /// <summary>Every operation that goes to the workspace, reduced to the error it ends with (null on success).</summary>
    private static Dictionary<string, Func<CancellationToken, Task<Error?>>> Operations(IWorkspaceService ws)
    {
        var nav = new RoslynCodeNavigation(ws, Root, NullLogger<RoslynCodeNavigation>.Instance);
        var diag = new RoslynDiagnosticsService(ws, Root, NullLogger<RoslynDiagnosticsService>.Instance);
        var map = new RoslynRepoMap(ws, Root, NullLogger<RoslynRepoMap>.Instance);
        return new()
        {
            ["find_symbols"] = async ct => (await nav.FindSymbolsAsync("Thing", ct)).Error,
            ["go_to_definition"] = async ct => (await nav.GoToDefinitionAsync(ByName, ct)).Error,
            ["find_references"] = async ct => (await nav.FindReferencesAsync(ByName, null, ct)).Error,
            ["type_hierarchy"] = async ct => (await nav.GetTypeHierarchyAsync(ByName, ct)).Error,
            ["find_implementations"] = async ct => (await nav.FindImplementationsAsync(ByName, ct)).Error,
            ["call_hierarchy"] = async ct => (await nav.GetCallHierarchyAsync(Method, 1, true, ct)).Error,
            ["symbol_details"] = async ct => (await nav.GetSymbolDetailsAsync(ByName, ct)).Error,
            ["type_members"] = async ct => (await nav.GetTypeMembersAsync("Lib.Thing", false, false, ct)).Error,
            ["diagnostics"] = async ct => (await diag.GetDiagnosticsAsync(null, ct)).Error,
            ["repo_map"] = async ct => (await map.GetAsync(ct)).Error,
        };
    }

    public static TheoryData<string> OperationNames => [.. Operations(new StubWorkspace(new InvalidOperationException())).Keys];

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task WorkspaceThatCannotBeLoaded_GivesItsOwnError(string operation)
    {
        var failure = Error.Of("workspace.no_solution", "No .sln/.slnx file found under the workspace root.");
        var error = await Operations(new StubWorkspace(new WorkspaceLoadException(failure)))[operation](default);
        Assert.Equal(failure, error);
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task UnexpectedFailure_BecomesAnInternalError_NotAnException(string operation)
    {
        var error = await Operations(new StubWorkspace(new InvalidOperationException("boom")))[operation](default);
        Assert.Equal(Error.Of("roslyn.internal", "boom"), error);
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task Cancellation_IsThrown(string operation)
    {
        var solution = InMemorySolution.Create(new InMemoryProject("Lib", "/mem/Lib/Lib.csproj", ("/mem/Lib/Thing.cs", "namespace Lib; public class Thing { }")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Operations(new StubWorkspace(solution))[operation](cts.Token));
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task SameOperations_SucceedOnAWorkspaceThatLoads(string operation)
    {
        // The three tests above would also pass if an operation failed for a reason of its own; this one rules that out.
        var solution = InMemorySolution.Create(new InMemoryProject("Lib", "/mem/Lib/Lib.csproj",
            ("/mem/Lib/Thing.cs", "namespace Lib; public class Thing { public virtual void Run() { } }")));
        var ws = new StubWorkspace(solution);
        var error = await Operations(ws)[operation](default);
        Assert.Null(error);
        Assert.Equal(1, ws.Acquired);
    }

    [Fact]
    public void RenameNotification_OfAWorkspaceThatCannotRenameInPlace_AsksForACheck()
    {
        var ws = new StubWorkspace(InMemorySolution.Create());
        ((IWorkspaceService)ws).NotifyFileRenamed("/mem/Lib/Old.cs", "/mem/Lib/New.cs");
        Assert.Equal(1, ws.Invalidated);
    }

    [Fact]
    public void PathThatCannotBeMadeRelative_FallsBackToTheFileName()
    {
        Assert.Equal("Lib/Thing.cs", Mapping.RelativePath("/mem/Lib/Thing.cs", Root));
        Assert.Equal("Thing.cs", Mapping.RelativePath("/elsewhere/Lib/Thing.cs", new StrictRoot()));
    }

    /// <summary>A root that refuses paths outside it instead of answering with "../..".</summary>
    private sealed class StrictRoot : Application.Abstractions.IWorkspaceRoot
    {
        public string RootPath => InMemorySolution.Root;
        public Result<string> Resolve(string path) => path;
        public string ToRelative(string absolutePath) => throw new ArgumentException("outside the root");
    }
}

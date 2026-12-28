using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class PlanVerifyToolTests
{
    private static readonly string[] Files = ["src/App/OrderService.cs", "src/App/App.csproj", "tests/OrderTests.cs"];
    private static readonly string[] Dirs = ["src", "src/App", "tests"];

    private sealed class PlanFs : IFileSystem
    {
        public Task<Result<FileContent>> ReadAsync(string path, int? o, int? m, CancellationToken ct)
        {
            if (path.Contains("..") || path.StartsWith('/')) return Task.FromResult(Result<FileContent>.Fail("path.outside_root", "outside"));
            if (Dirs.Contains(path)) return Task.FromResult(Result<FileContent>.Fail("file.is_directory", "dir"));
            return Task.FromResult(Files.Contains(path) ? Result<FileContent>.Ok(new FileContent(path, "x", 1, false)) : Result<FileContent>.Fail("file.not_found", "nf"));
        }
        public Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct)
        {
            if (path.Contains("..") || path.StartsWith('/')) return Task.FromResult(Result<PathKind>.Fail("path.outside_root", "outside"));
            return Task.FromResult(Result<PathKind>.Ok(Dirs.Contains(path) ? PathKind.Directory : Files.Contains(path) ? PathKind.File : PathKind.Missing));
        }
        public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct) =>
            Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Ok(Files.Select(f => new GlobMatch(f)).ToList()));
        public Task<Result<FileDiff>> PreviewWriteAsync(string path, string newText, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> WriteAsync(string path, string text, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> PreviewEditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> EditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<FileDiff>>> PreviewEditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<FileDiff>>> EditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GrepResult>> GrepAsync(GrepOptions options, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class PlanNav : ICodeNavigation
    {
        public Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string query, CancellationToken ct) =>
            Task.FromResult(Result<IReadOnlyList<SymbolInfo>>.Ok(query.StartsWith("Place", StringComparison.Ordinal)
                ? [new SymbolInfo("PlaceOrder", "Method", "App.OrderService", null, null), new SymbolInfo("...", "truncated", "", "x", null)]
                : []));
        public Task<Result<SymbolInfo>> GoToDefinitionAsync(SymbolRef s, CancellationToken ct) =>
            Task.FromResult(s.QualifiedName == "App.OrderService"
                ? Result<SymbolInfo>.Ok(new SymbolInfo("OrderService", "Class", "App", null, null))
                : Result<SymbolInfo>.Fail("symbol.not_found", "no"));
        public Task<Result<ReferenceList>> FindReferencesAsync(SymbolRef symbol, string? within, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<SymbolMatches>>> SearchSymbolsAsync(SymbolSearch search, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<OutlineNode>>> GetOutlineAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<SymbolInfo>>> GetTypeHierarchyAsync(SymbolRef type, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<SymbolInfo>>> FindImplementationsAsync(SymbolRef symbol, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<CallHierarchy>> GetCallHierarchyAsync(SymbolRef method, int depth, bool includeCallees, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<SymbolDetails>> GetSymbolDetailsAsync(SymbolRef symbol, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<TypeMembers>> GetTypeMembersAsync(string qualifiedTypeName, bool includeInherited, bool includeNonPublic, CancellationToken ct) => throw new NotSupportedException();
    }

    private static ToolHost Host() => new(s =>
    {
        s.AddSingleton<IFileSystem, PlanFs>();
        s.AddSingleton<ICodeNavigation, PlanNav>();
    });

    [Fact]
    public void Tool_is_registered_read_only_without_approval()
    {
        using var host = new ToolHost();
        Assert.Contains("plan_verify", Ass.Agent.Tools.ToolNames.All);
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "plan_verify"));
    }

    [Fact]
    public async Task All_ok()
    {
        using var host = Host();
        var text = await host.Call("plan_verify", ("files", new[] { "src/App/OrderService.cs", "new:src/App/Extra.cs" }),
            ("symbols", new[] { "App.OrderService", "App.OrderService.PlaceOrder(int)" }), ("projects", new[] { "src/App/App.csproj" }));
        Assert.DoesNotContain("MISSING", text);
        Assert.Contains("Verified: 5/5 references", text);
    }

    [Fact]
    public async Task Missing_file_gets_closest_path_suggestion()
    {
        using var host = Host();
        var text = await host.Call("plan_verify", ("files", new[] { "src/App/OrderServce.cs" }));
        Assert.Contains("MISSING file: src/App/OrderServce.cs", text);
        Assert.Contains("did you mean: src/App/OrderService.cs", text);
        Assert.Contains("Verified: 0/1 references", text);
    }

    [Fact]
    public async Task New_file_rule()
    {
        using var host = Host();
        var text = await host.Call("plan_verify", ("files", new[] { "new:src/App/Fresh.cs", "new:nodir/Fresh.cs", "new:src/App/OrderService.cs", "src/App/Fresh.cs" }));
        Assert.Contains("OK new file: src/App/Fresh.cs", text);
        Assert.Contains("MISSING new file: nodir/Fresh.cs (directory 'nodir' does not exist)", text);
        Assert.Contains("REJECTED new file: src/App/OrderService.cs (already exists", text);
        Assert.Contains("MISSING file: src/App/Fresh.cs", text);
        Assert.Contains("Verified: 1/4 references", text);
    }

    [Fact]
    public async Task Missing_symbol_suggests_closest()
    {
        using var host = Host();
        var text = await host.Call("plan_verify", ("symbols", new[] { "App.OrderService.PlaceOrdr", "Nope.Thing" }));
        Assert.Contains("MISSING symbol: App.OrderService.PlaceOrdr", text);
        Assert.Contains("did you mean: App.OrderService.PlaceOrder", text);
        Assert.Contains("MISSING symbol: Nope.Thing (not found)", text);
    }

    [Fact]
    public async Task Path_outside_workspace_is_rejected()
    {
        using var host = Host();
        var text = await host.Call("plan_verify", ("files", new[] { "../secret.txt", "new:../x/y.cs" }), ("projects", new[] { "../x.csproj", "src/App/OrderService.cs" }));
        Assert.Contains("REJECTED file: ../secret.txt (outside the workspace)", text);
        Assert.Contains("REJECTED new file: ../x/y.cs (outside the workspace)", text);
        Assert.Contains("REJECTED project: ../x.csproj (outside the workspace)", text);
        Assert.Contains("REJECTED project: src/App/OrderService.cs (not a .csproj path)", text);
        Assert.Contains("Verified: 0/4 references", text);
    }

    [Fact]
    public async Task Empty_input_and_size_caps_are_validation_errors()
    {
        using var host = Host();
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("plan_verify"));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("plan_verify", ("files", Array.Empty<string>())));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("plan_verify", ("files", new[] { " " })));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("plan_verify", ("symbols", new[] { "a\0b" })));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("plan_verify", ("symbols", new[] { new string('a', 301) })));

        var hundred = Enumerable.Range(0, 100).Select(i => $"f{i}.cs").ToArray();
        Assert.Contains("Verified: 0/100", await host.Call("plan_verify", ("files", hundred)));
        var tooMany = Enumerable.Range(0, 101).Select(i => $"f{i}.cs").ToArray();
        Assert.Contains("maximum is 100", await host.Call("plan_verify", ("files", tooMany)));
        Assert.Contains("maximum is 100", await host.Call("plan_verify", ("projects", tooMany)));
        Assert.Contains("maximum is 100", await host.Call("plan_verify", ("symbols", tooMany)));
    }
}

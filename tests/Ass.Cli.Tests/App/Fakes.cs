using Ass.Agent.Providers;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.AI;

namespace Ass.Cli.Tests.App;

internal sealed class FakeSettings(AssSettings settings) : ISettingsProvider
{
    public AssSettings Current { get; set; } = settings;
    public List<(string Key, object? Value, bool User)> Saved { get; } = [];
    public Task<AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(Current);
    public List<string> DeclinedRoots { get; } = [];
    public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) { DeclinedRoots.Add(rootPath); return Task.CompletedTask; }
    public Task SaveSettingAsync(string key, object? value, CancellationToken ct) { Saved.Add((key, value, true)); return Task.CompletedTask; }
}

internal sealed class FakeGit : IGitService
{
    public bool IsRepo { get; set; }
    public int InitCalls { get; private set; }
    public Result<GitInitResult> InitResult { get; set; } = Result<GitInitResult>.Ok(new GitInitResult(false, "abcdef1234567", []));
    public Task<bool> IsRepositoryAsync(CancellationToken ct) => Task.FromResult(IsRepo);
    public Task<Result<GitInitResult>> InitAsync(CancellationToken ct) { InitCalls++; return Task.FromResult(InitResult); }
    public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<string>> DiffAsync(string? path, bool staged, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<string>> DiffPathsAsync(IReadOnlyList<string> paths, bool staged, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<string>> CommitAsync(string message, IReadOnlyList<string>? paths, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result> CreateBranchAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<GitWorktreeList>> ListWorktreesAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<GitWorktreeAdded>> AddWorktreeAsync(string name, string? branch, string? baseRef, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<GitWorktreeRemoved>> RemoveWorktreeAsync(string name, bool discardChanges, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class FakeCheckpoints : ICheckpointService
{
    public List<Checkpoint> Items { get; } = [];
    public Result<RestoreReport> Report { get; set; } = Result<RestoreReport>.Ok(new RestoreReport(2, 1, []));
    public string? Restored { get; private set; }
    public Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct) => throw new NotSupportedException();
    public Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct) => Task.FromResult(Result<IReadOnlyList<Checkpoint>>.Ok(Items));
    public Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct) { Restored = checkpointId; return Task.FromResult(Report); }
}

internal sealed class FakeWorkspace : IWorkspaceService
{
    public int Prefetches { get; private set; }
    public int Invalidations { get; private set; }
    public int BeginTurns { get; private set; }
    public Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct) => throw new NotSupportedException();
    public void Prefetch(WorkspaceScope scope) => Prefetches++;
    public void Invalidate() => Invalidations++;
    public List<(string Path, string Text)> Written { get; } = [];
    public void NotifyFileWritten(string absolutePath, string newText) => Written.Add((absolutePath, newText));
    public void BeginTurn() => BeginTurns++;
}

internal sealed class FakeProvider(string name) : IChatClientProvider
{
    public string Name => name;
    public Result<IChatClient> Create(AssSettings settings) => Result<IChatClient>.Ok(new EchoChatClient("hi"));
}

internal sealed class FakeClientFactory : IChatClientFactory
{
    public Result<IChatClient> Create(AssSettings settings) => Result<IChatClient>.Ok(new EchoChatClient("hello from fake"));
}

/// <summary>Minimal IChatClient that streams a fixed reply; never touches the network.</summary>
internal sealed class EchoChatClient(string reply) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, reply);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

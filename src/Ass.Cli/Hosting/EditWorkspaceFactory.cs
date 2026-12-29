using Ass.Agent.Tools;
using Ass.Application;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Environment;
using Ass.Infrastructure.Git;
using Ass.Infrastructure.Refactoring;
using Ass.Infrastructure.Roslyn;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ass.Cli.Hosting;

/// <summary>
/// A container per edit sub-agent, composed like the main one but rooted in its worktree. Settings, logging, lessons and the knowledge base
/// are those of the main container (registered as instances, so this container never disposes them).
/// </summary>
internal sealed class EditWorkspaceFactory(ISettingsProvider settings, ILoggerFactory logging, ISessionStore sessions, IProjectMemory memory,
    ILessonStore lessons, IKnowledgeBase knowledge) : IEditWorkspaceFactory
{
    public IEditWorkspace Create(string rootPath)
    {
        var services = new ServiceCollection();
        services.AddSingleton(logging);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(settings);
        services.AddSingleton(sessions);
        services.AddSingleton(memory);
        services.AddSingleton(lessons);
        services.AddSingleton(knowledge);
        // The worktree shares the refs of the repository: a checkpoint taken here would be the newest one, and /undo would restore this copy.
        services.AddSingleton<ICheckpointService, NoCheckpoints>();
        services.AddEnvironmentInfrastructure(o => o.RootPath = rootPath);
        services.AddGitInfrastructure(rootPath);
        services.AddRoslynInfrastructure();
        services.AddRefactoringInfrastructure();
        services.AddApplication();
        services.AddAgentTools();
        return new EditWorkspace(services.BuildServiceProvider());
    }

    private sealed class EditWorkspace(ServiceProvider services) : IEditWorkspace
    {
        public IServiceProvider Services => services;
        public void FilesChanged() => services.GetRequiredService<IWorkspaceService>().Invalidate();
        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private sealed class NoCheckpoints : ICheckpointService
    {
        private static readonly Error Unavailable = Error.Of("checkpoint.unavailable", "There are no checkpoints in the copy of an edit agent.");
        public Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct) => Task.FromResult(Result<Checkpoint>.Ok(new Checkpoint("none", label, DateTimeOffset.UtcNow)));
        public Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct) => Task.FromResult(Result<IReadOnlyList<Checkpoint>>.Fail(Unavailable));
        public Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct) => Task.FromResult(Result<RestoreReport>.Fail(Unavailable));
    }
}

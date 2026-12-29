using Ass.Application.Abstractions;
using Ass.Application.Models;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Application.Tests;

internal sealed class TestHost
{
    public FakeFileSystem Fs { get; } = new();
    public FakeShell Shell { get; } = new();
    public FakeLessonStore Lessons { get; } = new();
    public FakeGit Git { get; } = new();
    public FakeCheckpoints Checkpoints { get; } = new();
    public FakeNav Nav { get; } = new();
    public FakeDiagnostics Diagnostics { get; } = new();
    public FakeRefactoring Refactoring { get; } = new();
    public FakeSyntaxEditor Syntax { get; } = new();
    public CommandDecision Decision { get; init; } = CommandDecision.Allow;
    public ServiceProvider Provider { get; }
    public IMediator Mediator => Provider.GetRequiredService<IMediator>();

    public AssSettings Settings { get; } = new();

    public TestHost(CommandDecision decision = CommandDecision.Allow, string? memory = "mem")
    {
        var s = new ServiceCollection();
        s.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        s.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        s.AddSingleton<IFileSystem>(Fs);
        s.AddSingleton<IPathOperations, NoPathOperations>();
        s.AddSingleton<ICommandPolicy>(new FakePolicy(decision));
        s.AddSingleton<IShellRunner>(Shell);
        s.AddSingleton<IBackgroundShell, FakeBackgroundShell>();
        s.AddSingleton<IKnowledgeBase>(new NoKnowledgeBase());
        s.AddSingleton<IOpenSpec>(new NoOpenSpec());
        s.AddSingleton<IRepoMapSource, EmptyRepoMapSource>();
        s.AddSingleton<ICodeSearch, RecordingCodeSearch>();
        s.AddSingleton<IGitService>(Git);
        s.AddSingleton<ICheckpointService>(Checkpoints);
        s.AddSingleton<IWorktreeService, NoWorktrees>();
        s.AddSingleton<ICodeNavigation>(Nav);
        s.AddSingleton<IDiagnosticsService>(Diagnostics);
        s.AddSingleton<IRefactoringService>(Refactoring);
        s.AddSingleton<ICodeGenerators, FakeCodeGenerators>();
        s.AddSingleton<ISyntaxEditor>(Syntax);
        s.AddSingleton<IProjectService>(new FakeProjectService());
        s.AddSingleton<IProjectMemory>(new FakeMemory(memory));
        s.AddSingleton<ISessionStore>(new FakeSessions());
        s.AddSingleton<ISettingsProvider>(new FakeSettings(Settings));
        s.AddSingleton<ILessonStore>(Lessons);
        s.AddApplication();
        Provider = s.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}

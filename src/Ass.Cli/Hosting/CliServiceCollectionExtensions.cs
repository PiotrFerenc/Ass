using Ass.Agent;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application;
using Ass.Application.Abstractions;
using Ass.Cli.Adapters;
using Ass.Cli.Startup;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Infrastructure.Environment;
using Ass.Infrastructure.Git;
using Ass.Infrastructure.Persistence;
using Ass.Infrastructure.Refactoring;
using Ass.Infrastructure.Roslyn;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Spectre.Console;

namespace Ass.Cli.Hosting;

public static class CliServiceCollectionExtensions
{
    /// <summary>
    /// Wires all layers. Everything is a singleton: Mediator is a singleton, so every port it reaches must be one too.
    /// Logging must be added by the caller (Serilog in production, any provider in tests).
    /// </summary>
    public static IServiceCollection AddAss(this IServiceCollection services, AppPaths paths, IAnsiConsole? console = null, IKeySource? keys = null)
    {
        services.AddSingleton(paths);
        services.TryAddSingleton<SecretRegistry>();

        // Infrastructure (ports).
        services.AddEnvironmentInfrastructure(o => o.RootPath = paths.WorkspaceRoot);
        var ansi = console ?? AnsiConsole.Console;
        Theme? theme = null;   // set when the container creates it; the warning below may come earlier
        services.AddPersistenceInfrastructure(o =>
        {
            o.AppSettingsDirectory = paths.ResolvedProgramDirectory;
            o.WriteWarning = msg => { ansi.Write(new Text(msg, (theme ?? Theme.For(ansi)).Warning)); ansi.WriteLine(); };
        });
        services.AddGitInfrastructure(paths.WorkspaceRoot);
        // Registered before AddRoslynInfrastructure, whose own default options are added with TryAdd and so give way to this one.
        // A factory, not the configure delegate: that one runs while the container is still being described, before settings can be read.
        services.AddSingleton(sp =>
        {
            // Read once, when the workspace service is first created; changing Ass:WorkspaceIdleUnloadMinutes needs a restart (like the knowledge base).
            var settings = sp.GetRequiredService<ISettingsProvider>().LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
            return new RoslynWorkspaceOptions { IdleUnloadAfter = IdleUnloadAfter(settings.WorkspaceIdleUnloadMinutes) };
        });
        services.AddRoslynInfrastructure();
        services.AddRefactoringInfrastructure();

        // UI / adapters. Registered before AddAgent so these win over its safe defaults (TryAdd).
        services.AddSingleton(ansi);
        services.AddSingleton(sp => theme = Theme.For(sp.GetRequiredService<IAnsiConsole>(),
            setting: sp.GetRequiredService<ISettingsProvider>().LoadAsync(CancellationToken.None).GetAwaiter().GetResult().Theme));
        services.AddSingleton<ConsoleGate>();
        services.AddSingleton(sp => new TypeAhead(keys, sp.GetRequiredService<ConsoleGate>(), sp.GetRequiredService<TurnCancellation>()));
        services.AddSingleton(sp => StatusBar.Create(sp.GetRequiredService<IAnsiConsole>(), sp.GetRequiredService<Theme>()));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<StatusLine>(sp, sp.GetRequiredService<AppPaths>().WorkspaceRoot));
        services.AddSingleton(sp => TerminalNotifier.Create(sp.GetRequiredService<IAnsiConsole>()));
        services.AddSingleton<ToolOutputLog>();
        services.AddSingleton<IApprovalPresenter, ApprovalPrompt>();
        services.AddSingleton<IApprovalHandler, ApprovalHandlerAdapter>();
        services.AddSingleton<Agent.Skills.ISkillTrustPrompt, SkillTrustPromptAdapter>();

        // Application + agent.
        services.AddApplication();
        services.AddAgent();
        services.AddAgentTools();
        services.AddAgentTurnHook<WorkspaceTurnHooks>();
        services.AddSingleton<IEditWorkspaceFactory, EditWorkspaceFactory>();

        // CLI composition.
        services.AddSingleton<WorkspaceInvalidator>();
        // A new or resumed conversation must not apply previews made in another one: empty every preview store then.
        services.AddSingleton<SessionHost>(sp => ActivatorUtilities.CreateInstance<SessionHost>(sp, (Action)(() =>
        {
            sp.GetService<Ass.Agent.Tools.PreviewCache>()?.Clear();
            sp.GetService<Ass.Application.Features.Build.FormatPreviewStore>()?.Clear();
            sp.GetService<Ass.Infrastructure.Refactoring.IRefactoringTurnReset>()?.Clear();
            sp.GetService<Ass.Application.Abstractions.IProjectService>()?.ClearPreviews();
        })));
        services.AddSingleton<ISessionControl>(sp => sp.GetRequiredService<SessionHost>());
        services.AddSingleton<ISessionCatalog>(sp => sp.GetRequiredService<SessionHost>());
        services.AddSingleton<ITurnRunner>(sp => sp.GetRequiredService<SessionHost>());
        services.AddSingleton<ISessionStateSink>(sp => sp.GetRequiredService<SessionHost>());
        services.AddSingleton<SessionUsage>();
        services.AddSingleton<IGitOperations, MediatorGitOperations>();
        services.AddSingleton<IEditorLauncher, EnvironmentEditorLauncher>();
        services.AddSingleton<ICommitMessageGenerator, ModelCommitMessageGenerator>();
        services.AddSingleton<SessionJournal>();
        services.AddSingleton<ILessonHealth, MediatorLessonHealth>();
        services.AddSingleton<ILessonLearner, ModelLessonLearner>();
        services.AddSingleton(sp => new SlashServices
        {
            Git = sp.GetRequiredService<IGitOperations>(),
            Input = sp.GetRequiredService<ILineReader>(),
            Usage = sp.GetRequiredService<SessionUsage>(),
            Memory = sp.GetRequiredService<IProjectMemory>(),
            MemoryStore = sp.GetRequiredService<IProjectMemoryStore>(),
            Editor = sp.GetRequiredService<IEditorLauncher>(),
            CommitMessages = sp.GetRequiredService<ICommitMessageGenerator>(),
            Lessons = sp.GetRequiredService<ILessonStore>(),
            Learner = sp.GetRequiredService<ILessonLearner>(),
            Journal = sp.GetRequiredService<SessionJournal>(),
            LessonHealth = sp.GetRequiredService<ILessonHealth>(),
            SharedLessons = sp.GetService<ISharedLessons>(),
            Secrets = sp.GetService<SecretRegistry>(),
            Settings = sp.GetRequiredService<ISettingsProvider>(),
            Outputs = sp.GetRequiredService<ToolOutputLog>(),
        });
        services.AddSingleton<IUndoAction, UndoAdapter>();
        services.AddSingleton<AgentEventRenderer>();
        services.AddSingleton<SlashCommandRegistry>(sp =>
        {
            var registry = SlashCommandRegistry.CreateDefault();
            registry.Skills = sp.GetRequiredService<Agent.Skills.ISkillCatalog>();
            return registry;
        });
        services.AddSingleton<TurnCancellation>(_ => new TurnCancellation());
        services.AddSingleton<ILineReader>(sp => new ConsoleLineReader(sp.GetRequiredService<AppPaths>().HistoryFile, sp.GetRequiredService<SlashCommandRegistry>(),
            sp.GetRequiredService<IWorkspaceFiles>(), sp.GetRequiredService<IAnsiConsole>().Profile.Capabilities.Ansi, keys));
        services.AddSingleton<StartupCoordinator>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ChatLoop>(sp, sp.GetRequiredService<AppPaths>().WorkspaceRoot));
        return services;
    }

    /// <summary>Longest idle time accepted from the settings: a timer cannot wait longer than about 49 days, and a larger value would make arming it throw.</summary>
    internal const int MaxWorkspaceIdleUnloadMinutes = 30 * 24 * 60;

    /// <summary>
    /// Ass:WorkspaceIdleUnloadMinutes as the workspace option: zero or negative means "never unload" (<see cref="TimeSpan.Zero"/>),
    /// anything above <see cref="MaxWorkspaceIdleUnloadMinutes"/> is cut down to it.
    /// </summary>
    internal static TimeSpan IdleUnloadAfter(int minutes) => TimeSpan.FromMinutes(Math.Clamp(minutes, 0, MaxWorkspaceIdleUnloadMinutes));
}

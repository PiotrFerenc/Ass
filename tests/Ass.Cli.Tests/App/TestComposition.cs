using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Tests.Ui;
using Ass.Domain.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.App;

/// <summary>The real container over a temporary workspace, with the chat client and the line reader replaced by fakes.</summary>
internal sealed class TestComposition : IAsyncDisposable
{
    private sealed class SilentReader : ILineReader
    {
        public Task<string?> ReadAsync(string prompt, CancellationToken ct) => Task.FromResult<string?>(null);
        public void SaveHistory() { }
    }

    public string Root { get; }
    public TestConsole Console { get; } = T.Console();
    public ServiceProvider Services { get; }
    /// <summary>The user skills directory of this composition (not created): never the developer's own ~/.ass/skills.</summary>
    public string UserSkills => Path.Combine(Root, "user-skills");

    /// <param name="configure">Last word on the registrations (e.g. another chat client); runs before the container is built.</param>
    /// <param name="root">Workspace of an earlier composition (see <see cref="Restart"/>); default: a new temporary directory.</param>
    public TestComposition(Action<IServiceCollection>? configure = null, string? root = null)
    {
        Root = root ?? Path.Combine(Path.GetTempPath(), "ass-cli-tests-" + Guid.NewGuid().ToString("N"));
        var prog = Path.Combine(Root, "prog");
        Directory.CreateDirectory(prog);
        File.WriteAllText(Path.Combine(prog, "appsettings.json"), """{"Ass":{"Provider":"openai","Model":"m1","ApiKey":"keep"}}""");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAss(new AppPaths(Root, Path.Combine(Root, "data"), prog), Console);
        services.Replace(ServiceDescriptor.Singleton<IChatClientFactory, FakeClientFactory>());
        services.Replace(ServiceDescriptor.Singleton<ILineReader>(new SilentReader()));
        services.Replace(ServiceDescriptor.Singleton(new AgentPaths(UserSkills)));
        configure?.Invoke(services);
        Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    /// <summary>What the next start of the program sees: new services over the same directory.</summary>
    public TestComposition Restart() => new(root: Root);

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public string Write(string relativePath, string text)
    {
        var path = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The real runner with single answers replaced. A session handle can only be made by the real runner, so the outcomes the
/// session host has to handle (an unavailable mode provider, an unreadable history, a session that cannot be resumed) are forced here.
/// </summary>
internal sealed class RunnerProxy(IAgentRunner inner) : IAgentRunner
{
    public bool? SetModeAnswer { get; set; }
    public bool HideTranscript { get; set; }
    public Func<string, SessionOpenOutcome?>? Resume { get; set; }
    public List<string> Modes { get; } = [];
    public List<string> Inputs { get; } = [];

    public string ConfigHash => inner.ConfigHash;
    public Task<AgentSessionHandle> NewSessionAsync(CancellationToken ct) => inner.NewSessionAsync(ct);
    public Task<SessionOpenOutcome> ResumeSessionAsync(string sessionId, CancellationToken ct) =>
        Resume?.Invoke(sessionId) is { } forced ? Task.FromResult(forced) : inner.ResumeSessionAsync(sessionId, ct);
    public Task<SessionOpenOutcome> ImportSessionAsync(string sessionId, CancellationToken ct) => inner.ImportSessionAsync(sessionId, ct);
    public IAsyncEnumerable<AgentEvent> RunTurnAsync(AgentSessionHandle session, string input, CancellationToken ct)
    {
        Inputs.Add(input);
        return inner.RunTurnAsync(session, input, ct);
    }
    public Task<bool> SetModeAsync(AgentSessionHandle session, string mode, CancellationToken ct)
    {
        Modes.Add(mode);
        return SetModeAnswer is { } answer ? Task.FromResult(answer) : inner.SetModeAsync(session, mode, ct);
    }
    public string? GetTranscript(AgentSessionHandle session, int maxChars) => HideTranscript ? null : inner.GetTranscript(session, maxChars);
    public IReadOnlyList<ConversationExchange> GetRecentExchanges(AgentSessionHandle session, int count) => inner.GetRecentExchanges(session, count);
}

internal sealed class RunnerFactoryProxy(IAgentRunnerFactory inner) : IAgentRunnerFactory
{
    public Error? FailWith { get; set; }
    public int Created { get; private set; }
    public RunnerProxy Runner { get; private set; } = null!;

    public async Task<Result<AgentRuntime>> CreateAsync(CancellationToken ct)
    {
        if (FailWith is { } error) return Result<AgentRuntime>.Fail(error);
        var created = await inner.CreateAsync(ct);
        if (created.IsFailure) return created;
        Created++;
        Runner = new RunnerProxy(created.Value.Runner);
        return Result<AgentRuntime>.Ok(created.Value with { Runner = Runner });
    }
}

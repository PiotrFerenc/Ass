using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class DiTests
{
    private sealed class Settings(AssSettings s) : ISettingsProvider
    {
        public Task<AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(s);
        public Task SaveProjectSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
        public Task SaveUserSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class Memory : IProjectMemory { public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult<string?>("Prefer records."); }
    private sealed class Trust : ISkillTrustStore
    {
        public Task<bool> IsTrustedAsync(string key, CancellationToken ct) => Task.FromResult(false);
        public Task TrustAsync(string key, CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class Root(string path) : IWorkspaceRoot
    {
        public string RootPath => path;
        public Ass.Domain.Common.Result<string> Resolve(string p) => p;
        public string ToRelative(string p) => p;
    }

    private static ServiceProvider Build(string root, AssSettings settings) =>
        new ServiceCollection()
            .AddSingleton<ISettingsProvider>(new Settings(settings))
            .AddSingleton<ISessionStore, MemorySessionStore>()
            .AddSingleton<IProjectMemory, Memory>()
            .AddSingleton<ISkillTrustStore, Trust>()
            .AddSingleton<IWorkspaceRoot>(new Root(root))
            .AddSingleton(Harness.ReadTool())
            .AddAgent(userSkillsDirectory: Path.Combine(root, "no-user-skills"))
            .BuildServiceProvider();

    [Fact]
    public async Task AddAgent_builds_runner_end_to_end_from_settings()
    {
        using var dir = new TempDir();
        using var sp = Build(dir.Path, new AssSettings { Provider = "ollama", Model = "llama3" });
        var rt = await sp.GetRequiredService<IAgentRunnerFactory>().CreateAsync(default);
        Assert.True(rt.IsSuccess, rt.Error?.ToString());
        var session = await rt.Value.Runner.NewSessionAsync(default);
        Assert.False(string.IsNullOrEmpty(session.Id));
        Assert.NotEmpty(rt.Value.Runner.ConfigHash);
    }

    [Fact]
    public async Task Missing_api_key_surfaces_as_result_error()
    {
        using var dir = new TempDir();
        using var sp = Build(dir.Path, new AssSettings { Provider = "anthropic", Model = "x" });
        var rt = await sp.GetRequiredService<IAgentRunnerFactory>().CreateAsync(default);
        Assert.Equal("provider.api_key_missing", rt.Error!.Code);
    }
}

using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class RunnerEdgeTests
{
    /// <summary>Saves like the in-memory store until <see cref="Broken"/> is set.</summary>
    private sealed class FailingStore : ISessionStore
    {
        public bool Broken { get; set; }
        public int Saved { get; private set; }
        public Task SaveAsync(SessionMeta meta, string s, CancellationToken ct)
        {
            if (Broken) throw new IOException("disk full");
            Saved++;
            return Task.CompletedTask;
        }
        public Task<(SessionMeta Meta, string Serialized)?> LoadAsync(string id, CancellationToken ct) => Task.FromResult<(SessionMeta, string)?>(null);
        public Task<IReadOnlyList<SessionMeta>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionMeta>>([]);
    }

    [Fact]
    public async Task A_session_that_cannot_be_saved_is_reported_and_the_turn_still_completes()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient().Say("answer");
        var store = new FailingStore();
        var hooks = new RecordingHooks();
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [Harness.ReadTool()]), "fake", "m", "cfg", store, new ScriptedApprovals(), hooks);
        var session = await runner.NewSessionAsync(default);
        store.Broken = true;

        var events = await Harness.Collect(runner.RunTurnAsync(session, "hi", default));

        var error = Assert.Single(events.OfType<TurnError>());
        Assert.Equal("session.persist_failed", error.Error.Code);
        Assert.Contains("disk full", error.Error.Message);
        Assert.Contains(events, e => e is TextDelta t && t.Text.Contains("answer"));
        Assert.False(Assert.IsType<TurnCompleted>(events[^1]).Cancelled);
        Assert.Equal(1, hooks.End);
    }

    [Fact]
    public async Task Always_allow_with_arguments_covers_the_same_call_only()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient();
        var counter = new Harness.Counter();
        var approvals = new ScriptedApprovals(ApprovalDecision.AlwaysApproveToolWithArguments, ApprovalDecision.Reject);
        var runner = new AgentRunner(Harness.BuildAgent(client, dir.Path, [Harness.WriteTool(counter)]), "fake", "m", "cfg", new MemorySessionStore(), approvals, new RecordingHooks());
        client.Call("write_file", new Dictionary<string, object?> { ["path"] = "a.cs" }, "c1").Say("one")
              .Call("write_file", new Dictionary<string, object?> { ["path"] = "a.cs" }, "c2").Say("two")
              .Call("write_file", new Dictionary<string, object?> { ["path"] = "b.cs" }, "c3").Say("three");
        var session = await runner.NewSessionAsync(default);

        var first = await Harness.Collect(runner.RunTurnAsync(session, "one", default));
        await Harness.Collect(runner.RunTurnAsync(session, "two", default));
        await Harness.Collect(runner.RunTurnAsync(session, "three", default));

        Assert.Contains(first, e => e is ApprovalResolved { Decision: ApprovalDecision.AlwaysApproveToolWithArguments });
        Assert.Equal(["a.cs", "b.cs"], approvals.Seen.Select(r => r.Arguments!["path"]?.ToString()));   // the repeated a.cs call was not asked again
        Assert.Equal(["a.cs", "a.cs"], counter.Written);                                                   // b.cs was asked and rejected
    }

    [Fact]
    public void Call_key_of_arguments_that_cannot_be_serialised_is_still_stable_and_distinct_from_no_arguments()
    {
        Action notJson = () => { };
        var a = AgentRunner.CallKey(new FunctionCallContent("1", "odd_tool", new Dictionary<string, object?> { ["callback"] = notJson }));
        var b = AgentRunner.CallKey(new FunctionCallContent("2", "odd_tool", new Dictionary<string, object?> { ["callback"] = notJson }));
        Assert.Equal(a, b);
        Assert.StartsWith("odd_tool\n", a);
        Assert.NotEqual(AgentRunner.CallKey(new FunctionCallContent("3", "odd_tool", null)), a);
        Assert.Equal(AgentRunner.CallKey(new FunctionCallContent("4", "odd_tool", null)), AgentRunner.CallKey(new FunctionCallContent("5", "odd_tool", new Dictionary<string, object?>())));
    }

    [Fact]
    public void Cached_input_is_zero_without_a_cache_counter_and_never_negative()
    {
        Assert.Equal(0, TokenUsage.CachedInput(new UsageDetails { AdditionalCounts = new() { ["InputTokenDetails.AudioTokenCount"] = 9, ["ReasoningTokenCount"] = 4 } }));
        Assert.Equal(0, TokenUsage.CachedInput(new UsageDetails { CachedInputTokenCount = -3 }));
        Assert.Equal(0, TokenUsage.CachedInput(new UsageDetails { AdditionalCounts = new() { ["CachedInputTokenCount"] = -1 } }));
        Assert.Equal(6, TokenUsage.CachedInput(new UsageDetails { AdditionalCounts = new() { ["cachedinputtokencount"] = 6 } }));
    }
}

public class AgentDefaultsTests
{
    private sealed class ThrowingProvider(Exception ex) : IChatClientProvider
    {
        public string Name => "Odd";
        public Result<IChatClient> Create(AssSettings settings) => throw ex;
    }

    private sealed class OkProvider(string name) : IChatClientProvider
    {
        public string Name => name;
        public Result<IChatClient> Create(AssSettings settings) => new FakeChatClient();
    }

    [Fact]
    public async Task Without_a_host_ui_approvals_are_rejected_skill_trust_is_declined_and_hooks_do_nothing()
    {
        using var sp = new ServiceCollection().AddAgent(userSkillsDirectory: "/nonexistent-skills").BuildServiceProvider();
        var decision = await sp.GetRequiredService<IApprovalHandler>().DecideAsync(new ToolApprovalRequest("r1", "write_file", null, null), default);
        Assert.Equal(ApprovalDecision.Reject, decision);
        Assert.False(await sp.GetRequiredService<ISkillTrustPrompt>().ConfirmAsync(new SkillTrustRequest("/ws/.ass/skills", "key", ["deploy"]), default));
        var hooks = sp.GetRequiredService<IAgentTurnHooks>();
        await hooks.BeginTurnAsync(default);
        await hooks.EndTurnAsync(default);
    }

    [Fact]
    public async Task A_host_registration_made_before_add_agent_is_kept()
    {
        var approvals = new ScriptedApprovals(ApprovalDecision.Approve);
        using var sp = new ServiceCollection().AddSingleton<IApprovalHandler>(approvals).AddAgent(userSkillsDirectory: "/nonexistent-skills").BuildServiceProvider();
        Assert.Same(approvals, sp.GetRequiredService<IApprovalHandler>());
        Assert.Equal(ApprovalDecision.Approve, await sp.GetRequiredService<IApprovalHandler>().DecideAsync(new ToolApprovalRequest("r1", "write_file", null, null), default));
    }

    [Theory]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(UriFormatException))]
    [InlineData(typeof(InvalidOperationException))]
    public void A_provider_that_throws_on_bad_configuration_gives_an_error_that_names_only_the_exception_type(Type exception)
    {
        var ex = (Exception)Activator.CreateInstance(exception, "https://user:s3cret@host/v1 is not valid")!;
        var r = new ChatClientFactory([new ThrowingProvider(ex)]).Create(new AssSettings { Provider = "odd", Model = "m" });
        Assert.Equal("provider.invalid_config", r.Error!.Code);
        Assert.Equal($"Cannot create client for 'Odd': {exception.Name}.", r.Error.Message);
        Assert.DoesNotContain("s3cret", r.Error.Message);
    }

    [Fact]
    public void An_unexpected_provider_exception_is_not_swallowed()
    {
        var factory = new ChatClientFactory([new ThrowingProvider(new FileNotFoundException("certificate"))]);
        Assert.Throws<FileNotFoundException>(() => factory.Create(new AssSettings { Provider = "odd", Model = "m" }));
    }

    [Fact]
    public void Provider_names_are_listed_once_whatever_their_case_and_the_last_registration_wins()
    {
        var factory = new ChatClientFactory([new OkProvider("openai"), new OkProvider("Local"), new ThrowingProvider(new ArgumentException("x")), new OkProvider("ODD")]);
        Assert.Equal(["local", "odd", "openai"], factory.ProviderNames.Select(n => n.ToLowerInvariant()).Order());
        Assert.True(factory.Create(new AssSettings { Provider = "odd", Model = "m" }).IsSuccess);
        var unknown = factory.Create(new AssSettings { Provider = "nope", Model = "m" });
        Assert.Equal("provider.unknown", unknown.Error!.Code);
        Assert.Contains("openai", unknown.Error.Message);
    }
}

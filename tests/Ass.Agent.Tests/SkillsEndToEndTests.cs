using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Ass.Agent.Tests;

public class SkillsEndToEndTests(ITestOutputHelper output)
{
    private sealed class MemTrust : ISkillTrustStore
    {
        public HashSet<string> Keys { get; } = [];
        public Task<bool> IsTrustedAsync(string key, CancellationToken ct) => Task.FromResult(Keys.Contains(key));
        public Task TrustAsync(string key, CancellationToken ct) { Keys.Add(key); return Task.CompletedTask; }
    }
    private sealed class Yes : ISkillTrustPrompt
    {
        public ValueTask<bool> ConfirmAsync(SkillTrustRequest r, CancellationToken ct) => new(true);
    }

    [Fact]
    public async Task Project_skill_is_advertised_to_model_and_loadable_through_real_harness()
    {
        using var root = new TempDir();
        var dir = Path.Combine(root.Path, ".ass", "skills", "csharp-naming");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"),
            "---\nname: csharp-naming\ndescription: Naming conventions for C# in this repo\n---\nUse PascalCase for public members. MAGIC-TOKEN-4711\n");

        var provider = new SkillsSourceProvider(new Sha256SkillSetHasher(), new MemTrust(), new Yes(), NullLoggerFactory.Instance);
        var built = await provider.BuildAsync(null, root.Path, default);
        Assert.Equal(ProjectSkillsStatus.TrustedByPrompt, built.ProjectStatus);

        var opts = HarnessAgentFactory_BuildOptions(root.Path, built.Source);
        var client = new FakeChatClient()
            .Call("load_skill", new Dictionary<string, object?> { ["skillName"] = "csharp-naming" })
            .Say("done");
        var agent = client.AsHarnessAgent(opts, NullLoggerFactory.Instance,
            new ServiceCollection().BuildServiceProvider());

        var session = await agent.CreateSessionAsync();
        var reply = await agent.RunAsync("apply naming rules", session);
        var approval = reply.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().Single();
        output.WriteLine("APPROVAL REQUESTED FOR: " + (approval.ToolCall as FunctionCallContent)?.Name);
        reply = await agent.RunAsync(new ChatMessage(ChatRole.User, [approval.CreateResponse(true)]), session);

        output.WriteLine("REPLY: " + string.Join(" ; ", reply.Messages.SelectMany(m => m.Contents).Select(c => c.GetType().Name + ":" + (c is FunctionCallContent f ? f.Name : c is TextContent t ? t.Text : ""))) + " REQUESTS=" + client.Requests.Count);
        foreach (var s in client.Snapshots) output.WriteLine(s + "\n---");
        output.WriteLine("TOOLS: " + string.Join(", ", client.Options[0]?.Tools?.Select(t => t.Name) ?? []));

        // 1) the model was told the skill exists
        var advertised = client.Options[0]!.Instructions + " " + client.Snapshots[0];
        output.WriteLine("INSTRUCTIONS: " + client.Options[0]!.Instructions);
        Assert.Contains("csharp-naming", advertised);
        Assert.Contains("Naming conventions for C#", advertised);
        // 2) a skill-loading tool was offered
        Assert.Contains(client.Options[0]!.Tools!, t => t.Name.Contains("skill", StringComparison.OrdinalIgnoreCase));
        // 3) after loading, the skill body reached the model on the next request
        var results = client.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? "").ToList();
        output.WriteLine("RESULTS: " + string.Join(" || ", results));
        Assert.Contains(results, r => r.Contains("MAGIC-TOKEN-4711"));
    }

    private static HarnessAgentOptions HarnessAgentFactory_BuildOptions(string root, AgentSkillsSource? src) =>
        Ass.Agent.Runtime.HarnessAgentFactory.BuildOptions(new AssSettings { Provider = "fake", Model = "m" }, root, null, [], src);
}

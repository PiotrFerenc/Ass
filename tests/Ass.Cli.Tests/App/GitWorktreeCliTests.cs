using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Features.Git;
using Ass.Cli.Adapters;
using Ass.Cli.Ui;
using Mediator;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Tests.App;

public class GitWorktreeCliTests
{
    private sealed class Presenter(ApprovalChoice choice) : IApprovalPresenter
    {
        public ApprovalRequest? Seen { get; private set; }
        public Task<Ass.Cli.Ui.ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Seen = request;
            return Task.FromResult(new Ass.Cli.Ui.ApprovalDecision(choice));
        }
    }

    [Fact]
    public async Task Always_allow_of_a_discarding_removal_is_one_approval_and_the_key_says_so()
    {
        var presenter = new Presenter(ApprovalChoice.AlwaysAllow);
        var sut = new ApprovalHandlerAdapter(presenter, new ConsoleGate());
        var discard = new ToolApprovalRequest("r1", ToolNames.GitWorktreeRemove, new Dictionary<string, object?> { ["name"] = "feat", ["discard_changes"] = true }, "preview");
        Assert.Equal(AgentDecision.Approve, await sut.DecideAsync(discard, default));
        Assert.Equal("Allow this once (never remembered: it discards changes)", presenter.Seen!.AlwaysAllowLabel);

        // Without the flag the worktree tools behave like the other git tools: a rule for this exact call only.
        var plain = new ToolApprovalRequest("r2", ToolNames.GitWorktreeRemove, new Dictionary<string, object?> { ["name"] = "feat" }, "preview");
        Assert.Equal(AgentDecision.AlwaysApproveToolWithArguments, await sut.DecideAsync(plain, default));
        Assert.Equal("Always allow this exact call (this session)", presenter.Seen!.AlwaysAllowLabel);
        var add = new ToolApprovalRequest("r3", ToolNames.GitWorktreeAdd, new Dictionary<string, object?> { ["name"] = "feat" }, "preview");
        Assert.Equal(AgentDecision.AlwaysApproveToolWithArguments, await sut.DecideAsync(add, default));

        Assert.Equal(AgentDecision.Reject, await new ApprovalHandlerAdapter(new Presenter(ApprovalChoice.Reject), new ConsoleGate()).DecideAsync(discard, default));
        Assert.Equal(AgentDecision.Approve, await new ApprovalHandlerAdapter(new Presenter(ApprovalChoice.Accept), new ConsoleGate()).DecideAsync(discard, default));
    }

    [Theory]
    [InlineData(ToolNames.GitWorktreeList)]
    [InlineData(ToolNames.GitWorktreeAdd)]
    [InlineData(ToolNames.GitWorktreeRemove)]
    public void Worktree_tools_are_narrow_rule_tools_and_do_not_refresh_the_workspace(string tool)
    {
        Assert.True(ApprovalHandlerAdapter.IsNarrowRuleTool(tool));

        // Unlike git_create_branch, they change no file of the current working tree: the loaded solution stays valid.
        var ws = new FakeWorkspace();
        var sut = new WorkspaceInvalidator(ws);
        sut.OnToolStarted("1", new Dictionary<string, object?> { ["name"] = "feat" });
        Assert.False(sut.OnToolCompleted("1", tool));
        Assert.Equal(0, ws.Invalidations);
    }

    /// <summary>The whole chain in the real container: tool, mediator, validation, git service, and Ass:WorktreesDirectory from appsettings.json.</summary>
    [Fact]
    public async Task In_the_composed_application_the_tools_create_list_and_remove_a_worktree_in_the_configured_directory()
    {
        await using var app = new TestComposition();
        var trees = Path.Combine(Path.GetTempPath(), "ass-cli-trees-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(Path.Combine(app.Root, "prog", "appsettings.json"),
                """{"Ass":{"Provider":"openai","Model":"m1","ApiKey":"keep","WorktreesDirectory":""" + System.Text.Json.JsonSerializer.Serialize(trees) + "}}");
            app.Write("a.txt", "one\n");
            Assert.True((await app.Get<IGitService>().InitAsync(default)).IsSuccess);
            var tools = app.Services.GetServices<AITool>().ToDictionary(t => t.Name);

            async Task<string> Call(string name, params (string Key, object? Value)[] args)
            {
                var a = new AIFunctionArguments();
                foreach (var (k, v) in args) a[k] = v;
                return (await ((AIFunction)tools[name]).InvokeAsync(a))?.ToString() ?? "";
            }

            var added = await Call(ToolNames.GitWorktreeAdd, ("name", "feat"));
            var path = Path.Combine(trees, "feat");
            Assert.Contains($"Created worktree 'feat' at {path} on the new branch 'feat' (from HEAD).", added);
            Assert.Contains($"ass {path}", added);
            Assert.Contains("cannot be read or edited from this session", added);
            Assert.True(File.Exists(Path.Combine(path, "a.txt")));

            // What the tool result says is true: the file tools refuse the path.
            Assert.StartsWith("ERROR [path.outside_root]", await Call(ToolNames.ReadFile, ("path", Path.Combine(path, "a.txt"))));

            Assert.Contains($"{path} | branch feat | managed by Ass as 'feat'", await Call(ToolNames.GitWorktreeList));
            Assert.StartsWith("ERROR [validation.invalid]", await Call(ToolNames.GitWorktreeAdd, ("name", "../escape")));
            Assert.StartsWith("ERROR [git.worktree_exists]", await Call(ToolNames.GitWorktreeAdd, ("name", "feat")));

            File.WriteAllText(Path.Combine(path, "wip.txt"), "x");
            Assert.StartsWith("ERROR [git.worktree_dirty]", await Call(ToolNames.GitWorktreeRemove, ("name", "feat")));
            Assert.Equal($"Removed worktree 'feat' ({path}). The branch 'feat' was kept.", await Call(ToolNames.GitWorktreeRemove, ("name", "feat"), ("discard_changes", true)));
            Assert.False(Directory.Exists(path));
            Assert.Single((await app.Get<IMediator>().Send(new ListGitWorktreesQuery())).Value.Worktrees);
        }
        finally
        {
            try { Directory.Delete(trees, true); } catch (IOException) { }
        }
    }
}

using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Cli.Tests.App;

/// <summary>delegate_edits and apply_delegated_edits in the real container: real git worktrees and builds, only the model is scripted.</summary>
public class EditAgentsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Plays one script per task (the first line of the user message names it). Each step sees the conversation so far.</summary>
    private sealed class ScriptedAgents(Dictionary<string, Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<AIContent>>[]> scripts) : IChatClient
    {
        public Dictionary<string, List<ChatOptions?>> Options { get; } = scripts.Keys.ToDictionary(k => k, _ => new List<ChatOptions?>());
        public Dictionary<string, string> System { get; } = [];
        public Dictionary<string, string> User { get; } = [];

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            var task = list.First(m => m.Role == ChatRole.User).Text.Split('\n')[0];
            int step;
            lock (Options) { step = Options[task].Count; Options[task].Add(options); System[task] = list[0].Text; User[task] = list.First(m => m.Role == ChatRole.User).Text; }
            await Task.Yield();
            return new(new ChatMessage(ChatRole.Assistant, [await scripts[task][step](list, ct)])) { Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 } };
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<AIContent>> Say(string text) => (_, _) => Task.FromResult<AIContent>(new TextContent(text));
    private static Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<AIContent>> Do(string tool, params (string, object?)[] args) => (_, _) =>
        Task.FromResult<AIContent>(new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, args.ToDictionary(a => a.Item1, a => a.Item2)));
    /// <summary>Answers with the results of all tool calls so far.</summary>
    private static Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<AIContent>> Report() => (m, _) =>
        Task.FromResult<AIContent>(new TextContent(string.Join("\n--\n", m.SelectMany(x => x.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()))));

    private static async Task<TestComposition> NewAppAsync()
    {
        var app = new TestComposition();
        app.Write(".gitignore", "bin/\nobj/\nprog/\ndata/\n");
        app.Write("ASS.md", "Use tabs, always.\n");
        app.Write("a.txt", "one\ntwo\nthree\n");
        Assert.True((await app.Get<IGitService>().InitAsync(default)).IsSuccess);
        return app;
    }

    private static async Task<string> Call(TestComposition app, string name, string json, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(json);
        var args = new AIFunctionArguments(doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone()));
        return (await ((AIFunction)app.Services.GetServices<AITool>().Single(t => t.Name == name)).InvokeAsync(args, ct))!.ToString()!;
    }

    private static ScriptedAgents Use(TestComposition app, Dictionary<string, Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<AIContent>>[]> scripts)
    {
        var client = new ScriptedAgents(scripts);
        app.Get<SubAgentHost>().Client = client;
        return client;
    }

    private static string[] Ids(string text) => System.Text.RegularExpressions.Regex.Matches(text, @"change_id: (\S+)").Select(m => m.Groups[1].Value).ToArray();

    private static void NoWorktreeLeft(TestComposition app)
    {
        var dir = Path.Combine(app.Root, ".ass/state/worktrees");
        Assert.True(!Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any());
    }

    [Fact]
    public async Task Agents_edit_side_by_side_and_the_workspace_changes_only_when_applied_and_can_be_undone()
    {
        await using var app = await NewAppAsync();
        // Each agent waits until the other one has started: this can only finish when both run at the same time.
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously), second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<AIContent>> Meet(TaskCompletionSource mine, TaskCompletionSource other) => async (m, ct) =>
        {
            mine.TrySetResult();
            await other.Task.WaitAsync(Patience, ct);
            return await Do(ToolNames.ReadFile, ("path", "a.txt"))(m, ct);
        };
        var client = Use(app, new()
        {
            ["first"] = [Meet(first, second), Do(ToolNames.EditFile, ("path", "a.txt"), ("old_text", "one"), ("new_text", "ONE")), Do(ToolNames.ReadFile, ("path", "b.txt")), Report()],
            ["second"] = [Meet(second, first), Do(ToolNames.WriteFile, ("path", "b.txt"), ("content", "b\n")), Say("wrote b")],
        });

        var text = await Call(app, "delegate_edits", """{"tasks":[{"task":"first","context":"c"},{"task":"second","instructions":"You write files."}]}""");

        Assert.StartsWith("=== 1. first ===\n", text);
        Assert.Contains("ERROR [file.not_found]", text);   // the first agent does not see the file of the second
        Assert.Contains("  M a.txt +1 -1", text);
        Assert.Contains("=== 2. second ===\nwrote b", text);
        Assert.Contains("  A b.txt +1 -0", text);
        Assert.Equal("one\ntwo\nthree\n", File.ReadAllText(Path.Combine(app.Root, "a.txt")));
        Assert.False(File.Exists(Path.Combine(app.Root, "b.txt")));
        Assert.Empty((await app.Get<ICheckpointService>().ListAsync(default)).Value);   // the edits in the copies took none: /undo belongs to the workspace
        NoWorktreeLeft(app);
        Assert.Equal(7, app.Get<SubAgentHost>().Usage.Take().Calls);

        Assert.Contains("Use tabs, always.", client.System["first"]);
        Assert.Contains("# Your role\nYou write files.", client.System["second"].ReplaceLineEndings("\n"));
        var offered = client.Options["first"][0]!.Tools!.Select(t => t.Name).ToList();
        Assert.Contains(ToolNames.BuildProject, offered);
        Assert.Empty(offered.Intersect([ToolNames.RunShell, ToolNames.ShellStart, ToolNames.GitCommit, ToolNames.GitCreateBranch, ToolNames.NuGetAdd, ..ToolNames.DelegateAll]));

        var ids = Ids(text);
        var preview = await app.Get<IApprovalPreviewProvider>().GetDiffAsync("apply_delegated_edits", new Dictionary<string, object?> { ["change_ids"] = ids }, default);
        Assert.Contains("-one\n+ONE", preview);
        Assert.Contains("+b\n", preview);
        app.Get<Ass.Application.Common.ITurnContext>().BeginTurn();
        Assert.Equal("Applied. Changed files: a.txt, b.txt", await Call(app, "apply_delegated_edits", JsonSerializer.Serialize(new { change_ids = ids })));
        Assert.Equal("ONE\ntwo\nthree\n", File.ReadAllText(Path.Combine(app.Root, "a.txt")));

        var checkpoints = app.Get<ICheckpointService>();
        Assert.True((await checkpoints.RestoreAsync((await checkpoints.ListAsync(default)).Value[0].Id, default)).IsSuccess);
        Assert.Equal("one\ntwo\nthree\n", File.ReadAllText(Path.Combine(app.Root, "a.txt")));
        Assert.False(File.Exists(Path.Combine(app.Root, "b.txt")));
    }

    [Fact]
    public async Task An_agent_builds_its_copy_and_sees_its_own_edits_in_the_loaded_solution()
    {
        await using var app = await NewAppAsync();
        app.Write("Lib/Lib.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        app.Write("Lib/A.cs", "namespace Lib; public class A { public int X() => 1; }\n");
        Use(app, new()
        {
            ["t"] = [
                Do(ToolNames.BuildProject, ("project", "Lib/Lib.csproj")),
                Do(ToolNames.GetDiagnostics, ("path", "Lib/A.cs")),
                Do(ToolNames.EditFile, ("path", "Lib/A.cs"), ("old_text", "=> 1"), ("new_text", "=> missing")),
                Do(ToolNames.GetDiagnostics, ("path", "Lib/A.cs")),
                Do(ToolNames.EditFile, ("path", "Lib/A.cs"), ("old_text", "=> missing"), ("new_text", "=> 2")),
                Do(ToolNames.BuildProject, ("project", "Lib/Lib.csproj")),
                Report()],
        });

        var text = await Call(app, "delegate_edits", """{"tasks":[{"task":"t"}]}""");

        var results = text.Split("\n--\n");
        Assert.Contains("Build succeeded", results[0]);
        Assert.DoesNotContain("CS0103", results[1]);
        Assert.Contains("CS0103", results[3]);
        Assert.Contains("Build succeeded", results[5]);
        Assert.Contains("(1 file(s); not in the workspace", text);   // bin/ and obj/ are not part of it
        Assert.Contains("  M Lib/A.cs +1 -1", text);
        Assert.False(Directory.Exists(Path.Combine(app.Root, "Lib/obj")));
        NoWorktreeLeft(app);
    }

    [Fact]
    public async Task Work_of_an_agent_that_failed_is_kept_and_marked_and_a_failure_without_changes_is_an_error()
    {
        await using var app = await NewAppAsync();
        Use(app, new()
        {
            ["breaks"] = [Do(ToolNames.WriteFile, ("path", "b.txt"), ("content", "half")), (_, _) => throw new InvalidOperationException("boom")],
            ["nothing"] = [(_, _) => throw new InvalidOperationException("bang")],
            ["looks"] = [Say("nothing to do")],
        });

        var text = await Call(app, "delegate_edits", """{"tasks":[{"task":"breaks"},{"task":"nothing"},{"task":"looks"},{"task":"x","effort":"endless"}]}""");
        Assert.Contains("=== 1. breaks ===\nERROR [delegate.failed]: boom\nchange_id: ", text);
        Assert.Contains("unfinished work", text);
        Assert.Contains("=== 2. nothing ===\nERROR [delegate.failed]: bang\nNo files were changed.", text);
        Assert.Contains("=== 3. looks ===\nnothing to do", text);
        Assert.Contains("=== 4. x ===\nERROR [delegate.failed]: unknown effort", text);
        Assert.Single(Ids(text));

        Use(app, new() { ["nothing"] = [(_, _) => throw new InvalidOperationException("bang")] });
        Assert.StartsWith("ERROR [delegate.failed]: no task was completed.", await Call(app, "delegate_edits", """{"tasks":[{"task":"nothing"}]}"""));
        NoWorktreeLeft(app);
    }

    [Fact]
    public async Task Cancelling_removes_the_copies_and_keeps_the_workspace()
    {
        await using var app = await NewAppAsync();
        using var cts = new CancellationTokenSource();
        Use(app, new()
        {
            ["t"] = [Do(ToolNames.WriteFile, ("path", "b.txt"), ("content", "b")), async (_, ct) => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); return new TextContent(""); }],
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(app, "delegate_edits", """{"tasks":[{"task":"t"}]}""", cts.Token).WaitAsync(Patience));
        NoWorktreeLeft(app);
        Assert.False(File.Exists(Path.Combine(app.Root, "b.txt")));
    }

    [Fact]
    public async Task An_agent_cannot_leave_its_copy_or_touch_git()
    {
        await using var app = await NewAppAsync();
        Use(app, new()
        {
            ["t"] = [
                Do(ToolNames.WriteFile, ("path", Path.Combine(app.Root, "a.txt")), ("content", "x")),
                Do(ToolNames.WriteFile, ("path", "../../../../a.txt"), ("content", "x")),
                Do(ToolNames.WriteFile, ("path", ".git"), ("content", "gitdir: /tmp")),
                Report()],
        });
        var text = await Call(app, "delegate_edits", """{"tasks":[{"task":"t"}]}""");
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(text, @"ERROR \[path\.").Count);
        Assert.Contains("No files were changed.", text);
        Assert.Equal("one\ntwo\nthree\n", File.ReadAllText(Path.Combine(app.Root, "a.txt")));
    }

    [Fact]
    public async Task The_user_is_asked_before_the_start_and_sees_the_tasks()
    {
        await using var app = await NewAppAsync();
        Assert.IsType<ApprovalRequiredAIFunction>(app.Services.GetServices<AITool>().Single(t => t.Name == "delegate_edits"));
        Assert.IsType<ApprovalRequiredAIFunction>(app.Services.GetServices<AITool>().Single(t => t.Name == "apply_delegated_edits"));
        using var doc = JsonDocument.Parse("""[{"task":"Add a cache","context":"in Lib"},{"task":"Write docs","instructions":"Technical writer"}]""");
        var preview = await app.Get<IApprovalPreviewProvider>().GetDiffAsync("delegate_edits", new Dictionary<string, object?> { ["tasks"] = doc.RootElement }, default);
        Assert.StartsWith("Starts 2 agent(s), each in its own copy of the repository.", preview);
        Assert.Contains("1. Add a cache\n\nContext from the calling agent:\nin Lib", preview);
        Assert.Contains("Role:\nTechnical writer", preview);
    }

    [Fact]
    public async Task Unfinished_work_outlives_the_program_and_another_agent_goes_on_from_it()
    {
        await using var app = await NewAppAsync();
        Use(app, new() { ["half"] = [Do(ToolNames.WriteFile, ("path", "b.txt"), ("content", "half\n")), (_, _) => throw new InvalidOperationException("HTTP 402")] });
        var first = await Call(app, "delegate_edits", """{"tasks":[{"task":"half"}]}""");
        Assert.Contains("unfinished work: continue_change goes on from it", first);
        var id = Assert.Single(Ids(first));

        // A new container over the same directory is what the next start of the program sees.
        await using var next = app.Restart();
        var client = Use(next, new()
        {
            ["rest"] = [Do(ToolNames.ReadFile, ("path", "b.txt")), Do(ToolNames.EditFile, ("path", "b.txt"), ("old_text", "half"), ("new_text", "whole")), Report()],
        });
        var args = JsonSerializer.Serialize(new { tasks = new[] { new { task = "rest", continue_change = id } } });
        using var doc = JsonDocument.Parse(args);
        Assert.Contains($"Goes on from the unfinished change {id}.",
            await next.Get<IApprovalPreviewProvider>().GetDiffAsync("delegate_edits", new Dictionary<string, object?> { ["tasks"] = doc.RootElement.GetProperty("tasks") }, default));
        var second = await Call(next, "delegate_edits", args);

        Assert.Contains("half", second);
        Assert.Contains("already contains the unfinished work", client.User["rest"]);
        Assert.Contains("A b.txt +1 -0", second);
        next.Get<Ass.Application.Common.ITurnContext>().BeginTurn();
        Assert.StartsWith("ERROR [worktree.unknown_change]", await Call(next, "apply_delegated_edits", JsonSerializer.Serialize(new { change_ids = new[] { id } })));
        Assert.StartsWith("Applied.", await Call(next, "apply_delegated_edits", JsonSerializer.Serialize(new { change_ids = Ids(second) })));
        Assert.Equal("whole\n", File.ReadAllText(Path.Combine(app.Root, "b.txt")));
    }
}

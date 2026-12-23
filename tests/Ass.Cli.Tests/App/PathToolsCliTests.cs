using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Cli.Adapters;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Cli.Tests.App;

public class PathToolsCliTests
{
    /// <summary>The whole chain in the real container: tool, mediator, checkpoint, file system, and the restore behind /undo.</summary>
    [Fact]
    public async Task A_move_and_a_recursive_delete_can_be_undone()
    {
        await using var app = new TestComposition();
        app.Write("src/a.txt", "one\n");
        app.Write("src/sub/b.txt", "two\n");
        Assert.True((await app.Get<IGitService>().InitAsync(default)).IsSuccess);
        app.Write("untracked.txt", "three\n");
        var tools = app.Services.GetServices<AITool>().ToDictionary(t => t.Name);
        async Task<string> Call(string name, params (string Key, object? Value)[] args) =>
            (await ((AIFunction)tools[name]).InvokeAsync(new AIFunctionArguments(args.ToDictionary(a => a.Key, a => a.Value))))!.ToString()!;

        Assert.Equal("Moved file untracked.txt to docs/moved.txt.", await Call(ToolNames.MovePath, ("source", "untracked.txt"), ("destination", "docs/moved.txt")));
        Assert.StartsWith("Deleted directory src (2 files", await Call(ToolNames.DeletePath, ("path", "src"), ("recursive", true)));
        var root = app.Get<IWorkspaceRoot>().RootPath;
        Assert.False(Directory.Exists(Path.Combine(root, "src")));

        var checkpoints = app.Get<ICheckpointService>();
        var newest = (await checkpoints.ListAsync(default)).Value[0];
        Assert.True((await checkpoints.RestoreAsync(newest.Id, default)).IsSuccess);
        Assert.Equal("two\n", File.ReadAllText(Path.Combine(root, "src/sub/b.txt")));
        Assert.Equal("three\n", File.ReadAllText(Path.Combine(root, "untracked.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, "docs")));
    }

    [Fact]
    public async Task A_batch_deletion_can_be_undone()
    {
        await using var app = new TestComposition();
        app.Write("a.txt", "one\n");
        app.Write("src/sub/b.txt", "two\n");
        Assert.True((await app.Get<IGitService>().InitAsync(default)).IsSuccess);
        var tool = (AIFunction)app.Services.GetServices<AITool>().Single(t => t.Name == ToolNames.DeletePaths);
        var root = app.Get<IWorkspaceRoot>().RootPath;

        var text = (await tool.InvokeAsync(new AIFunctionArguments { ["paths"] = new[] { "a.txt", "src" }, ["recursive"] = true }))!.ToString();
        Assert.Equal("Deleted 2 entries (2 files, 8 B).", text);
        Assert.False(File.Exists(Path.Combine(root, "a.txt")) || Directory.Exists(Path.Combine(root, "src")));

        var checkpoints = app.Get<ICheckpointService>();
        Assert.True((await checkpoints.RestoreAsync((await checkpoints.ListAsync(default)).Value[0].Id, default)).IsSuccess);
        Assert.Equal("one\n", File.ReadAllText(Path.Combine(root, "a.txt")));
        Assert.Equal("two\n", File.ReadAllText(Path.Combine(root, "src/sub/b.txt")));
    }

    [Fact]
    public void Only_deletion_is_limited_to_exact_arguments()
    {
        Assert.True(ApprovalHandlerAdapter.IsNarrowRuleTool(ToolNames.DeletePath));
        Assert.True(ApprovalHandlerAdapter.IsNarrowRuleTool(ToolNames.DeletePaths));
        Assert.False(ApprovalHandlerAdapter.IsNarrowRuleTool(ToolNames.MovePath));
    }
}

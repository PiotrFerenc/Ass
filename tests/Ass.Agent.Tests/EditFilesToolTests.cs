using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class EditFilesToolTests
{
    private const string TwoEdits = """{"edits":[{"path":"a.txt","old_text":"one","new_text":"1"},{"path":"b.txt","old_text":"two","new_text":"2","replace_all":true}]}""";

    private static Dictionary<string, object?> Json(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());

    [Fact]
    public async Task The_approval_shows_every_diff_and_the_call_edits_every_file_under_one_checkpoint()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "a.txt"), "one");
        File.WriteAllText(Path.Combine(host.Dir.Path, "b.txt"), "two");
        var p = (IApprovalPreviewProvider)host.Services.GetService(typeof(IApprovalPreviewProvider))!;
        Assert.Equal("--- a.txt\n+++ a.txt\n-one\n+1\n--- b.txt\n+++ b.txt\n-two\n+2", await p.GetDiffAsync("edit_files", Json(TwoEdits), default));
        Assert.Null(await p.GetDiffAsync("edit_files", Json("""{"edits":"x"}"""), default));

        var text = await host.Call("edit_files", Json(TwoEdits).Select(a => (a.Key, a.Value)).ToArray());
        Assert.StartsWith("Edited 2 files with 2 edits:\n  a.txt (+1 -1)\n  b.txt (+1 -1)\n--- a.txt", text);   // replace_all adds the diff
        Assert.Equal("12", File.ReadAllText(Path.Combine(host.Dir.Path, "a.txt")) + File.ReadAllText(Path.Combine(host.Dir.Path, "b.txt")));
        Assert.Equal(1, host.Checkpoints.Created);
        Assert.True(host.Tools.Single(t => t.Name == "edit_files") is ApprovalRequiredAIFunction);
    }

    private sealed class Root : IWorkspaceRoot
    {
        public string RootPath => "/ws";
        public Result<string> Resolve(string p) => Path.GetFullPath(Path.Combine("/ws", p));
        public string ToRelative(string abs) => Path.GetRelativePath("/ws", abs).Replace('\\', '/');
    }

    [Theory]
    [InlineData("""{"edits":[{"path":".ass/plans/a.md","old_text":"a","new_text":"b"}]}""", true)]
    [InlineData("""{"edits":[{"path":".ass/plans/a.md","old_text":"a","new_text":"b"},{"path":"src/A.cs","old_text":"a","new_text":"b"}]}""", false)]
    [InlineData("""{"edits":[]}""", false)]
    [InlineData("""{"edits":[{"old_text":"a","new_text":"b"}]}""", false)]
    [InlineData("""{"edits":[{"path":".ass/plans/a.md","old_text":"a","new_text":"b"},{"old_text":"a","new_text":"b"}]}""", false)]
    [InlineData("""{"path":".ass/plans/a.md"}""", false)]
    public void Plan_mode_allows_it_only_when_every_file_is_a_planning_file(string json, bool allowed) =>
        Assert.Equal(allowed, new PlanModeGuard(new Root()).Reject("edit_files", Json(json)) is null);

    [Theory]
    [InlineData("Edited 2 files with 2 edits:", 1)]
    [InlineData("ERROR [edit.batch_refused]: no", 0)]
    public void An_earlier_read_of_an_edited_file_is_superseded(string result, int pruned)
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, [new FunctionCallContent("1", "read_file", new Dictionary<string, object?> { ["path"] = "./b.txt" })]),
            new(ChatRole.Tool, [new FunctionResultContent("1", new string('x', 20_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("2", "edit_files", Json(TwoEdits))]),
            new(ChatRole.Tool, [new FunctionResultContent("2", result)]),
            new(ChatRole.User, "next"),
        ];
        Assert.Equal(pruned, HistoryPruner.Prune(history, new() { TriggerChars = 10_000, MinBatchChars = 10_000, KeepRecentTurns = 1 }).Results);
    }
}

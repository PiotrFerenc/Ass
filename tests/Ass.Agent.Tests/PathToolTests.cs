using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

internal sealed class FakePathOperations : IPathOperations
{
    public List<string> Calls { get; } = [];
    public Error? Fail { get; set; }
    public Func<PathOperation, PathChange> Change { get; set; } = o => new(o.Kind, o.Source, o.Destination, false, 1, 3, o.Overwrite, 0, []);

    private Task<Result<PathChange>> Run(string call, PathOperation o)
    {
        Calls.Add($"{call} {o}");
        return Task.FromResult(Fail is null ? Result<PathChange>.Ok(Change(o)) : Result<PathChange>.Fail(Fail));
    }

    public Task<Result<PathChange>> PreviewAsync(PathOperation operation, CancellationToken ct) => Run("preview", operation);
    public DirectoryListing Listing { get; set; } = new(".", [], 0);
    public Task<Result<DirectoryListing>> ListAsync(string? path, CancellationToken ct) => Task.FromResult(Result<DirectoryListing>.Ok(Listing));
    public Task<Result<PathChange>> ApplyAsync(PathOperation operation, CancellationToken ct) => Run("apply", operation);

    public int BatchNotInCheckpoint { get; set; }
    private Task<Result<PathBatchChange>> RunBatch(string call, IReadOnlyList<PathOperation> operations)
    {
        foreach (var o in operations) Calls.Add($"{call} {o}");
        return Task.FromResult(Fail is null ? Result<PathBatchChange>.Ok(new(operations.Select(Change).ToList(), BatchNotInCheckpoint)) : Result<PathBatchChange>.Fail(Fail));
    }
    public Task<Result<PathBatchChange>> PreviewBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct) => RunBatch("preview", operations);
    public Task<Result<PathBatchChange>> ApplyBatchAsync(IReadOnlyList<PathOperation> operations, CancellationToken ct) => RunBatch("apply", operations);
}

public class PathToolTests
{
    private static Dictionary<string, object?> Json(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());

    [Fact]
    public async Task Tools_pass_their_arguments_on_and_answer_in_one_line()
    {
        using var host = new ToolHost();
        Assert.Equal("Copied file a to b (replaced the existing file).", await host.Call("copy_path", ("source", "a"), ("destination", "b"), ("overwrite", true)));
        Assert.Equal("Moved file a to b.", await host.Call("move_path", ("source", "a"), ("destination", "b")));
        host.Paths.Change = o => new(o.Kind, o.Source, null, true, 2, 2048, false, 0, ["d/x", "d/y"]);
        Assert.Equal("Deleted directory d (2 files, 2 KB).", await host.Call("delete_path", ("path", "d"), ("recursive", true)));
        Assert.Equal(new PathOperation(PathOperationKind.Copy, "a", "b", Overwrite: true).ToString(), host.Paths.Calls[0]["apply ".Length..]);
        Assert.Equal(new PathOperation(PathOperationKind.Delete, "d", Recursive: true).ToString(), host.Paths.Calls[2]["apply ".Length..]);

        host.Paths.Fail = Error.Of("file.exists", "'b' already exists.");
        Assert.Equal("ERROR [file.exists]: 'b' already exists.", await host.Call("move_path", ("source", "a"), ("destination", "b")));
    }

    [Fact]
    public async Task Directories_are_listed_and_created()
    {
        using var host = new ToolHost();
        Assert.Equal(". (0 entries)\nEmpty directory.", (await host.Call("list_directory")).ReplaceLineEndings("\n"));
        host.Paths.Listing = new("src", [new("Sub", true, null, true, false, null), new("bin", true, null, false, true, null), new("a.cs", false, 1536, false, false, null), new("l", false, null, false, false, "a.cs")], 5);
        Assert.Equal("src (5 entries)\nSub/  (empty)\nbin/  (ignored)\na.cs  1.5 KB\nl -> a.cs\n[1 more entries not shown]", (await host.Call("list_directory", ("path", "src"))).ReplaceLineEndings("\n"));
        Assert.Equal("Created directory x.", await host.Call("create_directory", ("path", "x")));
        var p = (IApprovalPreviewProvider)host.Services.GetService(typeof(IApprovalPreviewProvider))!;
        Assert.Equal("Create directory x", await p.GetDiffAsync("create_directory", Json("""{"path":"x"}"""), default));
        Assert.False(host.Tools.Single(t => t.Name == "list_directory") is ApprovalRequiredAIFunction);
        Assert.True(host.Tools.Single(t => t.Name == "create_directory") is ApprovalRequiredAIFunction);
    }

    [Fact]
    public async Task The_approval_preview_lists_files_and_warns_about_what_undo_cannot_restore()
    {
        using var host = new ToolHost();
        var p = (IApprovalPreviewProvider)host.Services.GetService(typeof(IApprovalPreviewProvider))!;
        host.Paths.Change = o => new(o.Kind, o.Source, o.Destination, true, 3, 10, false, 1, ["d/x", "d/y"]);
        Assert.Equal("Delete directory d (3 files, 10 B)\nWARNING: 1 of the affected files are ignored by git; /undo cannot restore them.\n  d/x\n  d/y\n  ... and 1 more files",
            await p.GetDiffAsync("delete_path", Json("""{"path":"d","recursive":true}"""), default));
        Assert.StartsWith("Move directory a (3 files, 10 B)\n  to b", await p.GetDiffAsync("move_path", Json("""{"source":"a","destination":"b"}"""), default));
        Assert.All(host.Paths.Calls, c => Assert.StartsWith("preview ", c));
        Assert.Contains("Recursive = True", host.Paths.Calls[0]);
        Assert.StartsWith("ERROR [validation.invalid]", await p.GetDiffAsync("copy_path", Json("""{"source":"a"}"""), default));
        Assert.Null(await p.GetDiffAsync("delete_path", null, default));
    }

    [Theory]
    [InlineData("delete_paths", """{"paths":["a","b"],"recursive":true}""", "Deleted 2 entries (2 files, 6 B).",
        "Delete 2 entries (2 files, 6 B)\nWARNING: 1 of the affected files are ignored by git; /undo cannot restore them.\n  file a\n  file b")]
    [InlineData("move_paths", """{"items":[{"source":"a","destination":"c"},{"source":"b","destination":"d"}]}""", "Moved 2 entries (2 files, 6 B).",
        "Move 2 entries (2 files, 6 B)\nWARNING: 1 of the affected files are ignored by git; /undo cannot restore them.\n  file a to c\n  file b to d")]
    [InlineData("copy_paths", """{"items":[{"Source":"a","Destination":"c"}],"overwrite":true}""", "Copied 1 entry (1 file, 3 B); 1 existing files were replaced.",
        "Copy 1 entry (1 file, 3 B)\nWARNING: 1 of the affected files are ignored by git; /undo cannot restore them.\n  file a to c  (existing file is REPLACED)")]
    public async Task A_batch_shows_every_entry_for_approval_and_then_does_exactly_that(string tool, string json, string result, string preview)
    {
        using var host = new ToolHost();
        host.Paths.BatchNotInCheckpoint = 1;
        var p = (IApprovalPreviewProvider)host.Services.GetService(typeof(IApprovalPreviewProvider))!;
        Assert.Equal(preview, await p.GetDiffAsync(tool, Json(json), default));
        var previewed = host.Paths.Calls.Select(c => c["preview ".Length..]).ToList();
        host.Paths.Calls.Clear();

        Assert.Equal(result, await host.Call(tool, Json(json).Select(a => (a.Key, a.Value)).ToArray()));
        Assert.Equal(previewed, host.Paths.Calls.Select(c => c["apply ".Length..]));
        Assert.Equal(1, host.Checkpoints.Created);
        Assert.True(host.Tools.Single(t => t.Name == tool) is ApprovalRequiredAIFunction);
        Assert.Null(await p.GetDiffAsync(tool, Json("""{"paths":5,"items":"x"}"""), default));
    }

    [Theory]
    [InlineData("delete_paths", """{"paths":["x","./src/A.cs"]}""", "Deleted 2 entries (2 files, 6 B).", true)]
    [InlineData("move_paths", """{"items":[{"source":"src/A.cs","destination":"y"}]}""", "Moved 1 entry (1 file, 3 B).", true)]
    [InlineData("copy_paths", """{"items":[{"source":"x","destination":"src/A.cs"}]}""", "Copied 1 entry (1 file, 3 B).", true)]
    [InlineData("copy_paths", """{"items":[{"source":"src/A.cs","destination":"y"}]}""", "Copied 1 entry (1 file, 3 B).", false)]
    [InlineData("delete_paths", """{"paths":["src/A.cs"]}""", "ERROR [path.batch_refused]: no", false)]
    public void An_earlier_read_is_superseded_by_a_batch(string tool, string json, string result, bool superseded)
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, [new FunctionCallContent("1", "read_file", new Dictionary<string, object?> { ["path"] = "src/A.cs" })]),
            new(ChatRole.Tool, [new FunctionResultContent("1", new string('x', 20_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("2", tool, Json(json))]),
            new(ChatRole.Tool, [new FunctionResultContent("2", result)]),
            new(ChatRole.User, "next"),
        ];
        var pruned = HistoryPruner.Prune(history, new() { TriggerChars = 10_000, MinBatchChars = 10_000, KeepRecentTurns = 1 });
        Assert.Equal(superseded ? 1 : 0, pruned.Results);
    }

    [Fact]
    public void Always_allowing_a_deletion_covers_only_that_exact_call()
    {
        const ApprovalDecision always = ApprovalDecision.AlwaysApproveTool;
        Assert.Equal(ApprovalDecision.AlwaysApproveToolWithArguments, StandingApproval.Narrow(always, "delete_path"));
        Assert.Equal(ApprovalDecision.AlwaysApproveToolWithArguments, StandingApproval.Narrow(always, "delete_paths"));
        Assert.Equal(always, StandingApproval.Narrow(always, "move_path"));
    }

    [Theory]
    [InlineData("delete_path", "Deleted file src/A.cs.", "path", true)]
    [InlineData("move_path", "Moved file src/A.cs to B.cs.", "source", true)]
    [InlineData("move_path", "Moved file B.cs to src/A.cs.", "destination", true)]
    [InlineData("copy_path", "Copied file B.cs to src/A.cs.", "destination", true)]
    [InlineData("copy_path", "Copied file src/A.cs to B.cs.", "source", false)]
    [InlineData("delete_path", "ERROR [file.not_found]: no", "path", false)]
    public void An_earlier_read_is_superseded_when_the_file_changed(string tool, string result, string argument, bool superseded)
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, [new FunctionCallContent("1", "read_file", new Dictionary<string, object?> { ["path"] = "src/A.cs" })]),
            new(ChatRole.Tool, [new FunctionResultContent("1", new string('x', 20_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("2", tool, new Dictionary<string, object?> { [argument] = "src/A.cs" })]),
            new(ChatRole.Tool, [new FunctionResultContent("2", result)]),
            new(ChatRole.User, "next"),
        ];
        var pruned = HistoryPruner.Prune(history, new() { TriggerChars = 10_000, MinBatchChars = 10_000, KeepRecentTurns = 1 });
        Assert.Equal(superseded ? 1 : 0, pruned.Results);
    }
}

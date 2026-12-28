using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class GrepAndReadFilesToolTests
{
    // ---- grep ----

    private static GrepResult Result(int projects, int files, int perFile, string text = "hit", string? stoppedAt = null) => new(
        [.. from p in Enumerable.Range(0, projects) from f in Enumerable.Range(0, files) from l in Enumerable.Range(1, perFile) select new GrepMatch($"p{p:00}/f{f:00}.cs", l, text)],
        [.. from p in Enumerable.Range(0, projects) from f in Enumerable.Range(0, files) select new GrepFile($"p{p:00}/f{f:00}.cs", perFile, $"p{p:00}")], stoppedAt);

    [Fact]
    public void A_result_that_does_not_fit_starts_with_totals_and_distribution_and_shows_a_sample_of_every_file()
    {
        var text = ToolOutput.Grep(Result(4, 5, 60));
        Assert.StartsWith("1200 matches in 20 files. Too many to show: below is a sample of ", text);
        Assert.Contains("\n  p03: 300 matches in 5 files\n", text[..1000]);
        Assert.InRange(text.Length, ToolOutput.MaxChars - 200, ToolOutput.MaxChars);
        Assert.DoesNotContain("raise max_results", text);      // the output is what is full
        foreach (var f in Result(4, 5, 60).Files) Assert.Contains($"\n{f.Path}:1: hit", text);
    }

    [Fact]
    public void When_only_max_results_was_the_limit_raising_it_is_suggested()
    {
        var all = Result(2, 1, 3);
        var text = ToolOutput.Grep(all with { Matches = [all.Matches[0], all.Matches[3]] });
        Assert.Equal("""
            6 matches in 2 files. Too many to show: below is a sample of 2, spread over projects and files.
            By project directory (outside of projects: top directory):
              p00: 3 matches in 1 file
              p01: 3 matches in 1 file
            Narrow the search with a stricter pattern or glob, or list the files with files_only, or raise max_results.

            p00/f00.cs:1: hit
            p01/f00.cs:1: hit
            """.ReplaceLineEndings("\n"), text);
    }

    [Fact]
    public void Long_lines_and_many_long_project_names_leave_room_for_the_sample_and_the_overview_survives_the_sub_agent_limit()
    {
        var r = new GrepResult([.. Enumerable.Range(0, 40).Select(i => new GrepMatch($"{new string('d', 150)}{i:00}/f.cs", 1, new string('x', 2000)))],
            [.. Enumerable.Range(0, 40).Select(i => new GrepFile($"{new string('d', 150)}{i:00}/f.cs", 1, $"{new string('d', 150)}{i:00}"))]);
        var text = ToolOutput.Grep(r);
        Assert.True(text.Length <= ToolOutput.MaxChars);
        Assert.Contains("  25 more: 25 matches\n", text);
        Assert.InRange(text.IndexOf("\n\n", StringComparison.Ordinal), 1, 6_000);
        Assert.Contains("/f.cs:1: xxx", text);
    }

    [Fact]
    public void An_incomplete_count_is_reported_as_a_lower_bound()
    {
        Assert.StartsWith("At least 2 matches in 2 files (counting stopped at p01/f00.cs; files after it in path order are not included).", ToolOutput.Grep(Result(2, 1, 1, stoppedAt: "p01/f00.cs")));
        Assert.StartsWith("At least 2 matches in 2 files (counting", ToolOutput.GrepFiles(Result(2, 1, 1, stoppedAt: "p01/f00.cs"), 200));
    }

    [Fact]
    public void Context_blocks_merge_overlaps_and_mark_the_matches()
    {
        static GrepMatch At(int line, params int[] around) => new("a.cs", line, "", [.. around.Select(n => new GrepLine(n, "  line " + n, n is 3 or 5 or 20))]);
        var r = new GrepResult([At(3, 2, 3, 4), At(5, 4, 5, 6), At(20, 19, 20, 21)], [new GrepFile("a.cs", 3, ".")]);
        Assert.Equal("a.cs\n  2:   line 2\n> 3:   line 3\n  4:   line 4\n> 5:   line 5\n  6:   line 6\n  --\n  19:   line 19\n> 20:   line 20\n  21:   line 21", ToolOutput.Grep(r));
    }

    [Fact]
    public void Files_only_lists_the_counts_highest_first_and_tells_what_is_missing()
    {
        var r = new GrepResult([], [new("a/x.cs", 1, "a"), new("b/y.cs", 7, "b"), new("a/w.cs", 1, "a")]);
        Assert.Equal("9 matches in 3 files:\nb/y.cs: 7\na/w.cs: 1\na/x.cs: 1", ToolOutput.GrepFiles(r, 200));
        Assert.EndsWith("The 1 with the most matches:\nb/y.cs: 7", ToolOutput.GrepFiles(r, 1));
        Assert.Equal("No matches.", ToolOutput.GrepFiles(new GrepResult([], []), 200));
        Assert.InRange(ToolOutput.GrepFiles(Result(40, 90, 1), 5000).Length, ToolOutput.MaxChars - 100, ToolOutput.MaxChars);
    }

    [Fact]
    public async Task The_grep_parameters_reach_the_search()
    {
        using var host = new ToolHost();
        Assert.Equal("1 match in 1 file:\na.cs: 1", await host.Call("grep", ("pattern", "hit"), ("files_only", true), ("context_lines", 2)));
        Assert.Equal(new GrepOptions("hit", ContextLines: 2, FilesOnly: true), ((FakeFileSystem)host.Services.GetRequiredService<IFileSystem>()).LastGrep);
    }

    // ---- read_files ----

    private static (string, object?) Files(string json) => ("files", JsonDocument.Parse(json).RootElement.Clone());

    private static string Lines(int n) => string.Join('\n', Enumerable.Range(1, n).Select(i => $"line {i} {new string('y', 30)}"));

    [Fact]
    public async Task Ranges_and_errors_are_reported_per_entry_without_approval()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "a.txt"), "one\ntwo");
        File.WriteAllText(Path.Combine(host.Dir.Path, "b.txt"), "1\n2\n3\n4");
        var text = await host.Call("read_files", Files("""[{"path":"a.txt"},{"path":"gone.txt"},{"path":"b.txt","offset_line":2,"max_lines":2},null,{"path":"a.txt","offset_line":0}]"""));
        Assert.Equal("""
            === a.txt (2 lines total) ===
            1	one
            2	two

            === gone.txt ===
            ERROR [path.not_found]: No such file: gone.txt

            === b.txt (4 lines total) ===
            2	2
            3	3
            [showing lines 2-3 of 4; continue with offset_line=4]

            === (no path) ===
            ERROR [validation.invalid]: The entry is empty.

            === a.txt ===
            ERROR [validation.invalid]: 'OffsetLine' must be greater than zero.
            """.ReplaceLineEndings("\n"), text);
        Assert.False(host.Tools.Single(t => t.Name == "read_files") is ApprovalRequiredAIFunction);
        Assert.StartsWith("ERROR [file.batch_failed]: ", await host.Call("read_files", Files("""[{"path":"gone.txt"}]""")));
    }

    [Fact]
    public async Task Short_files_leave_their_share_to_long_ones_and_cut_entries_can_be_continued()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "big1.txt"), Lines(1000));
        File.WriteAllText(Path.Combine(host.Dir.Path, "small.txt"), "tiny");
        File.WriteAllText(Path.Combine(host.Dir.Path, "big2.txt"), Lines(1000));
        var text = await host.Call("read_files", Files("""[{"path":"big1.txt"},{"path":"small.txt"},{"path":"big2.txt","offset_line":500}]"""));
        var parts = text.Split("\n\n");
        Assert.InRange(text.Length, ToolOutput.MaxChars - 600, ToolOutput.MaxChars);
        Assert.Equal("=== small.txt (1 lines total) ===\n1\ttiny", parts[1]);
        Assert.InRange(Math.Abs(parts[0].Length - parts[2].Length), 0, 200);
        var next = int.Parse(parts[2].Split("offset_line=")[1].TrimEnd(']'));
        Assert.StartsWith($"{next - 1}\tline {next - 1} ", parts[2].Split('\n')[^2]);
    }

    [Fact]
    public void Twenty_long_entries_stay_within_the_limit_and_each_says_where_to_go_on()
    {
        var asked = Enumerable.Range(0, 20).Select(i => new FileRange($"f{i}.cs")).ToList();
        var text = ToolOutput.Files(asked, asked.Select(a => Result<FileContent>.Ok(new FileContent(a.Path, Lines(500), 500, false))).ToList());
        Assert.True(text.Length <= ToolOutput.MaxChars);
        Assert.Equal(20, text.Split("continue with offset_line=").Length - 1);
    }

    [Theory]
    [InlineData("a.cs", 0)]
    [InlineData("a.cs b.cs", 1)]
    public void An_earlier_read_files_result_is_superseded_when_all_its_files_changed(string edited, int pruned)
    {
        List<ChatMessage> history = [new(ChatRole.User, "go")];
        void Add(string id, string tool, Dictionary<string, object?> args, string result)
        {
            history.Add(new(ChatRole.Assistant, [new FunctionCallContent(id, tool, args)]));
            history.Add(new(ChatRole.Tool, [new FunctionResultContent(id, result)]));
        }
        Add("r", "read_files", new() { ["files"] = Files("""[{"path":"./a.cs"},{"path":"b.cs"},{"path":"b.cs","offset_line":9}]""").Item2 }, new string('x', 20_000));
        foreach (var f in edited.Split(' ')) Add(f, "edit_file", new() { ["path"] = f }, "Edited " + f);
        history.Add(new(ChatRole.User, "next"));
        Assert.Equal(pruned, HistoryPruner.Prune(history, new() { TriggerChars = 10_000, MinBatchChars = 10_000, KeepRecentTurns = 1 }).Results);
    }

    [Fact]
    public void A_repeated_read_files_call_supersedes_the_earlier_one()
    {
        List<ChatMessage> history = [new(ChatRole.User, "go")];
        foreach (var id in new[] { "1", "2" })
        {
            history.Add(new(ChatRole.Assistant, [new FunctionCallContent(id, "read_files", new Dictionary<string, object?> { ["files"] = Files("""[{"path":"a.cs"}]""").Item2 })]));
            history.Add(new(ChatRole.Tool, [new FunctionResultContent(id, new string('x', 20_000))]));
        }
        history.Add(new(ChatRole.User, "next"));
        Assert.Equal(1, HistoryPruner.Prune(history, new() { TriggerChars = 10_000, MinBatchChars = 10_000, KeepRecentTurns = 1 }).Results);
    }
}

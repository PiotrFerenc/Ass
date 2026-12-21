using Ass.Agent.Runtime;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class HistoryPruningTests
{
    /// <summary>Builds a history turn by turn: user text, then call/result pairs, then an assistant answer.</summary>
    private sealed class History
    {
        public List<ChatMessage> Messages { get; } = [];
        private int _id;

        public History User(string text) { Messages.Add(new ChatMessage(ChatRole.User, text)); return this; }
        public History Say(string text) { Messages.Add(new ChatMessage(ChatRole.Assistant, text)); return this; }

        public History Tool(string name, string result, params (string Key, object? Value)[] args)
        {
            var id = "c" + _id++;
            Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, name, args.ToDictionary(a => a.Key, a => a.Value))]));
            Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(id, result)]));
            return this;
        }

        public string Result(int index) => Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ElementAt(index).Result!.ToString()!;
        public IEnumerable<string> Results => Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result!.ToString()!);
    }

    private static string Big(string tag, int chars = 20_000) => tag + new string('x', chars);
    private static readonly HistoryPruningOptions Small = new() { TriggerChars = 30_000, MinBatchChars = 10_000, KeepRecentTurns = 2, MaxAgeResults = 60, MinResultChars = 500 };

    private static History TwoRecentTurns(History h) => h.User("turn A").Tool("grep", Big("recent-grep", 1000), ("pattern", "x")).Say("a").User("turn B").Say("b");

    [Fact]
    public void A_read_of_a_file_that_was_edited_later_is_replaced_by_a_one_line_marker()
    {
        var h = new History().User("fix it")
            .Tool("read_file", Big("OLD-CONTENT"), ("path", "src/A.cs"))
            .Tool("read_file", Big("OTHER-FILE"), ("path", "src/B.cs"))
            .Tool("edit_file", "Edited src/A.cs (+1 -1), lines 3.", ("path", "./src/A.cs"), ("old_text", "a"), ("new_text", "b"))
            .Say("done");
        TwoRecentTurns(h);
        var count = h.Messages.Count;

        var r = HistoryPruner.Prune(h.Messages, Small);

        Assert.Equal(1, r.Results);
        Assert.True(r.Characters > 19_000);
        Assert.Equal("[Result removed by the application to save context: 'src/A.cs' was changed after this read. Call read_file again if you need it.]", h.Result(0));
        Assert.DoesNotContain('\n', h.Result(0));
        Assert.StartsWith("OTHER-FILE", h.Result(1));            // not superseded, not old: kept
        Assert.StartsWith("Edited src/A.cs", h.Result(2));
        Assert.Equal(count, h.Messages.Count);                    // nothing removed or reordered
    }

    [Fact]
    public void Every_call_still_has_its_result_after_pruning()
    {
        var h = new History().User("go");
        for (var i = 0; i < 10; i++) h.Tool("build_project", Big("BUILD" + i, 5_000));
        h.Say("ok");
        TwoRecentTurns(h);
        var before = h.Messages.Select(m => (m.Role, Kinds: string.Join(",", m.Contents.Select(c => c.GetType().Name)))).ToList();

        var r = HistoryPruner.Prune(h.Messages, Small);

        Assert.Equal(9, r.Results);                               // every build result but the newest
        Assert.StartsWith("BUILD9", h.Result(9));
        Assert.All(Enumerable.Range(0, 9), i => Assert.Contains("a newer build_project result exists", h.Result(i)));
        Assert.Equal(before, h.Messages.Select(m => (m.Role, Kinds: string.Join(",", m.Contents.Select(c => c.GetType().Name)))).ToList());
        var calls = h.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ToList();
        var results = h.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(c => c.CallId).ToList();
        Assert.Equal(calls, results);
    }

    [Fact]
    public void State_queries_are_only_superseded_by_the_same_query()
    {
        var h = new History().User("go")
            .Tool("run_tests", Big("TESTS-A"), ("filter", "A"))
            .Tool("run_tests", Big("TESTS-B"), ("filter", "B"))
            .Tool("run_tests", Big("TESTS-A2"), ("filter", "A"))
            .Tool("grep", Big("GREP-1"), ("pattern", "x"))
            .Tool("grep", Big("GREP-2"), ("pattern", "x"))
            .Say("ok");
        TwoRecentTurns(h);

        HistoryPruner.Prune(h.Messages, Small);

        Assert.Contains("a newer run_tests result exists", h.Result(0));
        Assert.StartsWith("TESTS-B", h.Result(1));                // different arguments
        Assert.StartsWith("TESTS-A2", h.Result(2));
        Assert.StartsWith("GREP-1", h.Result(3));                 // grep is not a state query: only age prunes it
        Assert.StartsWith("GREP-2", h.Result(4));
    }

    [Fact]
    public void A_repeated_read_supersedes_the_earlier_one_but_a_failed_or_rejected_edit_does_not()
    {
        var h = new History().User("go")
            .Tool("read_file", Big("READ-1"), ("path", "a.cs"))
            .Tool("read_file", Big("READ-2"), ("path", "a.cs"))
            .Tool("read_file", Big("KEEP-B"), ("path", "b.cs"))
            .Tool("edit_file", "ERROR [edit.not_found]: old_text was not found.", ("path", "b.cs"))
            .Tool("read_file", Big("KEEP-C"), ("path", "c.cs"))
            .Tool("write_file", "Rejected by the user.", ("path", "c.cs"))
            .Say("ok");
        TwoRecentTurns(h);

        HistoryPruner.Prune(h.Messages, Small);

        Assert.Contains("the same read was repeated later", h.Result(0));
        Assert.StartsWith("READ-2", h.Result(1));
        Assert.StartsWith("KEEP-B", h.Result(2));
        Assert.StartsWith("KEEP-C", h.Result(4));
    }

    [Fact]
    public void The_most_recent_turns_are_never_touched_even_when_superseded()
    {
        var h = new History().User("old turn").Tool("grep", Big("OLD-GREP", 600), ("pattern", "x")).Say("ok")
            .User("turn A")
            .Tool("read_file", Big("RECENT-READ", 40_000), ("path", "a.cs"))
            .Tool("edit_file", "Edited a.cs (+1 -1).", ("path", "a.cs"))
            .Tool("build_project", Big("RECENT-BUILD-1"))
            .Tool("build_project", Big("RECENT-BUILD-2"))
            .Say("a")
            .User("turn B").Say("b");

        var r = HistoryPruner.Prune(h.Messages, Small);

        Assert.Equal(HistoryPruneResult.Nothing, r);
        Assert.StartsWith("RECENT-READ", h.Result(1));
        Assert.StartsWith("RECENT-BUILD-1", h.Result(3));
    }

    [Fact]
    public void Notes_in_front_of_a_request_and_the_build_reminder_do_not_count_as_turns()
    {
        var h = new History()
            .User("turn 1").Say("1")
            .User("[Note from the application: lessons ...]").User("turn 2")
            .Tool("edit_file", "Edited a.cs (+1 -1).", ("path", "a.cs")).Say("done").User(AgentRunner.VerificationReminder).Tool("build_project", "Build succeeded").Say("2")
            .User("turn 3").Say("3");

        Assert.Equal(2, HistoryPruner.ProtectedFrom(h.Messages, 2));   // the lessons note of turn 2, not the reminder in its middle
        Assert.Equal(h.Messages.Count - 2, HistoryPruner.ProtectedFrom(h.Messages, 1));
        Assert.Equal(0, HistoryPruner.ProtectedFrom(h.Messages, 5));   // fewer turns than protected: everything is protected
    }

    [Fact]
    public void Old_results_are_pruned_only_beyond_the_generous_age_and_small_ones_are_left_alone()
    {
        var o = Small with { MaxAgeResults = 5 };
        var h = new History().User("go");
        h.Tool("grep", Big("AGED-BIG", 12_000), ("pattern", "a"));
        h.Tool("grep", "tiny result", ("pattern", "b"));
        for (var i = 0; i < 5; i++) h.Tool("grep", Big("YOUNG" + i, 4_000), ("pattern", "p" + i));
        h.Say("ok");
        TwoRecentTurns(h);

        var r = HistoryPruner.Prune(h.Messages, o);

        // AGED-BIG has 7 newer results and YOUNG0 has 5 (the recent turn's grep counts too); YOUNG1 has 4; the tiny one is below the size floor.
        Assert.Equal(2, r.Results);
        Assert.Equal("[Result removed by the application to save context: it is older than the last 5 tool results. Call grep again if you need it.]", h.Result(0));
        Assert.Equal("tiny result", h.Result(1));
        Assert.Contains("older than the last 5 tool results", h.Result(2));
        Assert.StartsWith("YOUNG1", h.Result(3));
        Assert.StartsWith("recent-grep", h.Results.Last());
    }

    [Fact]
    public void Nothing_happens_below_the_size_trigger_or_when_the_batch_would_be_small()
    {
        History Make() => TwoRecentTurns(new History().User("go")
            .Tool("build_project", Big("B1", 6_000)).Tool("build_project", Big("B2", 6_000)).Tool("grep", Big("G", 30_000), ("pattern", "x")).Say("ok"));

        var belowTrigger = Make();
        Assert.Equal(HistoryPruneResult.Nothing, HistoryPruner.Prune(belowTrigger.Messages, Small with { TriggerChars = 500_000 }));
        Assert.StartsWith("B1", belowTrigger.Result(0));

        var smallBatch = Make();   // only B1 (6k) is prunable: below the 10k batch, so the cache is not invalidated for it
        Assert.Equal(HistoryPruneResult.Nothing, HistoryPruner.Prune(smallBatch.Messages, Small));
        Assert.StartsWith("B1", smallBatch.Result(0));

        var enough = Make();
        Assert.Equal(1, HistoryPruner.Prune(enough.Messages, Small with { MinBatchChars = 5_000 }).Results);
    }

    [Fact]
    public void A_second_pass_does_nothing_and_markers_are_never_pruned_again()
    {
        var h = new History().User("go");
        for (var i = 0; i < 6; i++) h.Tool("build_project", Big("BUILD" + i, 8_000));
        h.Say("ok");
        TwoRecentTurns(h);

        Assert.Equal(5, HistoryPruner.Prune(h.Messages, Small).Results);
        var after = h.Results.ToList();
        Assert.Equal(HistoryPruneResult.Nothing, HistoryPruner.Prune(h.Messages, Small with { TriggerChars = 1, MinBatchChars = 1 }));
        Assert.Equal(after, h.Results.ToList());
    }

    [Fact]
    public void Disabled_or_default_options_leave_a_normal_history_alone()
    {
        var h = new History().User("go");
        for (var i = 0; i < 6; i++) h.Tool("build_project", Big("BUILD" + i, 8_000));
        h.Say("ok");
        TwoRecentTurns(h);

        Assert.Equal(HistoryPruneResult.Nothing, HistoryPruner.Prune(h.Messages, Small with { Enabled = false }));
        Assert.Equal(HistoryPruneResult.Nothing, HistoryPruner.Prune(h.Messages, HistoryPruningOptions.Disabled));
        Assert.Equal(HistoryPruneResult.Nothing, HistoryPruner.Prune(h.Messages));   // 48k of results: below the default trigger
        Assert.StartsWith("BUILD0", h.Result(0));
        Assert.True(HistoryPruningOptions.Default.Enabled);
        Assert.True(HistoryPruningOptions.Default.KeepRecentTurns >= 2);
        Assert.True(HistoryPruningOptions.Default.TriggerChars >= 100_000);
    }

    // ---- in the runner ----

    private static (AgentRunner Runner, FakeChatClient Client, TempDir Dir) Runner(HistoryPruningOptions? options)
    {
        var dir = new TempDir();
        var client = new FakeChatClient();
        var read = AIFunctionFactory.Create((string path) => "CONTENT-OF-" + path + new string('x', 20_000), "read_file", "Reads a file");
        var build = AIFunctionFactory.Create(() => "Build FAILED" + new string('e', 20_000), "build_project", "Builds");
        var agent = Harness.BuildAgent(client, dir.Path, [read, build]);
        return (new AgentRunner(agent, "fake", "m", "cfg", new MemorySessionStore(), new ScriptedApprovals(), new RecordingHooks(), pruning: options), client, dir);
    }

    private static string ToolResults(IReadOnlyList<ChatMessage> request) =>
        string.Join("\n", request.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()));

    /// <summary>
    /// Turn 1 builds, reads and builds again; turns 2-4 only talk. Returns the events per turn and what the tool results looked like in
    /// the request of each turn's (last) model call, captured at call time (pruning rewrites the shared content objects in place).
    /// </summary>
    private static async Task<(List<AgentEvent>[] Turns, List<string> Seen)> FourTurns(AgentRunner runner, FakeChatClient client)
    {
        var seen = new List<string>();
        ChatResponse Answer(IReadOnlyList<ChatMessage> request, string text)
        {
            seen.Add(ToolResults(request));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, text));
        }
        client.Call("build_project", null, "b1").Call("read_file", new Dictionary<string, object?> { ["path"] = "a.cs" }, "r1").Call("build_project", null, "b2");
        foreach (var text in new[] { "first done", "second done", "third done", "fourth done" }) client.Enqueue(r => Answer(r, text));
        var session = await runner.NewSessionAsync(default);
        var turns = new List<AgentEvent>[4];
        for (var i = 0; i < 4; i++) turns[i] = await Harness.Collect(runner.RunTurnAsync(session, "turn " + (i + 1), default));
        return (turns, seen);
    }

    [Fact]
    public async Task The_runner_prunes_between_turns_once_the_work_is_two_turns_old_and_the_model_then_sees_markers()
    {
        var (runner, client, dir) = Runner(Small);
        using var _d = dir;

        var (turns, seen) = await FourTurns(runner, client);

        Assert.All(turns, t => Assert.DoesNotContain(t, e => e is TurnError));
        // Turns 2 and 3 start while the tool work is still within the two protected turns.
        Assert.Empty(turns[1].OfType<HistoryPruned>());
        Assert.Empty(turns[2].OfType<HistoryPruned>());
        var pruned = Assert.Single(turns[3].OfType<HistoryPruned>());
        Assert.Equal(1, pruned.Results);
        Assert.True(pruned.Characters > 19_000);
        Assert.IsType<HistoryPruned>(turns[3][0]);   // before the model is called

        Assert.Equal(2, seen[2].Split("Build FAILED").Length - 1);   // turn 3: both build results still complete
        var fourth = seen[3];
        Assert.Contains("a newer build_project result exists", fourth);
        Assert.Equal(1, fourth.Split("Build FAILED").Length - 1);   // the newest build result is kept
        Assert.Contains("CONTENT-OF-a.cs", fourth);                 // a read that nothing superseded is kept
        var last = client.Requests[^1];
        Assert.Equal(last.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId),
            last.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(c => c.CallId));
    }

    [Fact]
    public async Task With_pruning_switched_off_every_result_stays()
    {
        var (runner, client, dir) = Runner(HistoryPruningOptions.Disabled);
        using var _d = dir;

        var (turns, seen) = await FourTurns(runner, client);

        Assert.All(turns, t => Assert.Empty(t.OfType<HistoryPruned>()));
        Assert.Equal(2, seen[3].Split("Build FAILED").Length - 1);
    }

    [Fact]
    public async Task A_pruned_session_is_persisted_pruned_and_can_be_resumed()
    {
        var dir = new TempDir();
        using var _d = dir;
        var client = new FakeChatClient();
        var build = AIFunctionFactory.Create(() => "Build FAILED" + new string('e', 20_000), "build_project", "Builds");
        var store = new MemorySessionStore();
        AgentRunner New() => new(Harness.BuildAgent(client, dir.Path, [build]), "fake", "m", "cfg", store, new ScriptedApprovals(), new RecordingHooks(), pruning: Small);
        var runner = New();
        client.Call("build_project", null, "b1").Call("build_project", null, "b2").Say("1").Say("2").Say("3").Say("4").Say("5");
        var session = await runner.NewSessionAsync(default);
        for (var i = 0; i < 4; i++) await Harness.Collect(runner.RunTurnAsync(session, "turn " + i, default));
        Assert.True(store.Items[session.Id].Json.Length < 40_000, store.Items[session.Id].Json.Length.ToString());

        var resumed = Assert.IsType<SessionOpened>(await New().ResumeSessionAsync(session.Id, default));
        var events = await Harness.Collect(New().RunTurnAsync(resumed.Handle, "after resume", default));

        Assert.DoesNotContain(events, e => e is TurnError);
        Assert.Contains("a newer build_project result exists", ToolResults(client.Requests[^1]));
    }

    // ---- changes made by the apply tools (the call only carries a preview id; the files are in the result) ----

    [Fact]
    public void A_read_of_a_file_changed_by_an_apply_tool_is_superseded()
    {
        var h = new History().User("refactor")
            .Tool("read_file", Big("A-OLD"), ("path", "src/A.cs"))
            .Tool("read_file", Big("B-OLD"), ("path", "./src/B.cs"))
            .Tool("read_file", Big("C-OLD"), ("path", "src/C.cs"))
            .Tool("read_file", Big("PROJ-OLD"), ("path", "src/App.csproj"))
            .Tool("read_file", Big("F-OLD"), ("path", "src/F.cs"))
            .Tool("read_file", Big("UNTOUCHED"), ("path", "src/Other.cs"))
            .Tool("apply_refactoring", "Applied. Changed files: src/A.cs, src/B.cs", ("preview_id", "prev-1"))
            .Tool("apply_syntax_edit", "Applied. Changed files: src/C.cs", ("preview_id", "prev-2"))
            .Tool("apply_project_edit", "Applied. Changed files: src/App.csproj", ("preview_id", "pe-1"))
            .Tool("apply_format_code", "Formatted. Files: src/F.cs, src/G.cs\nChanged lines: +2 -2. Line numbers may have shifted.", ("preview_id", "fmt-1"))
            .Say("done");
        TwoRecentTurns(h);

        var r = HistoryPruner.Prune(h.Messages, Small);

        Assert.Equal(5, r.Results);
        Assert.Contains("'src/A.cs' was changed after this read", h.Result(0));
        Assert.Contains("'src/B.cs' was changed after this read", h.Result(1));
        Assert.Contains("'src/C.cs' was changed after this read", h.Result(2));
        Assert.Contains("'src/App.csproj' was changed after this read", h.Result(3));
        Assert.Contains("'src/F.cs' was changed after this read", h.Result(4));
        Assert.StartsWith("UNTOUCHED", h.Result(5));
        Assert.StartsWith("Applied. Changed files: src/A.cs, src/B.cs", h.Result(6));   // the apply results themselves stay
    }

    [Fact]
    public void A_failed_rejected_or_unrecognised_apply_supersedes_nothing()
    {
        var h = new History().User("refactor")
            .Tool("read_file", Big("KEEP-A"), ("path", "src/A.cs"))
            .Tool("apply_refactoring", "ERROR [refactoring.stale]: File 'src/A.cs' changed after the preview; run the preview again.", ("preview_id", "prev-1"))
            .Tool("apply_syntax_edit", "Rejected by the user.", ("preview_id", "prev-2"))
            .Tool("apply_format_code", "ERROR [format.stale]: 'src/A.cs' changed since the preview. Call the format preview again.", ("preview_id", "fmt-1"))
            // Not an apply tool: a text that merely looks like an apply result must not count as a change.
            .Tool("run_shell", "Applied. Changed files: src/A.cs", ("command", "echo"))
            // A preview shows the files it WOULD change; nothing was written.
            .Tool("preview_rename", "Preview id: prev-3\nRename\nFiles affected: 1\n\nsrc/A.cs (+1 -1)", ("path", "src/A.cs"))
            .Tool("grep", Big("PAD", 30_000), ("pattern", "x"))
            .Say("done");
        TwoRecentTurns(h);

        var r = HistoryPruner.Prune(h.Messages, Small);

        Assert.Equal(HistoryPruneResult.Nothing, r);
        Assert.StartsWith("KEEP-A", h.Result(0));
    }

    [Fact]
    public void A_read_made_after_the_apply_is_kept()
    {
        var h = new History().User("refactor")
            .Tool("read_file", Big("BEFORE"), ("path", "src/A.cs"), ("offset_line", 1))
            .Tool("apply_refactoring", "Applied. Changed files: src/A.cs", ("preview_id", "prev-1"))
            .Tool("read_file", Big("AFTER"), ("path", "src/A.cs"), ("offset_line", 200))
            .Say("done");
        TwoRecentTurns(h);

        HistoryPruner.Prune(h.Messages, Small);

        Assert.Contains("'src/A.cs' was changed after this read", h.Result(0));
        Assert.StartsWith("AFTER", h.Result(2));
    }

    [Fact]
    public void The_apply_tools_produce_the_text_the_pruner_reads()
    {
        // The pruner parses these results, so the shape is pinned here: prefix, then the paths on the first line.
        var applied = Ass.Agent.Tools.ToolOutput.Applied(new Ass.Application.Models.AppliedRefactoring("prev-1", ["src/A.cs", "src/B.cs"]));
        Assert.Equal("Applied. Changed files: src/A.cs, src/B.cs", applied);
        var formatted = Ass.Agent.Tools.TestingToolOutput.RenderApplied(new Ass.Application.Features.Build.FormatApplied(["src/F.cs", "src/G.cs"], "", false));
        Assert.StartsWith("Formatted. Files: src/F.cs, src/G.cs\n", formatted);

        var h = new History().User("go")
            .Tool("read_file", Big("A"), ("path", "src/A.cs"))
            .Tool("read_file", Big("G"), ("path", "src/G.cs"))
            .Tool("apply_refactoring", applied, ("preview_id", "prev-1"))
            .Tool("apply_format_code", formatted, ("preview_id", "fmt-1"))
            .Say("ok");
        TwoRecentTurns(h);

        Assert.Equal(2, HistoryPruner.Prune(h.Messages, Small).Results);
    }
}

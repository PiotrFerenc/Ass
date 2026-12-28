using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

/// <summary>A turn that stops half way (Ctrl+C, network error) must leave a history the next request can be built on.</summary>
public class InterruptedTurnTests
{
    private sealed class ApprovalsThat(Func<int, ApprovalDecision> decide) : IApprovalHandler
    {
        private int _asked;
        public ValueTask<ApprovalDecision> DecideAsync(ToolApprovalRequest r, CancellationToken ct) => new(decide(++_asked));
    }

    private sealed class Rig : IDisposable
    {
        public TempDir Dir { get; } = new();
        public FakeChatClient Client { get; } = new();
        public Harness.Counter Writes { get; } = new();
        public int Reads;
        public MemorySessionStore Store { get; } = new();
        public AIAgent Agent { get; }
        public AgentRunner Runner { get; }
        public CancellationTokenSource Cts { get; } = new();

        public Rig(Func<int, ApprovalDecision>? decide = null)
        {
            var read = AIFunctionFactory.Create((string path) => { Reads++; return "content of " + path; }, "read_file", "Reads a file");
            Agent = Harness.BuildAgent(Client, Dir.Path, [Harness.WriteTool(Writes), read]);
            Runner = new AgentRunner(Agent, "fake", "m", "cfg", Store, new ApprovalsThat(decide ?? (_ => ApprovalDecision.Approve)), new RecordingHooks());
        }

        public Rig Calls(params (string Id, string Tool)[] calls)
        {
            Client.Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                calls.Select(c => (AIContent)new FunctionCallContent(c.Id, c.Tool, new Dictionary<string, object?> { ["path"] = c.Id + ".cs" })).ToList())));
            return this;
        }

        public Rig Cancel() { Client.Enqueue(_ => { Cts.Cancel(); throw new OperationCanceledException(Cts.Token); }); return this; }

        public void Dispose() { Cts.Dispose(); Dir.Dispose(); }
    }

    /// <summary>Every call answered exactly once, by the messages right behind it: what the endpoints insist on.</summary>
    private static Dictionary<string, string> AssertValid(IReadOnlyList<ChatMessage> request)
    {
        var results = new Dictionary<string, string>();
        for (var i = 0; i < request.Count; i++)
        {
            var calls = request[i].Contents.OfType<FunctionCallContent>().Select(c => c.CallId).ToList();
            if (calls.Count == 0) continue;
            var answers = request.Skip(i + 1).TakeWhile(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();
            Assert.Equal(calls.Order(), answers.Select(a => a.CallId).Order());
            foreach (var a in answers) results.Add(a.CallId, a.Result?.ToString() ?? "");
        }
        Assert.Equal(results.Count, request.Sum(m => m.Contents.OfType<FunctionResultContent>().Count()));
        return results;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finished_call_keeps_its_real_result_when_the_next_model_call_is_cancelled_or_fails(bool cancel)
    {
        using var rig = new Rig();
        rig.Calls(("c1", "read_file"));
        if (cancel) rig.Cancel(); else rig.Client.Enqueue(_ => throw new HttpRequestException("network"));
        rig.Client.Say("going on");
        var session = await rig.Runner.NewSessionAsync(default);

        await Harness.Collect(rig.Runner.RunTurnAsync(session, "first", rig.Cts.Token));
        var events = await Harness.Collect(rig.Runner.RunTurnAsync(session, "second", default));

        Assert.DoesNotContain(events, e => e is TurnError);
        Assert.Equal("content of c1.cs", AssertValid(rig.Client.Requests[^1])["c1"]);
    }

    [Fact]
    public async Task An_approved_edit_is_not_reported_as_rejected_and_nothing_runs_twice()
    {
        using var rig = new Rig();
        rig.Calls(("c1", "write_file"), ("c2", "read_file")).Cancel().Client.Say("going on");
        var session = await rig.Runner.NewSessionAsync(default);

        await Harness.Collect(rig.Runner.RunTurnAsync(session, "first", rig.Cts.Token));
        await Harness.Collect(rig.Runner.RunTurnAsync(session, "second", default));

        var results = AssertValid(rig.Client.Requests[^1]);
        Assert.Equal("written c1.cs", results["c1"]);
        Assert.Equal("content of c2.cs", results["c2"]);
        Assert.Equal(1, rig.Writes.Writes);
        Assert.Equal(1, rig.Reads);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]   // the first of two calls was already approved, but neither ran
    public async Task Cancelling_at_the_approval_prompt_says_that_the_calls_did_not_run(int cancelAt)
    {
        Rig rig = null!;
        rig = new Rig(n => { if (n != cancelAt) return ApprovalDecision.Approve; rig.Cts.Cancel(); throw new OperationCanceledException(rig.Cts.Token); });
        using var _ = rig;
        rig.Calls(("c1", "write_file"), ("c2", "write_file"), ("c3", "read_file")).Client.Say("going on");
        var session = await rig.Runner.NewSessionAsync(default);

        await Harness.Collect(rig.Runner.RunTurnAsync(session, "first", rig.Cts.Token));
        var events = await Harness.Collect(rig.Runner.RunTurnAsync(session, "second", default));

        Assert.All(AssertValid(rig.Client.Requests[^1]).Values, r => Assert.Equal(HistoryRepair.NotRun, r));
        Assert.DoesNotContain(events, e => e is ApprovalRequested);
        Assert.Equal(0, rig.Writes.Writes);
        Assert.Equal(0, rig.Reads);
    }

    [Fact]
    public async Task Always_allow_survives_an_interruption()
    {
        var asked = 0;
        using var rig = new Rig(_ => { asked++; return ApprovalDecision.AlwaysApproveTool; });
        rig.Calls(("c1", "write_file")).Cancel().Calls(("c2", "write_file")).Client.Say("done").Say("done");
        var session = await rig.Runner.NewSessionAsync(default);

        await Harness.Collect(rig.Runner.RunTurnAsync(session, "first", rig.Cts.Token));
        await Harness.Collect(rig.Runner.RunTurnAsync(session, "second", default));

        Assert.Equal(1, asked);
        Assert.Equal(2, rig.Writes.Writes);
    }

    [Fact]
    public async Task The_request_is_kept_when_the_very_first_model_call_fails()
    {
        using var rig = new Rig();
        rig.Client.Enqueue(_ => throw new HttpRequestException("network")).Say("ok");
        var session = await rig.Runner.NewSessionAsync(default);

        await Harness.Collect(rig.Runner.RunTurnAsync(session, "add a flag", default));
        await Harness.Collect(rig.Runner.RunTurnAsync(session, "try again", default));

        Assert.Single(rig.Client.Requests[^1], m => m.Text == "add a flag");
        Assert.Single(rig.Client.Requests[^1], m => m.Text == "try again");
    }

    [Fact]
    public async Task The_saved_session_is_valid_after_resume()
    {
        using var rig = new Rig();
        rig.Calls(("c1", "write_file")).Cancel().Client.Say("going on");
        var session = await rig.Runner.NewSessionAsync(default);
        await Harness.Collect(rig.Runner.RunTurnAsync(session, "first", rig.Cts.Token));

        var resumed = Assert.IsType<SessionOpened>(await rig.Runner.ResumeSessionAsync(session.Id, default)).Handle;
        await Harness.Collect(rig.Runner.RunTurnAsync(resumed, "second", default));

        Assert.Equal("written c1.cs", AssertValid(rig.Client.Requests[^1])["c1"]);
    }

    [Fact]
    public void Repeated_call_ids_are_matched_within_their_own_response()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("call_0", "a")]), new(ChatRole.Tool, [new FunctionResultContent("call_0", "one")]),
            new(ChatRole.Assistant, [new FunctionCallContent("call_0", "b")]), new(ChatRole.User, "next"),
        ];
        Assert.Equal(1, HistoryRepair.Complete(history, _ => "added"));
        Assert.Equal("added", Assert.IsType<FunctionResultContent>(Assert.Single(history[3].Contents)).Result);
        Assert.Equal("next", history[4].Text);
        Assert.Equal(0, HistoryRepair.Complete(history, _ => "added"));
    }

    // ---- continuing an incompatible session ----

    [Fact]
    public async Task Import_continues_the_conversation_in_a_new_session_and_leaves_the_old_one_alone()
    {
        using var rig = new Rig();
        rig.Calls(("c1", "read_file")).Client.Say("the answer is 42");
        var old = await rig.Runner.NewSessionAsync(default);
        await rig.Runner.SetModeAsync(old, "execute", default);
        await Harness.Collect(rig.Runner.RunTurnAsync(old, "what is it?", default));
        var saved = rig.Store.Items[old.Id];
        var client = new FakeChatClient().Say("still 42");
        var other = new AgentRunner(Harness.BuildAgent(client, rig.Dir.Path, []), "fake", "other-model", "cfg2", rig.Store, new ScriptedApprovals(), new RecordingHooks());
        Assert.IsType<SessionIncompatible>(await other.ResumeSessionAsync(old.Id, default));

        var imported = Assert.IsType<SessionOpened>(await other.ImportSessionAsync(old.Id, default)).Handle;
        await Harness.Collect(other.RunTurnAsync(imported, "sure?", default));

        Assert.NotEqual(old.Id, imported.Id);
        Assert.Equal(saved, rig.Store.Items[old.Id]);
        Assert.Equal("what is it?", rig.Store.Items[imported.Id].Meta.Title);
        Assert.Equal("other-model", rig.Store.Items[imported.Id].Meta.Model);
        Assert.Equal("content of c1.cs", AssertValid(client.Requests[0])["c1"]);
        Assert.Contains(client.Requests[0], m => m.Text == "the answer is 42");
        Assert.IsType<SessionOpened>(await other.ResumeSessionAsync(imported.Id, default));
        Assert.IsType<SessionNotFound>(await other.ImportSessionAsync("nope", default));
    }
}

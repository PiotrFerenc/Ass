using Ass.Agent.Runtime;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

/// <summary>What /resume shows: the user's requests and the answers, not what the harness and the application add to the history.</summary>
public class RecentConversationTests
{
    [Fact]
    public async Task Only_typed_requests_and_final_answers_are_returned_also_from_an_imported_session()
    {
        using var dir = new TempDir();
        var client = new FakeChatClient().Say("a1")
            .Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("let me look"), new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "x.cs" })])))
            .Say("a2");
        var store = new MemorySessionStore();
        AgentRunner Runner(string model) => new(Harness.BuildAgent(client, dir.Path, [Harness.ReadTool()]), "fake", model, "cfg", store, new ScriptedApprovals(), new RecordingHooks());
        var runner = Runner("m");
        var session = await runner.NewSessionAsync(default);
        Assert.Empty(runner.GetRecentExchanges(session, 2));

        await Harness.Collect(runner.RunTurnAsync(session, "[Note from the application: summary\n\nmore]\n" + CompactionNote.End + "q1", default));
        await runner.SetModeAsync(session, "execute", default);     // the harness tells the model with a message of its own
        await Harness.Collect(runner.RunTurnAsync(session, "q2", default));

        ConversationExchange[] expected = [new("q1", "a1"), new("q2", "a2")];
        var resumed = Assert.IsType<SessionOpened>(await runner.ResumeSessionAsync(session.Id, default)).Handle;
        Assert.Equal(expected, runner.GetRecentExchanges(resumed, 5));
        Assert.Equal(expected[1..], runner.GetRecentExchanges(resumed, 1));
        var other = Runner("m2");
        var imported = Assert.IsType<SessionOpened>(await other.ImportSessionAsync(session.Id, default)).Handle;
        Assert.Equal(expected, other.GetRecentExchanges(imported, 5));
    }

    [Fact]
    public void Notes_reminders_and_unanswered_requests()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, LessonRecall.Header + "\n- lesson [x]\n\n- other"), new(ChatRole.User, "failed"),
            new(ChatRole.User, "second"), new(ChatRole.Assistant, "done"),
            new(ChatRole.User, AgentRunner.VerificationReminder), new(ChatRole.Assistant, "built"),
        ];
        Assert.Equal([new ConversationExchange("failed", null), new ConversationExchange("second", "built")], RecentConversation.Extract(history, 5));
    }
}

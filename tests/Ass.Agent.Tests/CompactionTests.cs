using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class CompactionTests
{
    private sealed class Settings(AssSettings s) : ISettingsProvider
    {
        public Task<AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(s);
        public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => Task.CompletedTask;
        public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Clients(IChatClient? client) : IChatClientFactory
    {
        public Result<IChatClient> Create(AssSettings settings) => client is null ? Result<IChatClient>.Fail("x", "no client") : Result<IChatClient>.Ok(client);
    }

    [Fact]
    public void Scrubber_removes_known_and_shaped_secrets()
    {
        var text = "key sk-abcdefghijklmnopqrstuvwx, Authorization: Bearer abcdefghijklmnop12345, password=hunter22, my-custom-secret-value, ghp_abcdefghijklmnopqrstuv";
        var scrubbed = SecretScrubber.Scrub(text, ["my-custom-secret-value"]);
        Assert.DoesNotContain("sk-abc", scrubbed);
        Assert.DoesNotContain("abcdefghijklmnop12345", scrubbed);
        Assert.DoesNotContain("hunter22", scrubbed);
        Assert.DoesNotContain("my-custom-secret-value", scrubbed);
        Assert.DoesNotContain("ghp_", scrubbed);
        Assert.Contains("password=***", scrubbed);
    }

    [Fact]
    public void Renderer_labels_messages_caps_sizes_and_keeps_start_and_end()
    {
        var msgs = new List<ChatMessage>
        {
            new(ChatRole.System, "ignored"),
            new(ChatRole.User, "FIRST GOAL"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "a.cs" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 5000))]),
            new(ChatRole.Assistant, "LAST ANSWER"),
        };
        var text = TranscriptRenderer.Render(msgs, 100_000);
        Assert.DoesNotContain("ignored", text);
        Assert.Contains("USER: FIRST GOAL", text);
        Assert.Contains("TOOL CALL: read_file", text);
        Assert.Contains("(truncated)", text);
        Assert.True(text.Length < 2_000);

        for (var i = 0; i < 200; i++) msgs.Insert(2, new ChatMessage(ChatRole.User, new string('y', 2000)));
        var capped = TranscriptRenderer.Render(msgs, 20_000);
        Assert.True(capped.Length <= 20_200);
        Assert.Contains("FIRST GOAL", capped);
        Assert.Contains("LAST ANSWER", capped);
        Assert.Contains("omitted", capped);
    }

    [Fact]
    public async Task Summarizer_returns_a_scrubbed_capped_summary_and_sends_scrubbed_input()
    {
        var client = new FakeChatClient().Say("Done: x. key sk-abcdefghijklmnopqrstuvwx");
        var sut = new ModelConversationSummarizer(new Clients(client), new Settings(new AssSettings { Model = "m", ApiKey = "topsecret-key" }));
        var r = await sut.SummarizeAsync("USER: use topsecret-key please", default);
        Assert.True(r.IsSuccess);
        Assert.DoesNotContain("sk-abc", r.Value);
        var sent = string.Join("\n", client.Requests.Single().Select(m => m.Text));
        Assert.DoesNotContain("topsecret-key", sent);
        Assert.Contains("data to summarise", sent);
    }

    [Fact]
    public async Task A_long_transcript_is_read_in_parts_that_build_on_each_other()
    {
        var client = new FakeChatClient().Say("S1").Say("S2").Say("S3");
        var sut = new ModelConversationSummarizer(new Clients(client), new Settings(new AssSettings { Model = "m" }));
        var transcript = "START\n\n" + string.Concat(Enumerable.Repeat(new string('y', 1000) + "\n\n", 80)) + "MIDDLE\n\n" + string.Concat(Enumerable.Repeat(new string('z', 1000) + "\n\n", 70)) + "END";

        Assert.Equal("S3", (await sut.SummarizeAsync(transcript, default)).Value);

        var sent = client.Requests.Select(r => r[^1].Text).ToList();
        Assert.Equal(3, sent.Count);
        Assert.Contains("START", sent[0]);
        Assert.Contains("MIDDLE", sent[1]);
        Assert.Contains("<summary_so_far>\nS1\n", sent[1]);
        Assert.Contains("END", sent[2]);
        Assert.Contains("<summary_so_far>\nS2\n", sent[2]);
        Assert.Equal(transcript, string.Concat(ModelConversationSummarizer.Split(transcript, ModelConversationSummarizer.PartChars)));
    }

    [Fact]
    public async Task Summarizer_failures_are_results_not_exceptions()
    {
        var s = new Settings(new AssSettings { Model = "m" });
        Assert.True((await new ModelConversationSummarizer(new Clients(null), s).SummarizeAsync("t", default)).IsFailure);
        var throwing = new FakeChatClient().Enqueue(_ => throw new InvalidOperationException("boom with sk-abcdefghijklmnopqrstuvwx"));
        var r = await new ModelConversationSummarizer(new Clients(throwing), s).SummarizeAsync("t", default);
        Assert.True(r.IsFailure);
        Assert.DoesNotContain("boom", r.Error!.Message);
        var empty = new FakeChatClient().Say("   ");
        Assert.True((await new ModelConversationSummarizer(new Clients(empty), s).SummarizeAsync("t", default)).IsFailure);
        Assert.True((await new ModelConversationSummarizer(new Clients(new FakeChatClient()), s).SummarizeAsync("", default)).IsFailure);
    }

    [Fact]
    public async Task Runner_transcript_reads_the_session_history_and_title_ignores_the_compaction_note()
    {
        var dir = new TempDir();
        using var _d = dir;
        var client = new FakeChatClient().Say("first answer");
        var agent = Harness.BuildAgent(client, dir.Path, [Harness.WriteTool(new Harness.Counter()), Harness.ReadTool()]);
        var store = new MemorySessionStore();
        var runner = new AgentRunner(agent, "fake", "m", "cfg", store, new ScriptedApprovals(), new RecordingHooks());
        var session = await runner.NewSessionAsync(default);

        var note = "[Note from the application: summary of the earlier conversation ... [bracket]\n\nmore]\n" + CompactionNote.End;
        await Harness.Collect(runner.RunTurnAsync(session, note + "continue with step 2", default));

        Assert.Equal("continue with step 2", Assert.Single(store.Items.Values).Meta.Title);
        var transcript = runner.GetTranscript(session, 10_000);
        Assert.NotNull(transcript);
        Assert.Contains("first answer", transcript);
        Assert.Contains("continue with step 2", transcript);
    }
}

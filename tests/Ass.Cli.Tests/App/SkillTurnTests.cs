using System.Runtime.CompilerServices;
using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.App;

/// <summary>
/// A skill run from a slash command is an ordinary turn: first with a scripted turn runner (what the loop does), then through the real
/// container with a scripted chat client (what the model receives, and that <c>load_skill</c> accepts the name it was told).
/// </summary>
public class SkillTurnTests
{
    private sealed class Reader(params string?[] lines) : ILineReader
    {
        private readonly Queue<string?> _lines = new(lines);
        public Task<string?> ReadAsync(string prompt, CancellationToken ct) => Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);
        public void SaveHistory() { }
    }

    private sealed class Session : ISessionControl, ISessionCatalog, IUndoAction, ISessionStateSink
    {
        public AgentMode Mode { get; private set; } = AgentMode.Plan;
        public string Model => "fake-model";
        public IReadOnlyList<TodoItem> Todos => [];
        public Task SetModeAsync(AgentMode mode, CancellationToken ct) { Mode = mode; return Task.CompletedTask; }
        public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult("compacted");
        public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionSummary>>([]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "undone"));
        public void TodosChanged(IReadOnlyList<TodoItem> todos) { }
        public void ModeChanged(AgentMode mode) => Mode = mode;
    }

    /// <summary>Each turn plays the next script (events, or an exception thrown from the stream) and notes the mode it ran in.</summary>
    private sealed class Turns(Session session, params object[] scripts) : ITurnRunner
    {
        private readonly Queue<object> _scripts = new(scripts);
        public List<string> Inputs { get; } = [];
        public List<AgentMode> Modes { get; } = [];
        public IAsyncEnumerable<AgentEvent> RunTurnAsync(string input, CancellationToken ct)
        {
            Inputs.Add(input);
            Modes.Add(session.Mode);
            return Play(_scripts.Count > 0 ? _scripts.Dequeue() : Array.Empty<AgentEvent>());
        }
        private static async IAsyncEnumerable<AgentEvent> Play(object script)
        {
            await Task.Yield();
            if (script is Exception ex) throw ex;
            foreach (var e in (AgentEvent[])script) yield return e;
        }
    }

    private sealed record Sut(ChatLoop Loop, TestConsole Console, Session Session, Turns Turns, SessionUsage Usage, SessionJournal Journal, FakeSkillCatalog Catalog);

    private static Sut Make(ILineReader reader, object[] scripts, params SkillInfo[] skills)
    {
        var console = T.Console(interactive: false, width: 200);
        var theme = T.Theme(console);
        var gate = new ConsoleGate();
        var session = new Session();
        var turns = new Turns(session, scripts);
        var usage = new SessionUsage();
        var journal = new SessionJournal();
        var catalog = new FakeSkillCatalog(skills);
        var registry = SlashCommandRegistry.CreateDefault();
        registry.Skills = catalog;
        var events = new AgentEventRenderer(console, theme, gate, session, new WorkspaceInvalidator(new FakeWorkspace()), null, usage, animate: false);
        var loop = new ChatLoop(console, theme, reader, registry, session, session, session, turns, events,
            new TurnCancellation(), gate, "/w", null, usage, new SlashServices { Usage = usage }, new FakeSettings(new AssSettings()), journal);
        return new Sut(loop, console, session, turns, usage, journal, catalog);
    }

    private static readonly SkillInfo Demo = FakeSkillCatalog.User("demo", "Demo skill");

    private static string With(string name, string request) =>
        $"Use the skill \"{name}\" for the user's request below: first call load_skill with skillName \"{name}\", then follow its instructions. " +
        $"Everything after the next blank line is the user's request, verbatim.\n\n{request}";

    private static string Without(string name) =>
        $"Use the skill \"{name}\": first call load_skill with skillName \"{name}\", then follow its instructions. " +
        "The user gave no further request: apply the skill to the current conversation and task.";

    private static AgentEvent[] Answer(string text, long input = 120, long output = 30) => [new TextDelta(text), new TurnCompleted(false, input, output)];

    // ---- the loop ----

    [Fact]
    public async Task Skill_command_runs_one_turn_with_the_template_and_the_request_as_typed()
    {
        var sut = Make(new Reader("/skill demo   fix \"the  thing\"  -v /a/b"), [Answer("skill applied")], Demo);

        await sut.Loop.RunAsync(default);

        Assert.Equal([With("demo", "fix \"the  thing\"  -v /a/b")], sut.Turns.Inputs);
        Assert.Contains("Running skill demo (user).", sut.Console.Output);
        Assert.Contains("skill applied", sut.Console.Output);
    }

    [Fact]
    public async Task Short_form_runs_the_same_turn_and_a_plain_prompt_after_it_is_untouched()
    {
        var sut = Make(new Reader("/DEMO do it", "/demo", "plain words"), [Answer("one"), Answer("two"), Answer("three")], Demo);

        await sut.Loop.RunAsync(default);

        Assert.Equal([With("demo", "do it"), Without("demo"), "plain words"], sut.Turns.Inputs);
        Assert.Contains("three", sut.Console.Output);
    }

    [Fact]
    public async Task The_turn_runs_in_the_mode_the_session_is_in()
    {
        var sut = Make(new Reader("/demo first", "/mode execute", "/demo second"), [Answer("a"), Answer("b")], Demo);

        await sut.Loop.RunAsync(default);

        Assert.Equal([AgentMode.Plan, AgentMode.Execute], sut.Turns.Modes);
        Assert.Equal(AgentMode.Execute, sut.Session.Mode);   // running a skill does not switch it
    }

    [Fact]
    public async Task Usage_of_the_turn_is_counted_like_any_other()
    {
        var sut = Make(new Reader("/demo x", "typed"), [Answer("a", 120, 30), Answer("b", 200, 50)], Demo);

        await sut.Loop.RunAsync(default);

        Assert.Equal(2, sut.Usage.Turns);
        Assert.Equal(320, sut.Usage.InputTokens);
        Assert.Equal(80, sut.Usage.OutputTokens);
    }

    [Fact]
    public async Task A_cancelled_skill_turn_is_reported_and_the_loop_takes_the_next_line()
    {
        var sut = Make(new Reader("/demo long job", "next"), [new OperationCanceledException(), Answer("after")], Demo);

        await sut.Loop.RunAsync(default);

        Assert.Contains("Turn cancelled.", sut.Console.Output);
        Assert.Equal([With("demo", "long job"), "next"], sut.Turns.Inputs);
        Assert.Contains("after", sut.Console.Output);
    }

    [Fact]
    public async Task A_failed_skill_turn_is_reported_like_any_failed_turn()
    {
        var sut = Make(new Reader("/demo x"), [new InvalidOperationException("provider exploded")], Demo);

        await sut.Loop.RunAsync(default);

        Assert.Contains("x Turn failed: provider exploded", sut.Console.Output);
    }

    [Fact]
    public async Task The_journal_records_the_message_the_agent_got()
    {
        var sut = Make(new Reader("/demo tidy up"), [Answer("done")], Demo);

        await sut.Loop.RunAsync(default);

        var journal = sut.Journal.Render();
        Assert.Contains("USER: Use the skill \"demo\" for the user's request below", journal);
        Assert.Contains("tidy up", journal);
    }

    [Theory]
    [InlineData("/skills")]
    [InlineData("/skill")]
    [InlineData("/skill nope do it")]
    [InlineData("/nope do it")]
    [InlineData("/help")]
    public async Task Lines_that_run_no_skill_start_no_turn(string line)
    {
        var sut = Make(new Reader(line), [], Demo);

        await sut.Loop.RunAsync(default);

        Assert.Empty(sut.Turns.Inputs);
        Assert.Equal(0, sut.Usage.Turns);
    }

    [Fact]
    public async Task A_blocked_token_budget_refuses_the_skill_turn_too()
    {
        var sut = Make(new Reader("/demo x"), [Answer("never")], Demo);
        sut.Usage.Block();

        await sut.Loop.RunAsync(default);

        Assert.Empty(sut.Turns.Inputs);
        Assert.Contains("Token budget exceeded: turn refused.", sut.Console.Output);
    }

    [Fact]
    public async Task A_skill_named_like_a_command_runs_through_skill_only()
    {
        var sut = Make(new Reader("/usage", "/skill usage how much"), [Answer("a")], FakeSkillCatalog.User("usage"));

        await sut.Loop.RunAsync(default);

        Assert.Equal([With("usage", "how much")], sut.Turns.Inputs);
        Assert.Contains("Tokens:", sut.Console.Output);   // /usage stayed the command
    }

    [Fact]
    public async Task The_input_history_keeps_the_line_as_typed_not_the_message_sent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ass-cli-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "history.txt");
            var typed = new Queue<string?>(["/demo  fix \"it\"", "/skill demo", null]);
            var reader = new ConsoleLineReader(file, null, null, new StringWriter(), () => typed.Dequeue());
            var sut = Make(reader, [Answer("a"), Answer("b")], Demo);

            await sut.Loop.RunAsync(default);

            Assert.Equal([With("demo", "fix \"it\""), Without("demo")], sut.Turns.Inputs);
            var history = new InputHistory();
            history.Load(file);
            Assert.Equal(["/demo  fix \"it\"", "/skill demo"], history.Items);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- the real container ----

    /// <summary>Answers from a script and keeps what it was sent; never touches the network.</summary>
    private sealed class ScriptedClient : IChatClient
    {
        private readonly Queue<ChatResponse> _script = new();
        public List<List<ChatMessage>> Requests { get; } = [];
        public List<ChatOptions?> Options { get; } = [];

        public ScriptedClient Say(string text) => Add(new ChatMessage(ChatRole.Assistant, text) { MessageId = Guid.NewGuid().ToString("N") });
        public ScriptedClient Call(string name, string argument, string value) =>
            Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), name, new Dictionary<string, object?> { [argument] = value })]));

        private ScriptedClient Add(ChatMessage message)
        {
            _script.Enqueue(new ChatResponse(message)
            {
                ResponseId = Guid.NewGuid().ToString("N"),
                FinishReason = ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 7, TotalTokenCount = 107 },
            });
            return this;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            Options.Add(options);
            return Task.FromResult(_script.Count > 0 ? _script.Dequeue() : throw new InvalidOperationException("Script exhausted"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates()) yield return update;
        }

        /// <summary>Everything the model was shown in one request: instructions and messages.</summary>
        public string Seen(int request) => Options[request]?.Instructions + "\n" + string.Join("\n", Requests[request].Select(m => m.Text));
        /// <summary>The user-role messages of a request; the harness adds its own after the typed one (the todo list).</summary>
        public List<string> UserTexts(int request) => Requests[request].Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
        public string ToolResults(int request) =>
            string.Join("\n", Requests[request].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ClientFactory(IChatClient client) : IChatClientFactory
    {
        public Result<IChatClient> Create(AssSettings settings) => Result<IChatClient>.Ok(client);
    }

    private static TestComposition Compose(ScriptedClient client) =>
        new(services => services.Replace(ServiceDescriptor.Singleton<IChatClientFactory>(new ClientFactory(client))));

    private static void WriteSkill(string skillsDir, string name, string description, string body)
    {
        var dir = Path.Combine(skillsDir, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n{body}\n");
    }

    private static async Task RunLoopAsync(TestComposition composition, params string?[] lines)
    {
        var init = await composition.Get<SessionHost>().InitializeAsync(default);
        Assert.True(init.IsSuccess, init.Error?.ToString());
        var loop = ActivatorUtilities.CreateInstance<ChatLoop>(composition.Services, new Reader(lines), composition.Root);
        await loop.RunAsync(default);
    }

    [Fact]
    public async Task End_to_end_the_agent_receives_the_template_and_load_skill_accepts_the_name_it_carries()
    {
        var client = new ScriptedClient().Call("load_skill", "skillName", "demo").Say("skill applied, all good");
        await using var composition = Compose(client);
        WriteSkill(composition.UserSkills, "demo", "Demo skill for tests", "Always answer with DEMO-BODY-77.");

        await RunLoopAsync(composition, "/skills", "/Demo   fix \"the  thing\"  now");

        var output = composition.Console.Output;
        Assert.Contains("demo  user     Demo skill for tests", output);
        Assert.Contains("Running skill demo (user).", output);

        // one turn, two model calls: the tool call and the answer
        Assert.Equal(2, client.Requests.Count);
        Assert.Contains(With("demo", "fix \"the  thing\"  now"), client.UserTexts(0));   // one whole message, exactly this
        Assert.Contains("<name>demo</name>", client.Seen(0));                         // advertised under the same name
        Assert.Contains("Always answer with DEMO-BODY-77.", client.ToolResults(1));   // load_skill ran without a prompt and found it
        Assert.Contains("skill applied, all good", output);

        var host = composition.Get<SessionHost>();
        Assert.Equal(AgentMode.Plan, host.Mode);
        var usage = composition.Get<SessionUsage>();
        Assert.Equal(1, usage.Turns);
        Assert.Equal(200, usage.InputTokens);
        Assert.Equal(14, usage.OutputTokens);
        var saved = Assert.Single(await host.ListAsync(default));   // the session history has the turn
        Assert.StartsWith("Use the skill \"demo\"", saved.Title);
        Assert.Contains("USER: Use the skill \"demo\"", composition.Get<SessionJournal>().Render());
    }

    [Fact]
    public async Task End_to_end_declined_project_skills_are_neither_listed_nor_runnable()
    {
        var client = new ScriptedClient();
        await using var composition = Compose(client);
        WriteSkill(Path.Combine(composition.Root, ".ass", "skills"), "proj", "Project skill", "PROJECT-BODY");

        await RunLoopAsync(composition, "/skills", "/proj do it", "/skill proj do it");   // the test console is not interactive: trust is declined

        var output = string.Join(' ', composition.Console.Lines.Select(l => l.Trim()));
        Assert.Contains("No skills available.", output);
        Assert.Contains("were not loaded: the set is not trusted. Restart Ass to be asked again.", output);
        Assert.Contains("Unknown command /proj.", output);
        Assert.Contains("Unknown skill 'proj'.", output);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task End_to_end_a_trusted_project_skill_runs_and_a_user_skill_of_the_same_name_comes_first()
    {
        var client = new ScriptedClient().Call("load_skill", "skillName", "shared").Say("done one").Call("load_skill", "skillName", "proj").Say("done two");
        await using var composition = Compose(client);
        var projectDir = Path.Combine(composition.Root, ".ass", "skills");
        WriteSkill(projectDir, "proj", "Project skill", "PROJECT-BODY-1");
        WriteSkill(projectDir, "shared", "Project version", "SHARED-FROM-PROJECT");
        WriteSkill(composition.UserSkills, "shared", "User version", "SHARED-FROM-USER");
        await composition.Get<ISkillTrustStore>().TrustAsync($"{projectDir}#{composition.Get<ISkillSetHasher>().Compute(projectDir)}", default);

        await RunLoopAsync(composition, "/skills", "/shared", "/skill proj go");

        var output = composition.Console.Output;
        Assert.Contains("Skills (2)", output);
        Assert.Contains("proj    project  Project skill", output);
        Assert.Contains("shared  user     User version", output);
        Assert.DoesNotContain("Project version", output);
        Assert.Contains(Without("shared"), client.UserTexts(0));
        Assert.Contains("SHARED-FROM-USER", client.ToolResults(1));
        Assert.DoesNotContain("SHARED-FROM-PROJECT", client.ToolResults(1));
        Assert.Contains(With("proj", "go"), client.UserTexts(2));
        Assert.Contains("PROJECT-BODY-1", client.ToolResults(3));
        Assert.Equal(2, composition.Get<SessionUsage>().Turns);
    }

    [Fact]
    public async Task End_to_end_the_registry_of_the_container_completes_the_skills_of_the_session()
    {
        await using var composition = Compose(new ScriptedClient());
        WriteSkill(composition.UserSkills, "demo", "Demo skill for tests", "body");
        var registry = composition.Get<SlashCommandRegistry>();
        Assert.DoesNotContain(registry.Complete("/"), i => i.Value == "/demo ");   // no agent yet

        Assert.True((await composition.Get<SessionHost>().InitializeAsync(default)).IsSuccess);

        Assert.Contains(registry.Complete("/de"), i => i is { Value: "/demo ", Hint: "skill: Demo skill for tests" });
        Assert.Equal(["/skill demo "], registry.Complete("/skill d").Select(i => i.Value));
    }
}

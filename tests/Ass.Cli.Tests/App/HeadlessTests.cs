using System.Text.Json;
using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Headless;
using Ass.Cli.Hosting;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Tests.App;

/// <summary>Runs without a user: arguments, what is approved, answer and exit code.</summary>
public class HeadlessTests
{
    [Fact]
    public void Arguments_are_parsed()
    {
        Assert.Equal(new CommandLine { Path = "dir" }, CommandLine.Parse(["dir"], out _));
        Assert.Equal(new CommandLine { Path = "dir", Prompt = "do it", Mode = AgentMode.Plan, Approve = HeadlessApproval.Edits, Json = true },
            CommandLine.Parse(["-p", "do it", "dir", "--mode", "plan", "--approve", "edits", "--json"], out _));
        Assert.Equal("-", CommandLine.Parse(["--prompt", "-"], out _)!.Prompt);
    }

    [Theory]
    [InlineData("needs a value", "-p")]
    [InlineData("Invalid value", "-p", " ")]
    [InlineData("Invalid value", "-p", "x", "--mode", "fast")]
    [InlineData("Invalid value", "-p", "x", "--approve", "7")]
    [InlineData("needs -p", "--json")]
    [InlineData("needs -p", "dir", "--approve", "all")]
    [InlineData("Unknown option", "-p", "x", "--yolo")]
    [InlineData("Unexpected argument", "-p", "x", "a", "b")]
    public void Senseless_arguments_are_refused(string problem, params string[] args)
    {
        Assert.Null(CommandLine.Parse(args, out var error));
        Assert.Contains(problem, error);
    }

    [Theory]
    [InlineData(HeadlessApproval.None, "edit_file", false)]
    [InlineData(HeadlessApproval.Edits, "edit_file", true)]
    [InlineData(HeadlessApproval.Edits, "apply_refactoring", true)]
    [InlineData(HeadlessApproval.Edits, "delete_path", false)]
    [InlineData(HeadlessApproval.Edits, "run_shell", false)]
    [InlineData(HeadlessApproval.Edits, "git_commit", false)]
    [InlineData(HeadlessApproval.All, "run_shell", true)]
    [InlineData(HeadlessApproval.All, "mode_set", false)]
    public void Approval_follows_the_command_line(HeadlessApproval approve, string tool, bool allowed) =>
        Assert.Equal(allowed, new HeadlessApprovalHandler(approve).Allows(tool));

    private sealed class Script(params ChatMessage[] answers) : IChatClient, IChatClientFactory
    {
        private readonly Queue<ChatMessage> _answers = new(answers);
        public List<string> Prompts { get; } = [];
        public Result<IChatClient> Create(AssSettings settings) => Result<IChatClient>.Ok(this);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            Prompts.Add(string.Join("\n", messages.Select(m => m.Text)));
            if (!_answers.TryDequeue(out var next)) throw new InvalidOperationException("endpoint down");
            return Task.FromResult(new ChatResponse(next) { Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 } });
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var u in (await GetResponseAsync(messages, options, ct)).ToChatResponseUpdates()) yield return u;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static ChatMessage Say(string text) => new(ChatRole.Assistant, text);
    private static ChatMessage Write(string path) => new(ChatRole.Assistant,
        [new TextContent("I will write it."), new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["path"] = path, ["content"] = "hello" })]);

    private static async Task<(HeadlessResult Result, string Progress, string? File)> RunAsync(Script script, AgentMode mode, HeadlessApproval approve)
    {
        await using var app = new TestComposition(s =>
        {
            s.AddSingleton<IChatClientFactory>(script);
            s.AddSingleton<IApprovalHandler>(new HeadlessApprovalHandler(approve));
        });
        var host = app.Get<SessionHost>();
        Assert.True((await host.InitializeAsync(default)).IsSuccess);
        var progress = new StringWriter();
        var result = await new HeadlessRunner(host, app.Get<WorkspaceInvalidator>(), app.Get<SessionUsage>(), app.Get<SecretRegistry>(), progress).RunAsync("write a note", mode, default);
        var file = Path.Combine(app.Root, "note.txt");
        return (result, progress.ToString(), File.Exists(file) ? File.ReadAllText(file) : null);
    }

    [Fact]
    public async Task An_approved_edit_is_carried_out_and_the_answer_is_the_text_after_the_last_call()
    {
        var script = new Script(Write("note.txt"), Say("Written."), Say("Nothing to build."));
        var (r, progress, file) = await RunAsync(script, AgentMode.Execute, HeadlessApproval.Edits);

        Assert.Equal("hello", file);
        Assert.Equal((0, true, "Nothing to build."), (r.ExitCode, r.Success, r.Result));   // the runner asked once to verify
        Assert.Equal((1, 300L, 30L, "execute"), (r.ToolCalls, r.InputTokens, r.OutputTokens, r.Mode));
        Assert.Contains("> write_file", progress);
        Assert.Contains("non-interactive run", script.Prompts[0]);
        using var json = JsonDocument.Parse(HeadlessRunner.ToJson(r));
        Assert.Equal("Nothing to build.", json.RootElement.GetProperty("result").GetString());
        Assert.Equal(300, json.RootElement.GetProperty("inputTokens").GetInt64());
        Assert.False(json.RootElement.TryGetProperty("exitCode", out _));
    }

    [Fact]
    public async Task Something_not_approved_gives_its_own_exit_code()
    {
        var (r, progress, file) = await RunAsync(new Script(Write("note.txt"), Say("I may not write.")), AgentMode.Execute, HeadlessApproval.None);
        Assert.Null(file);
        Assert.Equal((3, true), (r.ExitCode, r.Success));
        Assert.Equal(["write_file"], r.NotApproved);
        Assert.Contains("write_file not approved", progress);
    }

    [Fact]
    public async Task Plan_mode_stays_read_only_even_with_everything_approved()
    {
        var (r, _, file) = await RunAsync(new Script(Write("note.txt"), Say("The plan.")), AgentMode.Plan, HeadlessApproval.All);
        Assert.Null(file);
        Assert.Equal((0, "The plan.", "plan"), (r.ExitCode, r.Result, r.Mode));
    }

    [Fact]
    public async Task A_failing_endpoint_is_an_error()
    {
        var (r, _, _) = await RunAsync(new Script(), AgentMode.Execute, HeadlessApproval.None);
        Assert.Equal((1, false), (r.ExitCode, r.Success));
        Assert.Contains("endpoint down", r.Error);
    }
}

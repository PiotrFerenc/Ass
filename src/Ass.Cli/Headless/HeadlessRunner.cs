using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Headless;

/// <summary>Answers approval requests when there is nobody to ask, from what the command line allows.</summary>
public sealed class HeadlessApprovalHandler(HeadlessApproval allowed) : IApprovalHandler
{
    /// <summary>Tools that change files in a way /undo can restore. Deleting, shell commands, git and packages are not among them.</summary>
    private static readonly HashSet<string> Edits = new(StringComparer.Ordinal)
    {
        ToolNames.WriteFile, ToolNames.EditFile, ToolNames.EditFiles, ToolNames.CopyPath, ToolNames.CopyPaths, ToolNames.MovePath, ToolNames.MovePaths,
        ToolNames.CreateDirectory, ToolNames.ApplyRefactoring, ToolNames.ApplySyntaxEdit, ToolNames.ApplyProjectEdit, ToolNames.ApplyFormatCode,
        ToolNames.DelegateEdits, ToolNames.ApplyDelegatedEdits,   // the agents work in copies and can do no more there than the main agent here
    };

    public ValueTask<AgentDecision> DecideAsync(ToolApprovalRequest request, CancellationToken ct) => new(Allows(request.ToolName) ? AgentDecision.Approve : AgentDecision.Reject);

    // The mode is the caller's choice (--mode): the agent never leaves plan mode by itself here, whatever else is approved.
    internal bool Allows(string tool) => tool != "mode_set" && (allowed == HeadlessApproval.All || allowed == HeadlessApproval.Edits && Edits.Contains(tool));
}

/// <summary>The outcome of a non-interactive run, as printed with --json.</summary>
public sealed record HeadlessResult(bool Success, string Result, string? Error, IReadOnlyList<string> NotApproved, string Mode, string Model, string? SessionId,
    int ToolCalls, long InputTokens, long CachedInputTokens, long OutputTokens, decimal? Cost, double Seconds)
{
    [JsonIgnore] public int ExitCode { get; init; }
}

/// <summary>Runs one request without a user: progress lines go to <paramref name="progress"/>, the answer is returned.</summary>
public sealed class HeadlessRunner(SessionHost session, WorkspaceInvalidator invalidator, SessionUsage usage, SecretRegistry secrets, TextWriter progress)
{
    internal const string Note = "[Note from the application: this is a non-interactive run. Nobody can answer questions or approve anything beyond what was allowed in advance; " +
        "make reasonable assumptions, name them in the answer, and when a call is rejected say what remains to be done.]\n\n";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ToJson(HeadlessResult result) => JsonSerializer.Serialize(result, Json);

    public async Task<HeadlessResult> RunAsync(string prompt, AgentMode mode, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        await session.SetModeAsync(mode, ct).ConfigureAwait(false);
        var answer = new StringBuilder();
        var refused = new List<string>();
        string? error = null;
        var cancelled = false;
        var calls = 0;
        await foreach (var e in session.RunTurnAsync(Note + prompt, ct).ConfigureAwait(false))
        {
            switch (e)
            {
                case TextDelta t: answer.Append(t.Text); break;
                case ToolCallStarted s:
                    answer.Clear();   // the answer is what comes after the last tool call
                    calls++;
                    invalidator.OnToolStarted(s.CallId, s.Arguments);
                    progress.WriteLine(secrets.Scrub($"> {s.ToolName} {ToolArguments.Summarize(s.Arguments)}"));
                    break;
                case ToolCallCompleted c: invalidator.OnToolCompleted(c.CallId, c.ToolName); break;
                case ApprovalResolved { Decision: AgentDecision.Reject } r:
                    if (!refused.Contains(r.ToolName)) refused.Add(r.ToolName);
                    progress.WriteLine($"! {r.ToolName} not approved");
                    break;
                case VerificationRequested: answer.Clear(); break;   // the agent answers again after building
                case HistoryPruned p: progress.WriteLine($"- trimmed {p.Results} old tool result(s) from the history"); break;
                case TurnError x: error = secrets.Scrub(x.Error.Message); progress.WriteLine("x " + error); break;
                case TurnCompleted done:
                    cancelled = done.Cancelled;
                    usage.Add(done.InputTokens, done.OutputTokens, done.LastInputTokens, done.SubAgentTokens, done.CachedInputTokens, done.ModelCalls);
                    break;
            }
        }
        if (cancelled) error ??= "cancelled";
        return new HeadlessResult(error is null, answer.ToString().Trim(), error, refused, mode.ToString().ToLowerInvariant(), session.Model, session.CurrentSessionId,
            calls, usage.InputTokens, usage.CachedInputTokens, usage.OutputTokens, usage.Cost, Math.Round(clock.Elapsed.TotalSeconds, 1))
        {
            ExitCode = cancelled ? 130 : error is not null ? 1 : refused.Count > 0 ? 3 : 0,
        };
    }
}

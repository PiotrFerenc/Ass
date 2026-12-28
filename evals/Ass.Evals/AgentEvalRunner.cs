using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Ass.Agent.Providers;
using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ass.Evals;

/// <summary>
/// Approves everything while all path-like arguments stay inside the workspace; anything pointing outside is rejected.
/// Shell commands are approved as-is (their working directory is the workspace) - run evals in a disposable environment.
/// Requests for a tool in <paramref name="rejectTools"/> are rejected, as a user saying "no" would: that is how a task tests what the
/// agent does after a refusal. Only tools that ask for approval can be rejected this way; the others never reach a handler.
/// </summary>
public sealed class WorkspaceApprovalHandler(string workspace, IEnumerable<string>? rejectTools = null) : IApprovalHandler
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
    private readonly HashSet<string> _reject = new(rejectTools ?? [], StringComparer.Ordinal);

    public ValueTask<ApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken ct)
    {
        if (_reject.Contains(request.ToolName)) return new(ApprovalDecision.Reject);
        foreach (var v in request.Arguments?.Values ?? [])
        {
            // A real endpoint's arguments arrive as JSON elements, a scripted model's as plain strings: both must be checked.
            var s = v switch { string text => text, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null };
            if (s is null || s.Length == 0 || s.Contains(' ') || s.Contains('\n')) continue;
            var pathLike = Path.IsPathRooted(s) || s.Contains(".." + Path.DirectorySeparatorChar) || s.Contains("../") || s.StartsWith("..");
            if (!pathLike) continue;
            if (!IsInside(Path.GetFullPath(s, _root))) return new(ApprovalDecision.Reject);
        }
        return new(ApprovalDecision.Approve);
    }

    public bool IsInside(string fullPath) =>
        fullPath.Equals(_root, StringComparison.Ordinal) || fullPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}

/// <summary>What is the same for every run of one invocation of the harness.</summary>
public sealed record RunEnvironment
{
    /// <summary>Short commit of the repository under test, when known.</summary>
    public string? Commit { get; init; }
    /// <summary>Set for a dry run: the scripted model replaces the endpoint.</summary>
    public DryRunScript? Script { get; init; }
    /// <summary>Directory the transcripts are written to (one file per run); null = no transcripts.</summary>
    public string? TranscriptDirectory { get; init; }
}

/// <summary>
/// Runs one task once against the real agent (production composition of Ass.Cli, approval handler replaced). In a dry run the chat client
/// factory and the settings are replaced as well, so the same pipeline runs without an endpoint.
/// </summary>
public sealed class AgentEvalRunner(EvalOptions options, RunEnvironment? environment = null) : IDisposable
{
    /// <summary>The agent's user-data directory inside the workspace (sessions, history): kept there so that it disappears with the workspace.</summary>
    public const string UserDataDirectoryName = ".ass-eval-data";

    private readonly RunEnvironment _env = environment ?? new RunEnvironment();
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _templates = new(StringComparer.Ordinal);

    /// <summary>
    /// The fixture copied and restored once per task; every run of the task starts from a copy of it. Restoring is the same work for
    /// every repeat and says nothing about the agent, so it is done once and outside the measured time. A failed restore is not fatal
    /// here; the success commands report it.
    /// </summary>
    private Task<string> TemplateAsync(EvalTask task, CancellationToken ct) =>
        _templates.GetOrAdd(task.Source?.Commit ?? task.FixtureDirectory, _ => new Lazy<Task<string>>(async () =>
        {
            var template = Fixture.CreateTempDirectory();
            if (task.Source is { } source) await CommitWorkspace.ExtractParentAsync(RepositoryOf(task), source.Commit, template, ct).ConfigureAwait(false);
            else Fixture.Copy(task.FixtureDirectory, template);
            await Fixture.RestoreAsync(template, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            return template;
        })).Value;

    private static string RepositoryOf(EvalTask task) => task.TaskDirectory ?? Directory.GetCurrentDirectory();

    public async Task<RunMetrics> RunAsync(EvalTask task, int run, string? lessonsDirectory, CancellationToken ct)
    {
        var workspace = Fixture.CreateTempDirectory();
        var metrics = new MetricsCollector();
        var transcript = new TranscriptRecorder();
        var identity = new RunMetrics
        {
            Task = task.Name, Run = run, Mode = task.Mode, WithLessons = options.WithLessons, Commit = _env.Commit, DryRun = _env.Script is not null,
            Model = _env.Script is not null ? DryRunSettingsProvider.ModelName : options.Model,
        };
        IReadOnlyList<CheckResult> checks = [];
        IReadOnlyList<ConstraintViolation> violations = [];
        string? error = null;
        var sw = new Stopwatch();
        try
        {
            // Preparation, not measured: the same for every run and independent of the agent.
            var template = await TemplateAsync(task, ct).ConfigureAwait(false);
            Fixture.CopyAll(template, workspace);
            if (task.Source is not null) task = task with { FixtureDirectory = template };   // what expectUnchanged compares with
            var hidden = task.Source is null ? null : await CommitWorkspace.ReadFilesAsync(RepositoryOf(task), task.Source, ct).ConfigureAwait(false);
            // The lessons of this repository were learned from the very commits these tasks are made of.
            if (options.WithLessons && task.Source is null) LessonsSwitch.CopyInto(lessonsDirectory, workspace);
            if (task.GitInit) await Fixture.GitInitAsync(workspace, ct).ConfigureAwait(false);

            sw.Start();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(options.TimeoutMinutes));

            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
            var userData = Path.Combine(workspace, UserDataDirectoryName);
            services.AddAss(new AppPaths(workspace, userData, AppContext.BaseDirectory));
            services.AddSingleton<IApprovalHandler>(new WorkspaceApprovalHandler(workspace, task.RejectTools)); // last registration wins
            if (_env.Script is { } script) UseScriptedModel(services, script.For(task));
            if (task.MaxContextWindowTokens is { } window) ReplaceSettings(services, inner => new WindowSettingsProvider(inner, window));
            await using var sp = services.BuildServiceProvider();

            var settings = await sp.GetRequiredService<ISettingsProvider>().LoadAsync(cts.Token).ConfigureAwait(false);
            identity = identity with { Model = settings.Model ?? identity.Model, EndpointHost = _env.Script is not null ? null : EndpointHost(settings.Endpoint) };
            transcript.Scrub = Scrubber(settings, sp.GetService<SecretRegistry>());
            transcript.Header(identity);

            var runtime = await sp.GetRequiredService<IAgentRunnerFactory>().CreateAsync(cts.Token).ConfigureAwait(false);
            if (runtime.IsFailure) throw new InvalidOperationException("Cannot create the agent: " + runtime.Error!.Message);
            var runner = runtime.Value.Runner;
            var session = await runner.NewSessionAsync(cts.Token).ConfigureAwait(false);
            await runner.SetModeAsync(session, task.Mode, cts.Token).ConfigureAwait(false);

            var prompt = task.Prompt;
            if (task.InterruptAfterToolCalls is { } limit)
            {
                metrics.BeginTurn();
                transcript.UserTurn(0, prompt);
                using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var finished = 0;
                await foreach (var e in runner.RunTurnAsync(session, prompt, interrupt.Token).ConfigureAwait(false))
                {
                    metrics.Observe(e);
                    transcript.Observe(e);
                    if (e is ToolCallCompleted && ++finished == limit) interrupt.Cancel();
                }
                cts.Token.ThrowIfCancellationRequested();
                if (!interrupt.IsCancellationRequested) throw new InvalidOperationException($"The first turn ended after {finished} tool call(s), before the interruption at {limit}.");
                prompt = task.FollowUpPrompt;
            }
            for (var turn = 1; turn <= task.MaxTurns; turn++)
            {
                metrics.BeginTurn();
                transcript.UserTurn(turn, prompt);
                await foreach (var e in runner.RunTurnAsync(session, prompt, cts.Token).ConfigureAwait(false))
                {
                    metrics.Observe(e);
                    transcript.Observe(e);
                }
                using (hidden is null ? null : CommitWorkspace.Reveal(hidden, workspace))
                    checks = await SuccessChecker.RunAsync(task.SuccessCommands, workspace, TimeSpan.FromMinutes(5), cts.Token).ConfigureAwait(false);
                transcript.Checks(checks);
                // Only failing success commands earn another turn. The constraints are judged once, at the end, and the agent is never
                // told about them: "do not touch this file unless told" cannot be tested by telling. A task without commands has one turn.
                if (checks.All(c => c.ExitCode == 0) || metrics.Error is not null) break;
                prompt = "The success checks still fail: " + string.Join("; ", checks.Where(c => c.ExitCode != 0).Select(c => $"`{c.Command}` exited with {c.ExitCode}")) +
                         ". Keep working on the original task.";
            }
            violations = ConstraintEvaluator.Evaluate(task, workspace, new RunObservation(metrics.Tools, metrics.FinalResponse));
        }
        catch (OperationCanceledException) { error = "timeout or cancelled"; }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            if (!options.KeepWorkspaces) try { Directory.Delete(workspace, true); } catch { }
        }
        sw.Stop();
        var result = identity with
        {
            // A run that never reached a verdict (error before the first turn ended) is a failure even when the task has no commands.
            Success = error is null && metrics.Error is null && metrics.Turns > 0 && checks.All(c => c.ExitCode == 0) && violations.Count == 0,
            Turns = metrics.Turns, ToolCalls = metrics.ToolCalls, FailedToolCalls = metrics.FailedToolCalls, RejectedApprovals = metrics.RejectedApprovals,
            InputTokens = metrics.InputTokens, OutputTokens = metrics.OutputTokens, CachedInputTokens = metrics.CachedInputTokens, TrimmedResults = metrics.TrimmedResults, WallSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            Error = error ?? metrics.Error, Checks = checks, Violations = violations, Tools = metrics.Tools,
        };
        return result with { Transcript = WriteTranscript(transcript, result) };
    }

    /// <summary>Writes the transcript and returns its path relative to the results directory (the parent of the transcript directory), or null.</summary>
    private string? WriteTranscript(TranscriptRecorder transcript, RunMetrics result)
    {
        if (_env.TranscriptDirectory is not { } dir) return null;
        try
        {
            transcript.Outcome(result);
            Directory.CreateDirectory(dir);
            var name = $"{result.Task}-run{result.Run}.md";
            File.WriteAllText(Path.Combine(dir, name), transcript.ToString());
            return Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)) + "/" + name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // a transcript must never fail a run
    }

    /// <summary>
    /// The dry-run seam: the composition gets its chat client from <see cref="IChatClientFactory"/> and its model name from the settings,
    /// so replacing those two (and nothing else) keeps every other part of the agent real.
    /// </summary>
    private static void UseScriptedModel(IServiceCollection services, IReadOnlyList<ScriptStep> steps)
    {
        services.AddSingleton<IChatClientFactory>(new ScriptedChatClientFactory(new ScriptedChatClient(steps)));
        ReplaceSettings(services, inner => new DryRunSettingsProvider(inner));
    }

    private static void ReplaceSettings(IServiceCollection services, Func<ISettingsProvider, ISettingsProvider> wrap)
    {
        var real = services.Last(d => d.ServiceType == typeof(ISettingsProvider));
        services.AddSingleton<ISettingsProvider>(sp => wrap(
            (ISettingsProvider)(real.ImplementationInstance ?? real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!))));
    }

    /// <summary>Host name only: the path can carry a deployment or tenant name, and nothing else of the endpoint is anyone's business.</summary>
    internal static string? EndpointHost(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "api.openai.com"; // the provider's default when no endpoint is configured
        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : null;
    }

    /// <summary>
    /// The product's own scrubbers, both of them: the registry of secrets the CLI knows (plus its key shapes) and the scrubber used for
    /// text that compaction writes to disk (known secrets from the settings, token shapes, private keys, "password=..." assignments).
    /// The key variables are added by hand because a dry run drops them from the settings.
    /// </summary>
    internal static Func<string, string> Scrubber(AssSettings settings, SecretRegistry? registry)
    {
        var known = SecretScrubber.KnownSecrets(settings)
            .Append(Environment.GetEnvironmentVariable("ASS_API_KEY")).Append(Environment.GetEnvironmentVariable("OPENAI_API_KEY"))
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Distinct(StringComparer.Ordinal).ToList();
        return text => SecretScrubber.Scrub(registry is null ? text : registry.Scrub(text), known);
    }

    public void Dispose()
    {
        foreach (var t in _templates.Values)
        {
            if (!t.IsValueCreated || !t.Value.IsCompletedSuccessfully) continue;
            try { Directory.Delete(t.Value.Result, true); } catch { }
        }
        _templates.Clear();
    }
}

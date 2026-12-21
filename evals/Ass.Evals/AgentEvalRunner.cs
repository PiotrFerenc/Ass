using System.Diagnostics;
using Ass.Agent.Runtime;
using Ass.Cli.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ass.Evals;

/// <summary>
/// Approves everything while all path-like arguments stay inside the workspace; anything pointing outside is rejected.
/// Shell commands are approved as-is (their working directory is the workspace) - run evals in a disposable environment.
/// </summary>
public sealed class WorkspaceApprovalHandler(string workspace) : IApprovalHandler
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));

    public ValueTask<ApprovalDecision> DecideAsync(ToolApprovalRequest request, CancellationToken ct)
    {
        foreach (var v in request.Arguments?.Values ?? [])
        {
            if (v is not string s || s.Length == 0 || s.Contains(' ') || s.Contains('\n')) continue;
            var pathLike = Path.IsPathRooted(s) || s.Contains(".." + Path.DirectorySeparatorChar) || s.Contains("../") || s.StartsWith("..");
            if (!pathLike) continue;
            if (!IsInside(Path.GetFullPath(s, _root))) return new(ApprovalDecision.Reject);
        }
        return new(ApprovalDecision.Approve);
    }

    public bool IsInside(string fullPath) =>
        fullPath.Equals(_root, StringComparison.Ordinal) || fullPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}

/// <summary>Runs one task once against the real agent (production composition of Ass.Cli, approval handler replaced).</summary>
public sealed class AgentEvalRunner(EvalOptions options)
{
    public async Task<RunMetrics> RunAsync(EvalTask task, int run, string? lessonsDirectory, CancellationToken ct)
    {
        var workspace = Fixture.CreateTempDirectory();
        var sw = Stopwatch.StartNew();
        var metrics = new MetricsCollector();
        IReadOnlyList<CheckResult> checks = [];
        string? error = null;
        try
        {
            Fixture.Copy(task.FixtureDirectory, workspace);
            if (options.WithLessons) LessonsSwitch.CopyInto(lessonsDirectory, workspace);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(options.TimeoutMinutes));

            // Restore before the agent exists: its workspace then loads with obj/project.assets.json present (resolved references),
            // and the success commands do not pay for the restore. A failed restore is not fatal here; the success commands report it.
            await Fixture.RestoreAsync(workspace, TimeSpan.FromMinutes(5), cts.Token).ConfigureAwait(false);

            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
            var userData = Path.Combine(workspace, ".ass-eval-data");
            services.AddAss(new AppPaths(workspace, userData, AppContext.BaseDirectory));
            services.AddSingleton<IApprovalHandler>(new WorkspaceApprovalHandler(workspace)); // last registration wins
            await using var sp = services.BuildServiceProvider();

            var runtime = await sp.GetRequiredService<IAgentRunnerFactory>().CreateAsync(cts.Token).ConfigureAwait(false);
            if (runtime.IsFailure) throw new InvalidOperationException("Cannot create the agent: " + runtime.Error!.Message);
            var runner = runtime.Value.Runner;
            var session = await runner.NewSessionAsync(cts.Token).ConfigureAwait(false);
            await runner.SetModeAsync(session, task.Mode, cts.Token).ConfigureAwait(false);

            var prompt = task.Prompt;
            for (var turn = 1; turn <= task.MaxTurns; turn++)
            {
                await foreach (var e in runner.RunTurnAsync(session, prompt, cts.Token).ConfigureAwait(false))
                    metrics.Observe(e);
                checks = await SuccessChecker.RunAsync(task.SuccessCommands, workspace, TimeSpan.FromMinutes(5), cts.Token).ConfigureAwait(false);
                if (checks.All(c => c.ExitCode == 0) || metrics.Error is not null) break;
                prompt = "The success checks still fail: " + string.Join("; ", checks.Where(c => c.ExitCode != 0).Select(c => $"`{c.Command}` exited with {c.ExitCode}")) +
                         ". Keep working on the original task.";
            }
        }
        catch (OperationCanceledException) { error = "timeout or cancelled"; }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            if (!options.KeepWorkspaces) try { Directory.Delete(workspace, true); } catch { }
        }
        sw.Stop();
        return new RunMetrics
        {
            Task = task.Name, Run = run, Mode = task.Mode, WithLessons = options.WithLessons, Model = options.Model,
            Success = error is null && metrics.Error is null && checks.Count > 0 && checks.All(c => c.ExitCode == 0),
            Turns = metrics.Turns, ToolCalls = metrics.ToolCalls, FailedToolCalls = metrics.FailedToolCalls, RejectedApprovals = metrics.RejectedApprovals,
            InputTokens = metrics.InputTokens, OutputTokens = metrics.OutputTokens, CachedInputTokens = metrics.CachedInputTokens, WallSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            Error = error ?? metrics.Error, Checks = checks,
        };
    }
}

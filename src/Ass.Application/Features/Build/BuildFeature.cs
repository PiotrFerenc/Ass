using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Build;

/// <summary>Result of <c>dotnet build</c>. RawTail is only filled when the build failed but no diagnostic could be parsed (e.g. localized output).</summary>
public sealed record BuildReport(bool Succeeded, int ExitCode, bool TimedOut, MSBuildReport Diagnostics, string? RawTail);

/// <summary>Result of <c>dotnet test</c>. BuildFailed = the build failed, so no tests ran.</summary>
public sealed record TestReport(bool Succeeded, int ExitCode, bool TimedOut, bool BuildFailed, TestRunReport Tests, MSBuildReport Build, string? RawTail);

/// <summary>Read-only: runs the allow-listed <c>dotnet build</c>. Project = optional path inside the workspace.</summary>
public sealed record BuildProjectQuery(string? Project = null, string? Configuration = null)
    : IRequest<Result<BuildReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(BuildCommands.ValidateProject(Project), BuildCommands.ValidateConfiguration(Configuration));
}

/// <summary>Read-only: runs the allow-listed <c>dotnet test</c>. Filter = a VSTest filter expression without shell metacharacters.</summary>
public sealed record RunTestsQuery(string? Project = null, string? Filter = null)
    : IRequest<Result<TestReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(BuildCommands.ValidateProject(Project), BuildCommands.ValidateFilter(Filter));
}

/// <summary>Command line construction and argument validation. Only arguments accepted by the command policy's dotnet argument check are produced.</summary>
public static class BuildCommands
{
    private static readonly Regex ProjectChars = new(@"^[A-Za-z0-9_.\-/+@]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ConfigChars = new(@"^[A-Za-z0-9_]{1,40}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FilterChars = new(@"^[A-Za-z0-9_.~=!,:+\- ]{1,200}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static Error? ValidateProject(string? project)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        var p = project.Trim();
        if (!ProjectChars.IsMatch(p)) return Error.Of(Guard.InvalidCode, "'project' may only contain letters, digits and . _ - / + @ (a path relative to the workspace).");
        if (p.StartsWith('/') || p.StartsWith('-') || p.Split('/').Contains("..")) return Error.Of(Guard.InvalidCode, "'project' must be a relative path inside the workspace.");
        return null;
    }

    public static Error? ValidateConfiguration(string? configuration) =>
        string.IsNullOrWhiteSpace(configuration) || ConfigChars.IsMatch(configuration.Trim())
            ? null : Error.Of(Guard.InvalidCode, "'configuration' must be a simple name such as Debug or Release.");

    public static Error? ValidateFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return null;
        if (!FilterChars.IsMatch(filter) || filter.Trim().StartsWith('-'))
            return Error.Of(Guard.InvalidCode, "'filter' may only contain letters, digits and . _ ~ = ! , : + - and spaces (max 200 characters); '&', '|', quotes, parentheses and shell metacharacters are not allowed. Example: FullyQualifiedName~MyClass");
        return null;
    }

    public static string Build(string? project, string? configuration)
    {
        var cmd = "dotnet build" + Target(project);
        if (!string.IsNullOrWhiteSpace(configuration)) cmd += " --configuration " + configuration.Trim();
        return cmd + " --nologo -v:q -clp:NoSummary";
    }

    public static string Test(string? project, string? filter)
    {
        var cmd = "dotnet test" + Target(project) + " --nologo";
        if (!string.IsNullOrWhiteSpace(filter)) cmd += " --filter \"" + filter.Trim() + "\"";
        return cmd;
    }

    private static string Target(string? project) => string.IsNullOrWhiteSpace(project) ? "" : " " + project.Trim();
}

internal static class BuildRunner
{
    private const int MaxOutputBytes = 1024 * 1024;
    private const int RawTailChars = 2000;
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// <paramref name="policyCommand"/> is the command the policy judges when it differs from the one that runs: coverage_run appends
    /// switches the caller cannot influence (collector, results directory under .ass/coverage) to a command that is otherwise the one
    /// run_tests would run, and it is that run_tests command the policy is asked about.
    /// </summary>
    public static async Task<Result<(ShellResult Shell, string? Root)>> Run(string command, string? project, IShellRunner runner, ICommandPolicy policy,
        ISettingsProvider settingsProvider, IWorkspaceRoot? workspace, CancellationToken ct, string? policyCommand = null)
    {
        if (!string.IsNullOrWhiteSpace(project) && workspace is not null)
        {
            var resolved = workspace.Resolve(project.Trim());
            if (resolved.IsFailure) return Result<(ShellResult, string?)>.Fail(resolved.Error!);
        }
        var evaluation = policy.Evaluate(policyCommand ?? command);
        if (evaluation.Decision != CommandDecision.Allow)
            return Result<(ShellResult, string?)>.Fail("command.denied", evaluation.Reason ?? "The command is not allowed by policy.");

        var settings = await settingsProvider.LoadAsync(ct);
        var timeout = settings.ShellTimeout > MaxTimeout ? MaxTimeout : settings.ShellTimeout;
        var r = await runner.RunAsync(new ShellRequest(command, null, timeout, MaxOutputBytes), ct);
        return r.IsFailure ? Result<(ShellResult, string?)>.Fail(r.Error!) : Result<(ShellResult, string?)>.Ok((r.Value, workspace?.RootPath));
    }

    /// <summary>What a finished <c>dotnet test</c> says: shared by run_tests and coverage_run, so both judge a run the same way.</summary>
    public static TestReport ReportTests(ShellResult shell, string? root)
    {
        var lines = MSBuildOutputParser.SplitLines(shell.Output);   // split once for both parsers
        var build = MSBuildOutputParser.ParseLines(lines, root);
        var tests = DotnetTestOutputParser.ParseLines(lines, root);
        var ok = shell.ExitCode == 0 && !shell.TimedOut && tests.Failed == 0;
        var buildFailed = !ok && !tests.SummaryFound && tests.Failures.Count == 0 && build.ErrorCount > 0;
        return new TestReport(ok, shell.ExitCode, shell.TimedOut, buildFailed, tests, build,
            !ok && !buildFailed && tests.Failures.Count == 0 ? Tail(shell.Output) : null);
    }

    public static string? Tail(string output)
    {
        var t = output.Trim();
        return t.Length == 0 ? null : t.Length <= RawTailChars ? t : "..." + t[^RawTailChars..];
    }
}

internal sealed class BuildProjectHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<BuildProjectQuery, Result<BuildReport>>
{
    public async ValueTask<Result<BuildReport>> Handle(BuildProjectQuery r, CancellationToken ct)
    {
        var run = await BuildRunner.Run(BuildCommands.Build(r.Project, r.Configuration), r.Project, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<BuildReport>.Fail(run.Error!);
        var (shell, root) = run.Value;
        var diags = MSBuildOutputParser.Parse(shell.Output, root);
        var ok = shell.ExitCode == 0 && !shell.TimedOut;
        return Result<BuildReport>.Ok(new BuildReport(ok, shell.ExitCode, shell.TimedOut, diags,
            !ok && diags.ErrorCount == 0 ? BuildRunner.Tail(shell.Output) : null));
    }
}

internal sealed class RunTestsHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<RunTestsQuery, Result<TestReport>>
{
    public async ValueTask<Result<TestReport>> Handle(RunTestsQuery r, CancellationToken ct)
    {
        var run = await BuildRunner.Run(BuildCommands.Test(r.Project, r.Filter), r.Project, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<TestReport>.Fail(run.Error!);
        return Result<TestReport>.Ok(BuildRunner.ReportTests(run.Value.Shell, run.Value.Root));
    }
}

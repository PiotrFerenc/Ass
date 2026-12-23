using System.Text.RegularExpressions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Build;

/// <summary>Result of <c>dotnet build</c>. RawTail is only filled when the build failed but no diagnostic could be parsed (e.g. localized output).</summary>
public sealed record BuildReport(bool Succeeded, int ExitCode, bool TimedOut, MSBuildReport Diagnostics, string? RawTail);

/// <summary>Result of <c>dotnet test</c>. BuildFailed = the build failed, so no tests ran.</summary>
public sealed record TestReport(bool Succeeded, int ExitCode, bool TimedOut, bool BuildFailed, TestRunReport Tests, MSBuildReport Build, string? RawTail)
{
    /// <summary>The run was fine, but the filter matched no test at all.</summary>
    public bool NothingMatched { get; init; }

    /// <summary>Of several filters those that match no test although others do. Only filled when that is certain.</summary>
    public IReadOnlyList<string> UnmatchedFilters { get; init; } = [];
}

/// <summary>Read-only: runs the allow-listed <c>dotnet build</c>. Project = optional path inside the workspace.</summary>
public sealed record BuildProjectQuery(string? Project = null, string? Configuration = null)
    : IRequest<Result<BuildReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(BuildCommands.ValidateProject(Project), BuildCommands.ValidateConfiguration(Configuration));
}

/// <summary>Read-only: runs the allow-listed <c>dotnet test</c>. Filters = VSTest filter expressions without shell metacharacters; a test runs when it matches any of them.</summary>
public sealed record RunTestsQuery(string? Project = null, IReadOnlyList<string>? Filters = null)
    : IRequest<Result<TestReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(BuildCommands.ValidateProject(Project), BuildCommands.ValidateFilters(Filters));
}

/// <summary>Command line construction and argument validation. Only arguments accepted by the command policy's dotnet argument check are produced.</summary>
public static class BuildCommands
{
    public const int MaxFilters = 20;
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
            return Error.Of(Guard.InvalidCode, "A filter may only contain letters, digits and . _ ~ = ! , : + - and spaces (max 200 characters); '&', '|', quotes, parentheses and shell metacharacters are not allowed (pass alternatives as separate filters). Example: FullyQualifiedName~MyClass");
        return null;
    }

    public static Error? ValidateFilters(IReadOnlyList<string>? filters)
    {
        if (filters is null) return null;
        if (filters.Count > MaxFilters) return Error.Of(Guard.InvalidCode, $"'filters' has {filters.Count} entries, at most {MaxFilters} are allowed.");
        // A blank entry must not be dropped: without it another set of tests would run than the one asked for.
        return filters.Any(string.IsNullOrWhiteSpace) ? Error.Of(Guard.InvalidCode, "'filters' must not contain an empty entry.")
            : filters.Select(ValidateFilter).FirstOrDefault(e => e is not null);
    }

    public static string Build(string? project, string? configuration)
    {
        var cmd = "dotnet build" + Target(project);
        if (!string.IsNullOrWhiteSpace(configuration)) cmd += " --configuration " + configuration.Trim();
        return cmd + " --nologo -v:q -clp:NoSummary";
    }

    /// <summary>The filters are joined with '|' (OR). The '|' stands inside the quoted argument, and no filter can contain a quote or a '|' of its own.</summary>
    public static string Test(string? project, IReadOnlyList<string>? filters)
    {
        var cmd = "dotnet test" + Target(project) + " --nologo";
        if (filters is { Count: > 0 }) cmd += " --filter \"" + string.Join('|', filters.Select(f => f.Trim())) + "\"";
        return cmd;
    }

    /// <summary>Lists the tests of a project that was just built by a test run.</summary>
    public static string ListBuiltTests(string? project) => "dotnet test" + Target(project) + " --no-build --list-tests --nologo";

    private static string Target(string? project) => string.IsNullOrWhiteSpace(project) ? "" : " " + project.Trim();
}

/// <summary>Finds filters that match none of the listed tests, and says nothing where the list cannot tell.</summary>
public static class FilterCheck
{
    // The list has display names. They start with the full name in xunit, but not in every framework, and a test may set its own.
    private static readonly Regex FullName = new(@"^[\w+`]+(\.[\w+`]+)+(<.*>)?(\(.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly Regex Checkable = new(@"^(?:FullyQualifiedName\s*(?<op>[~=])\s*)?(?<value>[A-Za-z0-9_.+]+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<string> Unmatched(IReadOnlyList<string> filters, IReadOnlyList<string> tests)
    {
        if (tests.Count == 0 || !tests.All(t => FullName.IsMatch(t))) return [];
        var names = tests.Select(t => t.IndexOf('(') is var i and > 0 ? t[..i] : t).ToList();
        return filters.Where(f => Checkable.Match(f.Trim()) is { Success: true } m && !names.Any(n => m.Groups["op"].Value == "="
            ? n.Equals(m.Groups["value"].Value, StringComparison.OrdinalIgnoreCase)
            : n.Contains(m.Groups["value"].Value, StringComparison.OrdinalIgnoreCase))).ToList();
    }
}

internal static class TestReports
{
    /// <summary>What a finished <c>dotnet test</c> says: shared by run_tests and run_affected_tests, so both judge a run the same way.</summary>
    public static TestReport From(CommandRun run)
    {
        var (shell, root) = run;
        var lines = MSBuildOutputParser.SplitLines(shell.Output);   // split once for both parsers
        var build = MSBuildOutputParser.ParseLines(lines, root);
        var tests = DotnetTestOutputParser.ParseLines(lines, root);
        var ok = run.Succeeded && tests.Failed == 0;
        var buildFailed = !ok && !tests.SummaryFound && tests.Failures.Count == 0 && build.ErrorCount > 0;
        return new TestReport(ok, shell.ExitCode, shell.TimedOut, buildFailed, tests, build,
            !ok && !buildFailed && tests.Failures.Count == 0 ? run.Tail() : null)
        {
            NothingMatched = ok && !tests.SummaryFound && lines.Any(l => l.Contains("No test matches the given testcase filter", StringComparison.OrdinalIgnoreCase)),
        };
    }
}

internal sealed class BuildProjectHandler(CommandExecutor commands)
    : IRequestHandler<BuildProjectQuery, Result<BuildReport>>
{
    public async ValueTask<Result<BuildReport>> Handle(BuildProjectQuery r, CancellationToken ct)
    {
        var run = await commands.RunAsync(new CommandSpec(BuildCommands.Build(r.Project, r.Configuration)) { Paths = [r.Project] }, ct);
        if (run.IsFailure) return Result<BuildReport>.Fail(run.Error!);
        var (shell, root) = run.Value;
        var diags = MSBuildOutputParser.Parse(shell.Output, root);
        var ok = run.Value.Succeeded;
        return Result<BuildReport>.Ok(new BuildReport(ok, shell.ExitCode, shell.TimedOut, diags,
            !ok && diags.ErrorCount == 0 ? run.Value.Tail() : null));
    }
}

internal sealed class RunTestsHandler(CommandExecutor commands)
    : IRequestHandler<RunTestsQuery, Result<TestReport>>
{
    public async ValueTask<Result<TestReport>> Handle(RunTestsQuery r, CancellationToken ct)
    {
        var run = await commands.RunAsync(new CommandSpec(BuildCommands.Test(r.Project, r.Filters)) { Paths = [r.Project] }, ct);
        if (run.IsFailure) return Result<TestReport>.Fail(run.Error!);
        var report = TestReports.From(run.Value);
        if (r.Filters is not { Count: > 1 } || !report.Tests.SummaryFound || report.TimedOut) return report;

        // With several filters 'dotnet test' says nothing about one that matches no test: a misspelled name would look like a passed test.
        var list = await commands.RunAsync(new CommandSpec(BuildCommands.ListBuiltTests(r.Project)) { Paths = [r.Project] }, ct);
        return list.IsFailure || !list.Value.Succeeded ? report
            : report with { UnmatchedFilters = FilterCheck.Unmatched(r.Filters, ListTestsOutputParser.Parse(list.Value.Shell.Output)) };
    }
}

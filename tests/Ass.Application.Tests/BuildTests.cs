using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Application.Tests;

public class MSBuildOutputParserTests
{
    private const string Root = "/home/dev/app";

    private const string Failing = """
        /home/dev/app/src/Core/Order.cs(12,17): error CS0103: The name 'total' does not exist in the current context [/home/dev/app/src/Core/Core.csproj]
        /home/dev/app/src/Core/Order.cs(30,9): warning CS8602: Dereference of a possibly null reference. [/home/dev/app/src/Core/Core.csproj]
        /home/dev/app/src/Web/Program.cs(5,1): error CS1002: ; expected [/home/dev/app/src/Web/Web.csproj]
        /home/dev/app/src/Core/Order.cs(12,17): error CS0103: The name 'total' does not exist in the current context [/home/dev/app/src/Core/Core.csproj]
        """;

    [Fact]
    public void Parses_errors_and_warnings_dedups_and_puts_errors_first_with_relative_paths()
    {
        var r = MSBuildOutputParser.Parse(Failing, Root);
        Assert.Equal(2, r.ErrorCount);
        Assert.Equal(1, r.WarningCount);
        Assert.Equal(3, r.Diagnostics.Count);
        Assert.All(r.Diagnostics.Take(2), d => Assert.Equal(BuildSeverity.Error, d.Severity));
        var first = r.Diagnostics[0];
        Assert.Equal(("CS0103", "src/Core/Order.cs", 12, 17), (first.Code, first.Path, first.Line, first.Column));
        Assert.Equal("The name 'total' does not exist in the current context", first.Message);
        Assert.Equal("src/Core/Core.csproj", first.Project);
        Assert.Equal("src/Web/Program.cs", r.Diagnostics[1].Path);
        Assert.Equal(BuildSeverity.Warning, r.Diagnostics[2].Severity);
    }

    [Fact]
    public void Restore_failure_without_line_is_parsed()
    {
        var r = MSBuildOutputParser.Parse("/home/dev/app/src/Core/Core.csproj : error NU1101: Unable to find package Foo.Bar. No packages exist with this id in source(s): nuget.org [/home/dev/app/src/Core/Core.csproj]\n", Root);
        var d = Assert.Single(r.Diagnostics);
        Assert.Equal("NU1101", d.Code);
        Assert.Equal("src/Core/Core.csproj", d.Path);
        Assert.Null(d.Line);
        Assert.StartsWith("Unable to find package", d.Message);
    }

    [Fact]
    public void Msbuild_error_without_file_has_no_path()
    {
        var d = Assert.Single(MSBuildOutputParser.Parse("MSBUILD : error MSB1009: Project file does not exist.", Root).Diagnostics);
        Assert.Equal("MSB1009", d.Code);
        Assert.Null(d.Path);
    }

    [Fact]
    public void Handles_msbuild_prefix_windows_paths_and_range_locations()
    {
        var r = MSBuildOutputParser.Parse("  1>C:\\w\\app\\A.cs(3,4,3,9): error CS0246: The type or namespace name 'X' could not be found\r\n", "C:\\w\\app");
        var d = Assert.Single(r.Diagnostics);
        Assert.Equal(("A.cs", 3, 4), (d.Path, d.Line, d.Column));
    }

    [Fact]
    public void Caps_diagnostics_and_reports_omitted_count_with_errors_kept_first()
    {
        var text = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"/home/dev/app/W{i}.cs({i},1): warning CS0168: unused {i}")
            .Concat(Enumerable.Range(1, 70).Select(i => $"/home/dev/app/E{i}.cs({i},1): error CS0103: missing {i}")));
        var r = MSBuildOutputParser.Parse(text, Root);
        Assert.Equal(50, r.Diagnostics.Count);
        Assert.All(r.Diagnostics, d => Assert.Equal(BuildSeverity.Error, d.Severity));
        Assert.Equal(70, r.ErrorCount);
        Assert.Equal(40, r.WarningCount);
        Assert.Equal(60, r.Omitted);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Build succeeded.")]
    [InlineData("Compilação com êxito.\nErro de compilação em Arquivo.cs(1,2): erro CS1002: ; esperado")]
    [InlineData("error CS1002: ; expected")]
    [InlineData("(1,2): error : ")]
    [InlineData(": error X1:")]
    [InlineData("\u0000\u0001 weird (((( ))) error warning : : :")]
    public void Unusual_lines_do_not_crash(string? text) => Assert.Equal(0, MSBuildOutputParser.Parse(text, Root).ErrorCount);

    [Fact]
    public void Success_output_with_only_warnings()
    {
        var r = MSBuildOutputParser.Parse("/home/dev/app/A.cs(1,1): warning CS0219: The variable 'x' is assigned but its value is never used [/home/dev/app/App.csproj]", Root);
        Assert.Equal(0, r.ErrorCount);
        Assert.Equal(1, r.WarningCount);
    }
}

public class DotnetTestOutputParserTests
{
    private const string Failing = """
        Determining projects to restore...
        All projects are up-to-date for restore.
          Failed Shop.Tests.OrderTests.Total_adds_tax(rate: 0.23) [12 ms]
          Error Message:
           Assert.Equal() Failure: Values differ
        Expected: 123
        Actual:   100
          Stack Trace:
             at Shop.Tests.OrderTests.Total_adds_tax(Double rate) in /home/dev/app/tests/Shop.Tests/OrderTests.cs:line 42
             at System.RuntimeMethodHandle.InvokeMethod(Object target)

          Failed Shop.Tests.OrderTests.Empty_cart [3 ms]
          Error Message:
           System.InvalidOperationException : Sequence contains no elements
          Stack Trace:
             at System.Linq.ThrowHelper.ThrowNoElementsException()

        Failed!  - Failed:     2, Passed:    10, Skipped:     1, Total:    13, Duration: 51 ms - Shop.Tests.dll (net10.0)
        """;

    [Fact]
    public void Parses_failures_with_message_and_first_stack_location()
    {
        var r = DotnetTestOutputParser.Parse(Failing, "/home/dev/app");
        Assert.True(r.SummaryFound);
        Assert.Equal((2, 10, 1, 13), (r.Failed, r.Passed, r.Skipped, r.Total));
        Assert.Equal(2, r.Failures.Count);
        var f = r.Failures[0];
        Assert.Equal("Shop.Tests.OrderTests.Total_adds_tax(rate: 0.23)", f.Name);
        Assert.Contains("Values differ", f.Message);
        Assert.Contains("Expected: 123", f.Message);
        Assert.Equal(("tests/Shop.Tests/OrderTests.cs", 42), (f.Path, f.Line));
        Assert.Null(r.Failures[1].Path);
        Assert.Contains("Sequence contains no elements", r.Failures[1].Message);
    }

    [Fact]
    public void All_green()
    {
        var r = DotnetTestOutputParser.Parse("Passed!  - Failed:     0, Passed:    13, Skipped:     0, Total:    13, Duration: 51 ms - Shop.Tests.dll (net10.0)", null);
        Assert.True(r.SummaryFound);
        Assert.Equal((0, 13, 13), (r.Failed, r.Passed, r.Total));
        Assert.Empty(r.Failures);
    }

    [Fact]
    public void Sums_multiple_assemblies_and_dedups_failures()
    {
        var one = "  Failed A.T [1 ms]\n  Error Message:\n   boom\n  Stack Trace:\n     at A.T() in /r/A.cs:line 3\n\nFailed!  - Failed:     1, Passed:     1, Skipped:     0, Total:     2, Duration: 1 ms - A.dll (net10.0)\n";
        var r = DotnetTestOutputParser.Parse(one + one, "/r");
        Assert.Equal((2, 2, 4), (r.Failed, r.Passed, r.Total));
        Assert.Single(r.Failures);
    }

    [Fact]
    public void Build_failure_before_tests_has_no_summary()
    {
        var r = DotnetTestOutputParser.Parse("/home/dev/app/A.cs(1,1): error CS1002: ; expected [/home/dev/app/App.csproj]\n", null);
        Assert.False(r.SummaryFound);
        Assert.Empty(r.Failures);
    }

    [Fact]
    public void Truncates_long_messages_and_caps_failures()
    {
        var text = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"  Failed T.M{i} [1 ms]\n  Error Message:\n   {new string('x', 1000)}\n"))
            + "\nFailed!  - Failed:    40, Passed:     0, Skipped:     0, Total:    40, Duration: 1 ms - T.dll (net10.0)";
        var r = DotnetTestOutputParser.Parse(text);
        Assert.Equal(30, r.Failures.Count);
        Assert.Equal(10, r.OmittedFailures);
        Assert.Equal(40, r.Failed);
        Assert.All(r.Failures, f => Assert.True(f.Message!.Length <= 403));
    }

    [Fact]
    public void Parses_testing_platform_style_output()
    {
        var r = DotnetTestOutputParser.Parse("failed Ns.C.M (12ms)\n  Assert fails\n  from /r/C.cs:7\nTest run summary: Failed!\n  total: 3\n  failed: 1\n  succeeded: 2\n  skipped: 0\n", "/r");
        Assert.True(r.SummaryFound);
        Assert.Equal((1, 2, 3), (r.Failed, r.Passed, r.Total));
        Assert.Equal("Ns.C.M", Assert.Single(r.Failures).Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Falha  - Reprovado: 1, Aprovado: 2")]
    [InlineData("  Failed \n  Failed [x]\n  Failed!  - Failed: 99999999999999999999, Passed: 1, Skipped: 0, Total: 1")]
    [InlineData("  Error Message:\n   orphan\n  Stack Trace:\n     at X in :line 9")]
    public void Unusual_output_does_not_crash(string? text) => Assert.NotNull(DotnetTestOutputParser.Parse(text));
}

public class BuildHandlerTests
{
    private sealed class ScriptedShell(int exit, string output) : IShellRunner
    {
        public List<ShellRequest> Requests { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest r, CancellationToken ct)
        { Requests.Add(r); return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output, false, false, TimeSpan.Zero))); }
    }

    private sealed class Policy(CommandDecision d) : ICommandPolicy
    {
        public CommandEvaluation Evaluate(string command) => new(d, "no");
    }

    private sealed class Root : IWorkspaceRoot
    {
        public string RootPath => "/home/dev/app";
        public Result<string> Resolve(string path) => path.Contains("outside") ? Result<string>.Fail("path.outside_root", "outside") : Result<string>.Ok(RootPath + "/" + path);
        public string ToRelative(string absolutePath) => absolutePath;
    }

    private static (IMediator, ScriptedShell) Create(int exit, string output, CommandDecision d = CommandDecision.Allow, bool root = true)
    {
        var shell = new ScriptedShell(exit, output);
        var s = new ServiceCollection();
        s.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        s.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        s.AddSingleton<IShellRunner>(shell);
        s.AddSingleton<IBackgroundShell, FakeBackgroundShell>();
        s.AddSingleton<IKnowledgeBase>(new NoKnowledgeBase());
        s.AddSingleton<IOpenSpec>(new NoOpenSpec());
        s.AddSingleton<IRepoMapSource, EmptyRepoMapSource>();
        s.AddSingleton<ICodeSearch, RecordingCodeSearch>();
        s.AddSingleton<ICommandPolicy>(new Policy(d));
        s.AddSingleton<ISettingsProvider>(new FakeSettings(new AssSettings()));
        s.AddSingleton<IFileSystem>(new FakeFileSystem());
        s.AddSingleton<IPathOperations, NoPathOperations>();
        s.AddSingleton<IGitService>(new FakeGit());
        s.AddSingleton<ICheckpointService>(new FakeCheckpoints());
        s.AddSingleton<IWorktreeService, NoWorktrees>();
        s.AddSingleton<ICodeNavigation>(new FakeNav());
        s.AddSingleton<IDiagnosticsService>(new FakeDiagnostics());
        s.AddSingleton<IRefactoringService>(new FakeRefactoring());
        s.AddSingleton<ICodeGenerators, FakeCodeGenerators>();
        s.AddSingleton<ISyntaxEditor>(new FakeSyntaxEditor());
        s.AddSingleton<IProjectService>(new FakeProjectService());
        s.AddSingleton<IProjectMemory>(new FakeMemory("mem"));
        s.AddSingleton<ISessionStore>(new FakeSessions());
        if (root) s.AddSingleton<IWorkspaceRoot>(new Root());
        s.AddSingleton<ILessonStore>(new FakeLessonStore());
        s.AddApplication();
        return (s.BuildServiceProvider().GetRequiredService<IMediator>(), shell);
    }

    [Fact]
    public async Task Build_builds_the_command_line_and_parses_diagnostics()
    {
        var (m, shell) = Create(1, "/home/dev/app/src/A.cs(2,3): error CS0103: nope [/home/dev/app/src/A.csproj]\n");
        var r = await m.Send(new BuildProjectQuery("src/A.csproj", "Release"));
        Assert.True(r.IsSuccess);
        Assert.Equal("dotnet build src/A.csproj --configuration Release --nologo -v:q -clp:NoSummary", shell.Requests.Single().Command);
        Assert.False(r.Value.Succeeded);
        var d = Assert.Single(r.Value.Diagnostics.Diagnostics);
        Assert.Equal("src/A.cs", d.Path);
        Assert.Null(r.Value.RawTail);
    }

    [Fact]
    public async Task Build_without_arguments_and_success()
    {
        var (m, shell) = Create(0, "");
        var r = await m.Send(new BuildProjectQuery());
        Assert.Equal("dotnet build --nologo -v:q -clp:NoSummary", shell.Requests.Single().Command);
        Assert.True(r.Value.Succeeded);
    }

    [Fact]
    public async Task Build_failure_with_unparseable_output_returns_raw_tail()
    {
        var (m, _) = Create(1, "Falha na compilação (localized)");
        var r = await m.Send(new BuildProjectQuery());
        Assert.False(r.Value.Succeeded);
        Assert.Contains("localized", r.Value.RawTail);
    }

    [Theory]
    [InlineData("../x.csproj")]
    [InlineData("/etc/x.csproj")]
    [InlineData("a b.csproj")]
    [InlineData("a.csproj;ls")]
    [InlineData("-p:Foo=1")]
    [InlineData("$(x)")]
    public async Task Build_rejects_unsafe_project_paths(string project)
    {
        var (m, shell) = Create(0, "");
        Assert.True((await m.Send(new BuildProjectQuery(project))).IsFailure);
        Assert.Empty(shell.Requests);
    }

    [Fact]
    public async Task Build_rejects_path_outside_workspace_and_bad_configuration()
    {
        var (m, shell) = Create(0, "");
        Assert.Equal("path.outside_root", (await m.Send(new BuildProjectQuery("outside/x.csproj"))).Error!.Code);
        Assert.True((await m.Send(new BuildProjectQuery(null, "Debug;rm"))).IsFailure);
        Assert.Empty(shell.Requests);
    }

    [Theory]
    [InlineData(CommandDecision.Deny)]
    [InlineData(CommandDecision.RequireApproval)]
    public async Task Commands_not_allowed_by_policy_are_not_run(CommandDecision d)
    {
        var (m, shell) = Create(0, "", d);
        Assert.True((await m.Send(new BuildProjectQuery())).IsFailure);
        Assert.True((await m.Send(new RunTestsQuery())).IsFailure);
        Assert.Empty(shell.Requests);
    }

    [Fact]
    public async Task Tests_pass_filter_as_single_quoted_argument()
    {
        var (m, shell) = Create(0, "Passed!  - Failed:     0, Passed:     3, Skipped:     0, Total:     3, Duration: 1 ms - T.dll (net10.0)");
        var r = await m.Send(new RunTestsQuery("tests/T/T.csproj", ["FullyQualifiedName~Shop.Orders", "Name=B"]));
        Assert.Equal("dotnet test tests/T/T.csproj --nologo --filter \"FullyQualifiedName~Shop.Orders|Name=B\"", shell.Requests[0].Command);
        Assert.Equal("dotnet test tests/T/T.csproj --no-build --list-tests --nologo", shell.Requests[1].Command);
        Assert.True(r.Value.Succeeded);
        Assert.Equal(3, r.Value.Tests.Passed);
        Assert.Empty(r.Value.UnmatchedFilters);   // no list, no claim
    }

    [Theory]
    [InlineData("A&B")]
    [InlineData("A|B")]
    [InlineData("A\"; ls; \"")]
    [InlineData("$(id)")]
    [InlineData("`id`")]
    [InlineData("A;B")]
    [InlineData("A>b")]
    [InlineData("A\nB")]
    [InlineData("A(B)")]
    [InlineData("--logger")]
    public async Task Tests_reject_filters_with_metacharacters(string filter)
    {
        var (m, shell) = Create(0, "");
        Assert.True((await m.Send(new RunTestsQuery(null, [filter]))).IsFailure);
        Assert.True((await m.Send(new RunTestsQuery(null, ["Name=Ok", filter]))).IsFailure);
        Assert.Empty(shell.Requests);
    }

    [Theory]
    [InlineData("FullyQualifiedName~ATests", false)]
    [InlineData("fullyqualifiedname~atests", false)]
    [InlineData("ATests", false)]
    [InlineData("Ns.ATests.X", false)]
    [InlineData("FullyQualifiedName=Ns.ATests.X", false)]
    [InlineData("FullyQualifiedName=Ns.ATests", true)]
    [InlineData("FullyQualifiedName~Typo", true)]
    [InlineData("Name=Typo", false)]                       // the list does not show what 'Name' is
    [InlineData("FullyQualifiedName!=Typo", false)]
    public void A_filter_that_matches_no_listed_test_is_found(string filter, bool unmatched) =>
        Assert.Equal(unmatched ? [filter] : [], FilterCheck.Unmatched([filter, "BTests"], ["Ns.ATests.X", "Ns.BTests.Y(text: \"a b.c\")"]));

    [Fact]
    public void Test_names_that_are_not_full_names_allow_no_claim()
    {
        Assert.Empty(FilterCheck.Unmatched(["Typo"], ["Ns.ATests.X", "adds 1.5 and 2"]));
        Assert.Empty(FilterCheck.Unmatched(["Typo"], ["X"]));
        Assert.Empty(FilterCheck.Unmatched(["Typo"], []));
    }

    [Fact]
    public async Task A_filter_without_any_match_is_not_a_passed_run()
    {
        var (m, _) = Create(0, "No test matches the given testcase filter `Typo` in /x/T.dll");
        Assert.True((await m.Send(new RunTestsQuery(null, ["Typo"]))).Value.NothingMatched);
    }

    [Fact]
    public void Tests_reject_a_blank_filter_and_too_many()
    {
        Assert.Null(new RunTestsQuery(null, []).Validate());
        Assert.NotNull(new RunTestsQuery(null, ["Name=A", " "]).Validate());
        Assert.Null(new RunTestsQuery(null, Enumerable.Repeat("Name=A", 20).ToList()).Validate());
        Assert.NotNull(new RunTestsQuery(null, Enumerable.Repeat("Name=A", 21).ToList()).Validate());
    }

    [Fact]
    public async Task Tests_report_failures()
    {
        var (m, _) = Create(1, "  Failed T.A [1 ms]\n  Error Message:\n   boom\n  Stack Trace:\n     at T.A() in /home/dev/app/tests/A.cs:line 8\n\nFailed!  - Failed:     1, Passed:     2, Skipped:     0, Total:     3, Duration: 1 ms - T.dll (net10.0)");
        var r = (await m.Send(new RunTestsQuery())).Value;
        Assert.False(r.Succeeded);
        Assert.False(r.BuildFailed);
        Assert.Equal("tests/A.cs", Assert.Single(r.Tests.Failures).Path);
    }

    [Fact]
    public async Task Tests_report_build_failure()
    {
        var (m, _) = Create(1, "/home/dev/app/A.cs(1,1): error CS1002: ; expected [/home/dev/app/A.csproj]\n");
        var r = (await m.Send(new RunTestsQuery())).Value;
        Assert.True(r.BuildFailed);
        Assert.Equal(1, r.Build.ErrorCount);
    }

    [Fact]
    public async Task Works_without_workspace_root_registration()
    {
        var (m, shell) = Create(0, "", root: false);
        Assert.True((await m.Send(new BuildProjectQuery("src/A.csproj"))).IsSuccess);
        Assert.Single(shell.Requests);
    }
}

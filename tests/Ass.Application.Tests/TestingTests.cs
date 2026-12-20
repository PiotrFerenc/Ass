using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Application.Tests;

public class TestMappingTests
{
    private static readonly (string, string)[] Projects =
    [
        ("src/Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>"),
        ("src/Web/Web.csproj", "<Project><ItemGroup><ProjectReference Include=\"..\\Core\\Core.csproj\" /></ItemGroup></Project>"),
        ("tests/Core.Tests/Core.Tests.csproj", "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"../../src/Core/Core.csproj\" /></ItemGroup></Project>"),
        ("tests/Web.Tests/Web.Tests.csproj", "<Project><ItemGroup><PackageReference Include=\"xunit\" Version=\"1\" /><ProjectReference Include=\"../../src/Web/Web.csproj\" /></ItemGroup></Project>"),
        ("tests/Other.Tests/Other.Tests.csproj", "<Project><ItemGroup><PackageReference Include=\"xunit\" Version=\"1\" /></ItemGroup></Project>"),
    ];

    private static IReadOnlyList<TestProjectInfo> Parsed => TestMapping.ParseProjects(Projects);

    [Fact]
    public void Parses_references_and_test_projects()
    {
        var web = Parsed.Single(p => p.Path == "src/Web/Web.csproj");
        Assert.Equal(["src/Core/Core.csproj"], web.References);
        Assert.False(web.IsTest);
        Assert.Equal(3, Parsed.Count(p => p.IsTest));
    }

    [Fact]
    public void Changed_source_maps_to_directly_and_transitively_referencing_test_projects()
    {
        var plan = TestMapping.Plan(Parsed, ["src/Core/Order.cs"], narrow: false);
        Assert.Equal(["tests/Core.Tests/Core.Tests.csproj", "tests/Web.Tests/Web.Tests.csproj"], plan.Targets.Select(t => t.Project));
        Assert.All(plan.Targets, t => Assert.Null(t.Filter));
    }

    [Fact]
    public void Narrow_filters_by_changed_type_names()
    {
        var plan = TestMapping.Plan(Parsed, ["src/Core/Order.cs", "src/Core/Cart.g.cs"], narrow: true);
        Assert.All(plan.Targets, t => Assert.Equal("FullyQualifiedName~Cart|FullyQualifiedName~Order", t.Filter));
    }

    [Fact]
    public void Changed_test_file_and_project_file_and_unmapped_files()
    {
        var plan = TestMapping.Plan(Parsed, ["tests/Other.Tests/FooTests.cs", "README.md", "src/Web/Web.csproj", "tools/x.cs"], narrow: true);
        Assert.Equal(["tests/Other.Tests/Other.Tests.csproj", "tests/Web.Tests/Web.Tests.csproj"], plan.Targets.Select(t => t.Project));
        Assert.Equal("FullyQualifiedName~FooTests", plan.Targets[0].Filter);
        Assert.Null(plan.Targets[1].Filter);   // project file change: whole project
        Assert.Contains(plan.Notes, n => n.Contains("README.md"));
        Assert.Contains(plan.Notes, n => n.Contains("tools/x.cs"));
    }

    [Fact]
    public void Nothing_maps_when_no_test_project_references_the_change()
    {
        var plan = TestMapping.Plan(Parsed, ["src/Web/Program.cs"], narrow: false);
        Assert.Single(plan.Targets);   // Web.Tests
        var none = TestMapping.Plan(TestMapping.ParseProjects(Projects.Take(2)), ["src/Core/A.cs"], false);
        Assert.Empty(none.Targets);
        Assert.Contains(none.Notes, n => n.Contains("No test project references"));
    }

    [Fact]
    public void Caps_targets()
    {
        var many = Enumerable.Range(0, 12).Select(i => ($"t/T{i}/T{i}.csproj", "<Project><PackageReference Include=\"xunit\" /></Project>")).ToList();
        var plan = TestMapping.Plan(TestMapping.ParseProjects(many), many.Select(m => $"t/{m.Item1.Split('/')[1]}/A.cs"), false);
        Assert.Equal(TestMapping.MaxTargets, plan.Targets.Count);
        Assert.Equal(4, plan.OmittedTargets);
    }
}

public class TestingParserTests
{
    [Fact]
    public void List_tests_parser_reads_indented_names_after_header_and_dedups()
    {
        var text = "Build started\nTest run for /x/A.dll (.NETCoreApp,Version=v10.0)\nThe following Tests are available:\n    Ns.A.One\n    Ns.A.Two(x: 1)\n\nOther\n    ignored\nThe following Tests are available:\n    Ns.A.One\n    Ns.B.Three\n";
        Assert.Equal(["Ns.A.One", "Ns.A.Two(x: 1)", "Ns.B.Three"], ListTestsOutputParser.Parse(text));
        Assert.Empty(ListTestsOutputParser.Parse(null));
    }

    [Fact]
    public void Format_parser_reads_whitespace_and_style_issues_with_relative_paths()
    {
        var text = "Formatting code files in workspace '/r/App.csproj'.\n/r/src/A.cs(2,1): error WHITESPACE: Fix whitespace formatting. Insert '\\n'. [/r/src/App.csproj]\n/r/src/A.cs(2,1): error WHITESPACE: Fix whitespace formatting. Insert '\\n'. [/r/src/App.csproj]\n/r/src/B.cs(9,5): warning IDE0055: Fix formatting [/r/src/App.csproj]\nFormat complete in 4563ms.\n";
        var (issues, total) = FormatOutputParser.Parse(text, "/r");
        Assert.Equal(2, total);
        Assert.Equal(("src/A.cs", 2, 1, "WHITESPACE"), (issues[0].Path, issues[0].Line, issues[0].Column, issues[0].Code));
        Assert.Equal("Fix whitespace formatting. Insert '\\n'.", issues[0].Message);
        Assert.Equal("IDE0055", issues[1].Code);
        Assert.Single(FormatOutputParser.Parse(text, "/r", max: 1).Issues);
    }

    [Fact]
    public void Format_file_validation()
    {
        Assert.Null(FormatCommands.ValidateFiles(["src/A.cs"]));
        Assert.NotNull(FormatCommands.ValidateFiles([]));
        Assert.NotNull(FormatCommands.ValidateFiles(["../A.cs"]));
        Assert.NotNull(FormatCommands.ValidateFiles(["/etc/A.cs"]));
        Assert.NotNull(FormatCommands.ValidateFiles(["-A.cs"]));
        Assert.NotNull(FormatCommands.ValidateFiles(["a b.cs"]));
        Assert.NotNull(FormatCommands.ValidateFiles(["a.txt"]));
        Assert.NotNull(FormatCommands.ValidateFiles(Enumerable.Range(0, 51).Select(i => $"F{i}.cs").ToList()));
        Assert.StartsWith("dotnet format --verify-no-changes", FormatCommands.Verify(null, ["a.cs"]));
        Assert.Equal("dotnet format src/A.csproj --no-restore --include a.cs b.cs", FormatCommands.Apply("src/A.csproj", ["a.cs", "b.cs"]));
    }
}

public class TestingHandlerTests
{
    private sealed class Shell(Func<string, (int, string)> script) : IShellRunner
    {
        public List<string> Ran { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest r, CancellationToken ct)
        {
            Ran.Add(r.Command);
            var (exit, output) = script(r.Command);
            return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output, false, false, TimeSpan.Zero)));
        }
    }

    private sealed class Policy(Func<string, CommandDecision> d) : ICommandPolicy
    {
        public CommandEvaluation Evaluate(string command) => new(d(command), "no");
    }

    private sealed class Fs(Dictionary<string, string> files) : IFileSystem
    {
        public Dictionary<string, string> Files { get; } = files;
        public Task<Result<FileContent>> ReadAsync(string path, int? o, int? m, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(path, out var t) ? Result<FileContent>.Ok(new FileContent(path, t, 1, false)) : Result<FileContent>.Fail("path.not_found", "missing " + path));
        public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct) =>
            Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Ok(Files.Keys.Where(k => k.EndsWith(".csproj")).Select(k => new GlobMatch(k)).ToList()));
        public Task<Result<FileDiff>> PreviewWriteAsync(string path, string t, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> WriteAsync(string path, string t, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> PreviewEditAsync(string p, string o, string n, bool a, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> EditAsync(string p, string o, string n, bool a, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<GrepMatch>>> GrepAsync(GrepOptions o, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Git(params string[] changed) : IGitService
    {
        public Task<bool> IsRepositoryAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<Result<GitInitResult>> InitAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) =>
            Task.FromResult(Result<GitStatus>.Ok(new GitStatus("main", changed.Select(c => new GitStatusEntry(c, "M")).ToList())));
        public Task<Result<string>> DiffAsync(string? p, bool s, CancellationToken ct) => Task.FromResult(Result<string>.Ok("diff --git " + p));
        public Task<Result<string>> CommitAsync(string m, IReadOnlyList<string>? p, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> CreateBranchAsync(string n, CancellationToken ct) => throw new NotSupportedException();
    }

    private static IMediator Create(Shell shell, Fs fs, Git git, Func<string, CommandDecision>? decide = null)
    {
        var s = new ServiceCollection();
        s.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        s.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        s.AddSingleton<IShellRunner>(shell);
        s.AddSingleton<IKnowledgeBase>(new NoKnowledgeBase());
        s.AddSingleton<IOpenSpec>(new NoOpenSpec());
        s.AddSingleton<IRepoMapSource, EmptyRepoMapSource>();
        s.AddSingleton<ICommandPolicy>(new Policy(decide ?? (_ => CommandDecision.Allow)));
        s.AddSingleton<ISettingsProvider>(new FakeSettings(new AssSettings()));
        s.AddSingleton<IFileSystem>(fs);
        s.AddSingleton<IGitService>(git);
        s.AddSingleton<ICheckpointService>(new FakeCheckpoints());
        s.AddSingleton<ICodeNavigation>(new FakeNav());
        s.AddSingleton<IDiagnosticsService>(new FakeDiagnostics());
        s.AddSingleton<IRefactoringService>(new FakeRefactoring());
        s.AddSingleton<ISyntaxEditor>(new FakeSyntaxEditor());
        s.AddSingleton<ICodeGenerators, FakeCodeGenerators>();
        s.AddSingleton<IProjectService>(new FakeProjectService());
        s.AddSingleton<IProjectMemory>(new FakeMemory("mem"));
        s.AddSingleton<ISessionStore>(new FakeSessions());
        s.AddSingleton<ILessonStore>(new FakeLessonStore());
        s.AddApplication();
        return s.BuildServiceProvider().GetRequiredService<IMediator>();
    }

    private static Dictionary<string, string> Repo() => new()
    {
        ["src/Core/Core.csproj"] = "<Project/>",
        ["tests/Core.Tests/Core.Tests.csproj"] = "<Project><PackageReference Include=\"xunit\"/><ProjectReference Include=\"../../src/Core/Core.csproj\"/></Project>",
        ["src/Core/A.cs"] = "class A{}",
    };

    [Fact]
    public async Task List_tests_runs_list_tests_and_filters_names()
    {
        var shell = new Shell(_ => (0, "The following Tests are available:\n    Ns.OrderTests.Adds\n    Ns.CartTests.Empties\n"));
        var m = Create(shell, new Fs(Repo()), new Git());
        var r = await m.Send(new ListTestsQuery("tests/Core.Tests/Core.Tests.csproj", "order"));
        Assert.Equal("dotnet test tests/Core.Tests/Core.Tests.csproj --list-tests --nologo", shell.Ran.Single());
        Assert.Equal(["Ns.OrderTests.Adds"], r.Value.Tests);
        Assert.Equal(2, r.Value.Total);
        Assert.True((await m.Send(new ListTestsQuery("../x"))).IsFailure);
    }

    [Fact]
    public async Task Run_affected_tests_maps_git_changes_and_runs_only_the_test_project()
    {
        var shell = new Shell(_ => (0, "Passed!  - Failed:     0, Passed:     3, Skipped:     0, Total:     3, Duration: 1 ms - Core.Tests.dll (net10.0)"));
        var m = Create(shell, new Fs(Repo()), new Git("src/Core/A.cs", "docs/x.md"));
        var r = await m.Send(new RunAffectedTestsQuery());
        Assert.True(r.IsSuccess);
        Assert.Equal("dotnet test tests/Core.Tests/Core.Tests.csproj --nologo", shell.Ran.Single());
        Assert.Equal(3, r.Value.Runs.Single().Report.Tests.Passed);

        shell.Ran.Clear();
        var narrow = await m.Send(new RunAffectedTestsQuery(["src/Core/Order.cs"], true));
        Assert.Equal("dotnet test tests/Core.Tests/Core.Tests.csproj --nologo --filter \"FullyQualifiedName~Order\"", shell.Ran.Single());
        Assert.Equal("FullyQualifiedName~Order", narrow.Value.Runs.Single().Filter);
    }

    [Fact]
    public async Task Run_affected_tests_with_nothing_mapped_runs_nothing()
    {
        var shell = new Shell(_ => (0, ""));
        var m = Create(shell, new Fs(Repo()), new Git());
        var none = await m.Send(new RunAffectedTestsQuery());
        Assert.Empty(none.Value.Runs);
        var unmapped = await m.Send(new RunAffectedTestsQuery(["notes.md"]));
        Assert.Empty(unmapped.Value.Runs);
        Assert.Empty(shell.Ran);
    }

    [Fact]
    public async Task Format_preview_then_apply_runs_two_distinct_commands_and_detects_stale_files()
    {
        var files = Repo();
        var shell = new Shell(c => c.Contains("--verify-no-changes")
            ? (2, "/ws/src/Core/A.cs(1,9): error WHITESPACE: Fix whitespace formatting. Insert '\\s'. [/ws/src/Core/Core.csproj]\n")
            : (0, "Formatted code file"));
        // verify is allowed by policy, plain 'dotnet format' needs approval
        var m = Create(shell, new Fs(files), new Git(), c => c.Contains("--verify-no-changes") ? CommandDecision.Allow : CommandDecision.RequireApproval);

        var p = await m.Send(new PreviewFormatQuery(["src/Core/A.cs"], "src/Core/Core.csproj"));
        Assert.True(p.IsSuccess);
        Assert.NotNull(p.Value.PreviewId);
        Assert.Equal(1, p.Value.IssueCount);
        Assert.Equal("dotnet format --verify-no-changes src/Core/Core.csproj --no-restore --include src/Core/A.cs", shell.Ran.Single());

        files["src/Core/A.cs"] = "changed";
        var stale = await m.Send(new ApplyFormatCommand(p.Value));
        Assert.Equal("format.stale", stale.Error!.Code);
        Assert.Single(shell.Ran);

        files["src/Core/A.cs"] = "class A{}";
        var ok = await m.Send(new ApplyFormatCommand(p.Value));
        Assert.True(ok.IsSuccess);
        Assert.Equal("dotnet format src/Core/Core.csproj --no-restore --include src/Core/A.cs", shell.Ran[^1]);
        Assert.True(ok.Value.DiffAvailable);
    }

    [Fact]
    public async Task Format_preview_clean_failure_and_denied()
    {
        var m = Create(new Shell(_ => (0, "")), new Fs(Repo()), new Git());
        var clean = await m.Send(new PreviewFormatQuery(["src/Core/A.cs"]));
        Assert.Null(clean.Value.PreviewId);
        Assert.True(clean.Value.Succeeded);

        var bad = await Create(new Shell(_ => (1, "Unable to locate a project")), new Fs(Repo()), new Git()).Send(new PreviewFormatQuery(["src/Core/A.cs"]));
        Assert.False(bad.Value.Succeeded);
        Assert.Contains("Unable to locate", bad.Value.RawTail);

        var denied = await Create(new Shell(_ => (0, "")), new Fs(Repo()), new Git(), _ => CommandDecision.RequireApproval).Send(new PreviewFormatQuery(["src/Core/A.cs"]));
        Assert.Equal("command.denied", denied.Error!.Code);
        Assert.True((await m.Send(new PreviewFormatQuery(["missing.cs"]))).IsFailure);
        Assert.True((await m.Send(new PreviewFormatQuery([]))).IsFailure);
    }
}

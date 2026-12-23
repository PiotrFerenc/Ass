using Ass.Application.Abstractions;
using Ass.Application.Behaviors;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Features.Files;
using Ass.Application.Features.Lessons;
using Ass.Application.Features.NuGet;
using Ass.Application.Features.Plan;
using Ass.Application.Features.Shell;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Application.Tests;

/// <summary>Failure and refusal paths of handlers that the feature tests only exercise on their happy path.</summary>
public class HandlerEdgeCaseTests
{
    private sealed class Shell(Func<string, Result<ShellResult>> script) : IShellRunner
    {
        public List<ShellRequest> Requests { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest r, CancellationToken ct) { Requests.Add(r); return Task.FromResult(script(r.Command)); }
    }

    private static Result<ShellResult> Out(int exit, string output, bool timedOut = false) => Result<ShellResult>.Ok(new ShellResult(exit, output, timedOut, false, TimeSpan.Zero));

    private sealed class Root : IWorkspaceRoot
    {
        public string RootPath => "/ws";
        public Result<string> Resolve(string path) => path.Contains("outside") ? Result<string>.Fail("path.outside_root", "outside the workspace") : Result<string>.Ok("/ws/" + path.TrimStart('.', '/'));
        public string ToRelative(string absolutePath) => absolutePath["/ws/".Length..];
    }

    /// <summary>Only what the handlers under test use: existence probes, reads and (empty) globs.</summary>
    private sealed class MapFs(Func<string, Result<PathKind>>? exists = null, Dictionary<string, string>? files = null) : IFileSystem
    {
        public Dictionary<string, string> Files { get; } = files ?? [];
        public Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct) => Task.FromResult(exists!(path));
        public Task<Result<FileContent>> ReadAsync(string path, int? o, int? m, CancellationToken ct) => Task.FromResult(
            Files.TryGetValue(path, out var t) ? Result<FileContent>.Ok(new FileContent(path, t, 1, false)) : Result<FileContent>.Fail("path.not_found", path));
        public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct) => Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("fs.failed", "glob broken"));
        public Task<Result<FileDiff>> PreviewWriteAsync(string path, string t, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> WriteAsync(string path, string t, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> PreviewEditAsync(string p, string o, string n, bool a, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> EditAsync(string p, string o, string n, bool a, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<FileDiff>>> PreviewEditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<FileDiff>>> EditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<GrepMatch>>> GrepAsync(GrepOptions o, CancellationToken ct) => throw new NotSupportedException();
    }

    private static readonly ISettingsProvider Settings = new FakeSettings(new AssSettings());

    // ---- plan_verify ----

    private static async Task<PlanRefCheck> Verify(Func<string, Result<PathKind>> exists, string? file = null, string? project = null)
    {
        var r = await new PlanVerifyHandler(new MapFs(exists), new FakeNav()).Handle(new PlanVerifyQuery(file is null ? null : [file], null, project is null ? null : [project]), default);
        return Assert.Single(r.Value.Items);
    }

    private static Result<PathKind> Kind(PathKind k) => Result<PathKind>.Ok(k);
    private static Result<PathKind> Err(string code, string message) => Result<PathKind>.Fail(code, message);

    [Fact]
    public async Task A_file_the_port_reports_as_not_found_is_missing_and_a_broken_listing_only_costs_the_suggestion()
    {
        var item = await Verify(_ => Err("path.not_found", "no such file"), "src/Gone.cs");
        Assert.Equal((PlanRefStatus.Missing, "does not exist"), (item.Status, item.Note));
        Assert.Null(item.Suggestion);
    }

    [Fact]
    public async Task A_path_the_port_cannot_probe_is_rejected_with_the_reason()
    {
        var item = await Verify(_ => Err("path.invalid", "illegal characters in path"), "src/a|b.cs");
        Assert.Equal((PlanRefStatus.Rejected, "illegal characters in path"), (item.Status, item.Note));
        var project = await Verify(_ => Err("path.invalid", "illegal characters in path"), project: "src/a|b.csproj");
        Assert.Equal((PlanRefStatus.Rejected, "illegal characters in path"), (project.Status, project.Note));
    }

    [Theory]
    [InlineData("new:src/a.cs/b.cs", PlanRefStatus.Rejected, "'src/a.cs' is a file, not a directory")]
    [InlineData("new:../out/b.cs", PlanRefStatus.Rejected, "outside the workspace")]
    [InlineData("new:bad|dir/b.cs", PlanRefStatus.Rejected, "cannot probe")]
    [InlineData("new:nodir/b.cs", PlanRefStatus.Missing, "directory 'nodir' does not exist")]
    [InlineData("new:src/b.cs", PlanRefStatus.Ok, "directory exists")]
    [InlineData("new:b.cs", PlanRefStatus.Ok, "workspace root")]
    [InlineData("new:", PlanRefStatus.Rejected, "empty path")]
    [InlineData(@"new:src\b.cs", PlanRefStatus.Ok, "directory exists")]
    public async Task A_new_file_needs_an_existing_directory_inside_the_workspace(string reference, PlanRefStatus status, string note)
    {
        var item = await Verify(p => p switch
        {
            "src" => Kind(PathKind.Directory),
            "src/a.cs" => Kind(PathKind.File),
            "../out" => Err("path.outside_root", "outside"),
            "bad|dir" => Err("path.invalid", "cannot probe"),
            _ => Kind(PathKind.Missing),
        }, reference);
        Assert.Equal("new file", item.Kind);
        Assert.Equal((status, note), (item.Status, item.Note));
    }

    [Theory]
    [InlineData("src/App", PlanRefStatus.Rejected, "not a .csproj path")]
    [InlineData("src/Dir.csproj", PlanRefStatus.Rejected, "not a project file")]        // a directory with that name
    [InlineData("../x/X.csproj", PlanRefStatus.Rejected, "outside the workspace")]
    [InlineData(@"src\App\App.CSPROJ", PlanRefStatus.Ok, null)]
    public async Task A_project_reference_must_be_an_existing_csproj_file(string reference, PlanRefStatus status, string? note)
    {
        var item = await Verify(p => p switch
        {
            "src/Dir.csproj" => Kind(PathKind.Directory),
            "../x/X.csproj" => Err("path.outside_root", "outside"),
            "src/App/App.CSPROJ" => Kind(PathKind.File),
            _ => Kind(PathKind.Missing),
        }, project: reference);
        Assert.Equal("project", item.Kind);
        Assert.Equal((status, note), (item.Status, item.Note));
    }

    // ---- nuget ----

    [Fact]
    public async Task Outdated_listing_that_times_out_or_prints_no_json_is_a_failure_with_the_exit_code()
    {
        var policy = new FakePolicy();
        var timedOut = await new NuGetListOutdatedHandler(new CommandExecutor(new Shell(_ => Out(0, "{}", timedOut: true)), policy, Settings)).Handle(new NuGetListOutdatedQuery(), default);
        Assert.Equal("nuget.timeout", timedOut.Error!.Code);

        var noJson = await new NuGetListOutdatedHandler(new CommandExecutor(new Shell(_ => Out(1, "error: No assets file was found.\n")), policy, Settings)).Handle(new NuGetListOutdatedQuery(), default);
        Assert.Equal("nuget.failed", noJson.Error!.Code);
        Assert.Contains("exit code 1", noJson.Error.Message);
        Assert.Contains("No assets file was found", noJson.Error.Message);

        var silent = await new NuGetListOutdatedHandler(new CommandExecutor(new Shell(_ => Out(3, "  \n")), policy, Settings)).Handle(new NuGetListOutdatedQuery(), default);
        Assert.Contains("exit code 3", silent.Error!.Message);
        Assert.EndsWith("no output", silent.Error.Message);

        var emptyJsonFailed = await new NuGetListOutdatedHandler(new CommandExecutor(new Shell(_ => Out(1, "{ \"version\": 1, \"projects\": [] }")), policy, Settings)).Handle(new NuGetListOutdatedQuery(), default);
        Assert.Equal("nuget.failed", emptyJsonFailed.Error!.Code);
    }

    [Fact]
    public async Task Outdated_listing_runs_the_vulnerability_query_only_when_asked_and_fails_with_it()
    {
        const string empty = "{ \"version\": 1, \"projects\": [] }";
        var shell = new Shell(_ => Out(0, empty));
        var without = await new NuGetListOutdatedHandler(new CommandExecutor(shell, new FakePolicy(), Settings)).Handle(new NuGetListOutdatedQuery("src/A.csproj", true, IncludeVulnerable: false), default);
        Assert.Equal(["dotnet list src/A.csproj package --outdated --include-prerelease --format json"], shell.Requests.Select(r => r.Command));
        Assert.False(without.Value.VulnerabilitiesChecked);
        Assert.Empty(without.Value.Vulnerable);

        var failing = new Shell(c => c.Contains("--vulnerable") ? Result<ShellResult>.Fail("shell.failed", "cannot start") : Out(0, empty));
        var with = await new NuGetListOutdatedHandler(new CommandExecutor(failing, new FakePolicy(), Settings)).Handle(new NuGetListOutdatedQuery(null, false, true, true), default);
        Assert.Equal("shell.failed", with.Error!.Code);
        Assert.Equal("dotnet list package --vulnerable --include-transitive --format json", failing.Requests[^1].Command);
    }

    [Fact]
    public async Task Outdated_listing_of_a_project_outside_the_workspace_runs_nothing()
    {
        var shell = new Shell(_ => Out(0, "{}"));
        var r = await new NuGetListOutdatedHandler(new CommandExecutor(shell, new FakePolicy(), Settings, new Root())).Handle(new NuGetListOutdatedQuery("outside/A.csproj"), default);
        Assert.Equal("path.outside_root", r.Error!.Code);
        Assert.Empty(shell.Requests);
    }

    [Fact]
    public async Task Add_package_resolves_the_project_inside_the_workspace_and_reports_the_changed_files()
    {
        var fs = new MapFs(files: new() { ["src/A/A.csproj"] = "<Project>\n</Project>", ["Directory.Packages.props"] = "<Project>\n</Project>", ["src/Directory.Build.props"] = "<Project/>" });
        var shell = new Shell(_ =>
        {
            fs.Files["Directory.Packages.props"] = "<Project>\n  <PackageVersion Include=\"Serilog\" Version=\"4.0.0\" />\n</Project>";
            return Out(0, "info : PackageReference for package 'Serilog' added");
        });
        var r = (await new NuGetAddHandler(new CommandExecutor(shell, new FakePolicy(CommandDecision.RequireApproval), Settings, new Root()), fs, new Root()).Handle(new NuGetAddCommand([new(" ./src/A/A.csproj ", "Serilog", "4.0.0")]), default)).Value;
        Assert.Equal("dotnet add src/A/A.csproj package Serilog --version 4.0.0", r.Steps.Single().Command);
        Assert.Equal(r.Steps[0].Command, shell.Requests.Single().Command);
        Assert.True(r.Steps[0].Succeeded);
        Assert.Null(r.Steps[0].OutputTail);
        var change = Assert.Single(r.Changes);   // only the file that actually changed, although three were watched
        Assert.Equal("Directory.Packages.props", change.Path);
        Assert.Contains("+  <PackageVersion Include=\"Serilog\" Version=\"4.0.0\" />", change.Diff);
    }

    [Fact]
    public async Task Add_package_is_refused_outside_the_workspace_for_a_missing_project_and_when_denied()
    {
        var fs = new MapFs(files: new() { ["src/A/A.csproj"] = "<Project/>" });
        var shell = new Shell(_ => Out(0, ""));
        var outside = await new NuGetAddHandler(new CommandExecutor(shell, new FakePolicy(), Settings, new Root()), fs, new Root()).Handle(new NuGetAddCommand([new("outside/A.csproj", "Serilog")]), default);
        Assert.Equal("path.outside_root", outside.Error!.Code);

        var missing = await new NuGetAddHandler(new CommandExecutor(shell, new FakePolicy(), Settings, new Root()), fs, new Root()).Handle(new NuGetAddCommand([new("src/B/B.csproj", "Serilog")]), default);
        Assert.Equal("path.not_found", missing.Error!.Code);
        Assert.Contains("src/B/B.csproj", missing.Error.Message);

        var denied = await new NuGetAddHandler(new CommandExecutor(shell, new FakePolicy(CommandDecision.Deny), Settings), fs).Handle(new NuGetAddCommand([new("src/A/A.csproj", "Serilog")]), default);
        Assert.Equal("command.denied", denied.Error!.Code);
        Assert.Equal("nope", denied.Error.Message);
        Assert.Empty(shell.Requests);
    }

    [Fact]
    public async Task Add_package_that_fails_reports_the_output_tail_and_no_changes()
    {
        var fs = new MapFs(files: new() { ["A.csproj"] = "<Project/>" });
        var failed = (await new NuGetAddHandler(new CommandExecutor(new Shell(_ => Out(1, "error: NU1101: Unable to find package Nope.")), new FakePolicy(), Settings), fs).Handle(new NuGetAddCommand([new("A.csproj", "Nope", null, true)]), default)).Value;
        Assert.Equal("dotnet add A.csproj package Nope --prerelease", failed.Steps.Single().Command);
        Assert.False(failed.Steps[0].Succeeded);
        Assert.Equal(1, failed.Steps[0].ExitCode);
        Assert.Contains("NU1101", failed.Steps[0].OutputTail);
        Assert.Empty(failed.Changes);

        var down = await new NuGetAddHandler(new CommandExecutor(new Shell(_ => Result<ShellResult>.Fail("shell.failed", "cannot start")), new FakePolicy(), Settings), fs).Handle(new NuGetAddCommand([new("A.csproj", "Nope")]), default);
        Assert.Equal("shell.failed", down.Error!.Code);
    }

    [Fact]
    public async Task Several_packages_run_in_order_and_the_first_failure_stops_the_call()
    {
        var fs = new MapFs(files: new() { ["A.csproj"] = "<Project/>", ["B.csproj"] = "<Project/>" });
        var shell = new Shell(q =>
        {
            if (q.Contains("Bad")) return Out(1, "error: NU1101");
            fs.Files["A.csproj"] = "<Project>1</Project>";
            return Out(0, "added");
        });
        var handler = new NuGetAddHandler(new CommandExecutor(shell, new FakePolicy(), Settings), fs);
        var r = (await handler.Handle(new NuGetAddCommand([new("A.csproj", "Good"), new("B.csproj", "Bad"), new("A.csproj", "Late")]), default)).Value;
        Assert.Equal([true, false], r.Steps.Select(s => s.Succeeded));
        Assert.Equal(["dotnet add A.csproj package Late"], r.NotRun);
        Assert.Equal("A.csproj", Assert.Single(r.Changes).Path);

        // A missing project is found before anything runs.
        var before = shell.Requests.Count;
        Assert.Equal("path.not_found", (await handler.Handle(new NuGetAddCommand([new("A.csproj", "Good"), new("Missing.csproj", "Good")]), default)).Error!.Code);
        Assert.Equal(before, shell.Requests.Count);
    }

    // ---- shell ----

    [Fact]
    public async Task The_shell_handler_itself_never_runs_a_denied_command()
    {
        // the policy behavior normally stops it first; the handler must not rely on that
        var shell = new FakeShell();
        var r = await new RunShellCommandHandler(new CommandExecutor(shell, new FakePolicy(CommandDecision.Deny), Settings)).Handle(new RunShellCommand("rm -rf /"), default);
        Assert.Equal("command.denied", r.Error!.Code);
        Assert.Equal("nope", r.Error.Message);
        Assert.Equal(0, shell.Runs);
    }

    [Theory]
    [InlineData("ls", null, null, null, true)]
    [InlineData("ls", "src", 30, 1024, true)]
    [InlineData(" ", null, null, null, false)]
    [InlineData("ls\0", null, null, null, false)]
    [InlineData("ls", "sr\0c", null, null, false)]
    [InlineData("ls", null, 0, null, false)]
    [InlineData("ls", null, -5, null, false)]
    [InlineData("ls", null, null, 0, false)]
    [InlineData("ls", null, null, -1, false)]
    public void Shell_request_validation(string command, string? dir, int? timeoutSeconds, int? maxBytes, bool valid) =>
        Assert.Equal(valid, new RunShellCommand(command, dir, timeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : null, maxBytes).Validate() is null);

    // ---- checkpoint ----

    [Fact]
    public async Task Cancellation_while_the_checkpoint_is_taken_stops_the_mutation()
    {
        var turn = new TestHost().Provider.GetRequiredService<ITurnContext>();
        var ran = false;
        var behavior = new CheckpointBehavior<WriteFileCommand, Result>(turn, new CancellingCheckpoints(), NullLogger<CheckpointBehavior<WriteFileCommand, Result>>.Instance);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await behavior.Handle(new WriteFileCommand("a.cs", "t"), (_, _) => { ran = true; return ValueTask.FromResult(Result.Ok()); }, default));
        Assert.False(ran);
    }

    private sealed class CancellingCheckpoints : ICheckpointService
    {
        public Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct) => throw new OperationCanceledException();
        public Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct) => throw new NotSupportedException();
    }

    // ---- lessons ----

    /// <summary>A store whose usage-counter write throws before it returns a task (not an async method).</summary>
    private sealed class ThrowingMarkStore : ILessonStore
    {
        public string DirectoryPath => ".ass/lessons";
        public Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) => throw new NotSupportedException();
        public Task<Lesson?> GetAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<LessonSaved>> SaveAsync(LessonDraft draft, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct) => Task.FromResult<IReadOnlyList<LessonMatch>>(
            [new LessonMatch(new Lesson("l1", "t", LessonKind.Practice, "", "rule", null, [], [], DateTimeOffset.UnixEpoch, null, 0, 1, false), 3),
             new LessonMatch(new Lesson("l2", "t", LessonKind.Practice, "", "rule", null, [], [], DateTimeOffset.UnixEpoch, null, 0, 1, false), 3)]);
        public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct) => throw new UnauthorizedAccessException("read-only directory");
        public Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> RetireAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Sink : ILogger<SearchLessonsHandler>
    {
        public List<(LogLevel Level, Exception? Error, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }

    [Fact]
    public async Task A_usage_counter_write_that_throws_at_once_is_logged_and_the_search_still_answers()
    {
        var log = new Sink();
        var r = await new SearchLessonsHandler(new ThrowingMarkStore(), log).Handle(new SearchLessonsQuery("ef"), default);
        Assert.Equal(["l1", "l2"], r.Value.Select(m => m.Lesson.Id));
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<UnauthorizedAccessException>(entry.Error);
        Assert.Contains("2 lesson(s)", entry.Text);
    }
}

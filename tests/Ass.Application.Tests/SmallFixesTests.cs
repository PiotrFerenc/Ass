using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Features.Ef;
using Ass.Application.Features.Lessons;
using Ass.Application.Features.NuGet;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.Logging;

namespace Ass.Application.Tests;

public class EfRunnerTests
{
    private sealed class Shell(int exit, string output, bool timedOut = false) : IShellRunner
    {
        public Task<Result<ShellResult>> RunAsync(ShellRequest r, CancellationToken ct) =>
            Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output, timedOut, false, TimeSpan.Zero)));
    }

    private static async Task<EfRun> Run(Shell shell) =>
        (await new CommandExecutor(shell, new FakePolicy(), new FakeSettings(new AssSettings())).RunEfAsync("dotnet ef migrations list", null, null, approved: false, default)).Value;

    [Fact]
    public async Task Missing_tool_is_reported_only_for_a_failed_run()
    {
        const string text = "Could not execute because the specified command or file was not found.";
        Assert.True((await Run(new Shell(1, text))).ToolMissing);
        Assert.True((await Run(new Shell(0, text, timedOut: true))).ToolMissing);
        // a successful run whose output merely mentions the phrase (e.g. a migration or log text)
        Assert.False((await Run(new Shell(0, "20240101_Init\ninfo: dotnet-ef cache entry not found, rebuilding"))).ToolMissing);
        Assert.False((await Run(new Shell(1, "Build failed."))).ToolMissing);
    }
}

public class LineDiffTests
{
    private static string Lines(int count, Func<int, string>? line = null) => string.Join('\n', Enumerable.Range(0, count).Select(i => line?.Invoke(i) ?? "line " + i));

    [Fact]
    public void Prints_only_the_changed_lines()
    {
        var before = "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"A\" Version=\"1\" />\n  </ItemGroup>\n</Project>";
        var after = "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"A\" Version=\"2\" />\n    <PackageReference Include=\"B\" Version=\"1\" />\n  </ItemGroup>\n</Project>";
        Assert.Equal(
            "--- a.csproj\n+++ a.csproj\n+     <PackageReference Include=\"A\" Version=\"2\" />\n+     <PackageReference Include=\"B\" Version=\"1\" />\n-     <PackageReference Include=\"A\" Version=\"1\" />",
            LineDiff.Unified("a.csproj", before, after).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Handles_identical_empty_inserted_and_removed_content()
    {
        Assert.Equal("--- f\n+++ f", LineDiff.Unified("f", "a\nb", "a\nb").ReplaceLineEndings("\n"));
        Assert.Equal("--- f\n+++ f\n+ b", LineDiff.Unified("f", "a\nc", "a\nb\nc").ReplaceLineEndings("\n"));
        Assert.Equal("--- f\n+++ f\n- b", LineDiff.Unified("f", "a\nb\nc", "a\nc").ReplaceLineEndings("\n"));
        Assert.Equal("--- f\n+++ f\n+ a", LineDiff.Unified("f", "a", "a\na").ReplaceLineEndings("\n"));          // head and tail overlap
        Assert.Equal("--- f\n+++ f\n+ y\n- x", LineDiff.Unified("f", "x", "y").ReplaceLineEndings("\n"));
        Assert.Equal("--- f\n+++ f\n+ b\n- a", LineDiff.Unified("f", "k\r\na\r\nz", "k\nb\nz").ReplaceLineEndings("\n"));
    }

    [Fact]
    public void One_changed_line_in_a_large_file_is_diffed_and_too_large_files_are_refused()
    {
        var before = Lines(3000);
        var after = Lines(3000, i => i == 1500 ? "changed" : "line " + i);
        var before0 = GC.GetAllocatedBytesForCurrentThread();
        var diff = LineDiff.Unified("big.props", before, after);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before0;
        Assert.Equal("--- big.props\n+++ big.props\n+ changed\n- line 1500", diff.ReplaceLineEndings("\n"));
        Assert.True(allocated < 4_000_000, $"allocated {allocated} bytes");   // the full table would be about 36 MB
        Assert.Contains("too large", LineDiff.Unified("big.props", Lines(3001), after));
    }
}

public class SearchLessonsTests
{
    private sealed class SlowStore(Task gate) : ILessonStore
    {
        public string DirectoryPath => ".ass/lessons";
        public List<string> Used { get; } = [];
        public CancellationToken MarkToken { get; private set; }
        public Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) => throw new NotSupportedException();
        public Task<Lesson?> GetAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<LessonSaved>> SaveAsync(LessonDraft draft, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LessonMatch>>(query == "nothing" ? [] :
                [new LessonMatch(new Lesson("l1", "t", LessonKind.Practice, "", "rule", null, [], [], DateTimeOffset.UnixEpoch, null, 0, 1, false), 3)]);
        public async Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct)
        {
            MarkToken = ct;
            await gate;                               // the "disk write"; faults when the gate faults
            Used.AddRange(ids);
        }
        public Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> RetireAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Sink : ILogger<SearchLessonsHandler>
    {
        public List<(LogLevel Level, Exception? Error, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { lock (Entries) Entries.Add((logLevel, exception, formatter(state, exception))); }
    }

    [Fact]
    public async Task Result_does_not_wait_for_the_usage_counter_write()
    {
        var gate = new TaskCompletionSource();
        var store = new SlowStore(gate.Task);
        var log = new Sink();
        using var cts = new CancellationTokenSource();
        var r = await new SearchLessonsHandler(store, log).Handle(new SearchLessonsQuery("ef"), cts.Token);
        Assert.Equal("l1", Assert.Single(r.Value).Lesson.Id);
        Assert.Empty(store.Used);                     // returned while the write is still pending
        Assert.False(store.MarkToken.CanBeCanceled);  // cancelling the request must not abort the counter write

        gate.SetResult();
        Assert.Equal(["l1"], store.Used);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task Failed_usage_counter_write_is_logged_and_does_not_fail_the_search()
    {
        var gate = new TaskCompletionSource();
        var log = new Sink();
        var r = await new SearchLessonsHandler(new SlowStore(gate.Task), log).Handle(new SearchLessonsQuery("ef"), default);
        Assert.True(r.IsSuccess);
        gate.SetException(new IOException("disk full"));
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<IOException>(entry.Error);

        // a store that fails before it returns a task is logged the same way
        var sync = new Sink();
        var failed = new TaskCompletionSource();
        failed.SetException(new IOException("disk"));
        Assert.True((await new SearchLessonsHandler(new SlowStore(failed.Task), sync).Handle(new SearchLessonsQuery("ef"), default)).IsSuccess);
        Assert.IsType<IOException>(Assert.Single(sync.Entries).Error);
    }

    [Fact]
    public async Task No_hits_writes_nothing()
    {
        var store = new SlowStore(Task.CompletedTask);
        Assert.Empty((await new SearchLessonsHandler(store, new Sink()).Handle(new SearchLessonsQuery("nothing"), default)).Value);
        Assert.False(store.MarkToken.CanBeCanceled);
        Assert.Empty(store.Used);
    }
}

public class OutputParserSharingTests
{
    private const string Output =
        "  Determining projects to restore...\r\n" +
        "/ws/src/A.cs(2,3): ERROR CS0103: nope [/ws/src/A.csproj]\r\n" +
        "/ws/src/A.cs(4,1): Warning CS0168: unused [/ws/src/A.csproj]\r\n" +
        "a line that says error but is no diagnostic\r\n" +
        "  Failed Ns.T.M [3 ms]\r\n  Error Message:\r\n   boom\r\n" +
        "Failed!  - Failed:     1, Passed:     2, Skipped:     0, Total:     3, Duration: 1 ms - T.dll (net10.0)\r\n";

    [Fact]
    public void Pre_filter_keeps_diagnostics_in_any_letter_case()
    {
        var r = MSBuildOutputParser.Parse(Output, "/ws");
        Assert.Equal((1, 1), (r.ErrorCount, r.WarningCount));
        Assert.Equal(["CS0103", "CS0168"], r.Diagnostics.Select(d => d.Code));
        Assert.Equal("src/A.cs", r.Diagnostics[0].Path);
    }

    [Fact]
    public void Parsers_give_the_same_result_for_text_and_for_shared_lines()
    {
        var lines = MSBuildOutputParser.SplitLines(Output);
        Assert.Equal(MSBuildOutputParser.Parse(Output, "/ws").Diagnostics, MSBuildOutputParser.ParseLines(lines, "/ws").Diagnostics);
        var a = DotnetTestOutputParser.Parse(Output, "/ws");
        var b = DotnetTestOutputParser.ParseLines(lines, "/ws");
        Assert.Equal((a.Passed, a.Failed, a.Total, a.SummaryFound), (b.Passed, b.Failed, b.Total, b.SummaryFound));
        Assert.Equal(a.Failures, b.Failures);
        Assert.Equal("boom", Assert.Single(b.Failures).Message);
        Assert.Equal([""], MSBuildOutputParser.SplitLines(null));
    }
}

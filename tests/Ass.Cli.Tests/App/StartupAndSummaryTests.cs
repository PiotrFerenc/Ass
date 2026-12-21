using Ass.Agent.Runtime;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Startup;
using Ass.Cli.Tests.Ui;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ass.Cli.Tests.App;

public class StartupAndSummaryTests
{
    // ---- host configuration ----

    [Fact]
    public void Host_reads_no_configuration_files_and_watches_nothing()
    {
        var builder = CliProgram.CreateHostBuilder(_ => null);
        var providers = ((IConfigurationRoot)builder.Configuration).Providers.ToList();
        Assert.DoesNotContain(providers, p => p is FileConfigurationProvider);
        Assert.Contains(providers, p => p is Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationProvider);
        Assert.True(builder.Environment.IsProduction());
        Assert.Equal(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), builder.Environment.ContentRootPath.TrimEnd(Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Host_environment_follows_DOTNET_ENVIRONMENT()
    {
        Assert.True(CliProgram.CreateHostBuilder(k => k == "DOTNET_ENVIRONMENT" ? "Development" : null).Environment.IsDevelopment());
        Assert.True(CliProgram.CreateHostBuilder(k => k == "DOTNET_ENVIRONMENT" ? "  " : null).Environment.IsProduction());
    }

    [Fact]
    public async Task Host_builds_and_starts_with_logging_and_environment_variables_in_configuration()
    {
        var builder = CliProgram.CreateHostBuilder(_ => null);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IHostLifetime, DetachedHostLifetime>();
        using var host = builder.Build();
        await host.StartAsync();
        Assert.NotNull(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("x"));
        Assert.Equal(Environment.GetEnvironmentVariable("PATH"), host.Services.GetRequiredService<IConfiguration>()["PATH"]);
        await host.StopAsync();
    }

    // ---- startup order and settings ----

    private sealed class WatchingGit(FakeWorkspace ws) : Ass.Application.Abstractions.IGitService
    {
        public int PrefetchesWhenAsked { get; private set; } = -1;
        public Task<bool> IsRepositoryAsync(CancellationToken ct) { PrefetchesWhenAsked = ws.Prefetches; return Task.FromResult(true); }
        public Task<Result<GitInitResult>> InitAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> DiffAsync(string? path, bool staged, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> DiffPathsAsync(IReadOnlyList<string> paths, bool staged, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> CommitAsync(string message, IReadOnlyList<string>? paths, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> CreateBranchAsync(string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitWorktreeList>> ListWorktreesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitWorktreeAdded>> AddWorktreeAsync(string name, string? branch, string? baseRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitWorktreeRemoved>> RemoveWorktreeAsync(string name, bool discardChanges, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Workspace_prefetch_starts_before_the_git_check()
    {
        var console = T.Console();
        var ws = new FakeWorkspace();
        var git = new WatchingGit(ws);
        var sut = new StartupCoordinator(console, T.Theme(console), new FakeSettings(new AssSettings { Model = "m", ApiKey = "sk-test-secret-123456" }), git, ws,
            [new FakeProvider("openai")], new AppPaths("/work/proj", "/data/ass", "/opt/ass"), new SecretRegistry());
        var r = await sut.RunAsync(default);
        Assert.True(r.ShouldRun);
        Assert.Equal(1, git.PrefetchesWhenAsked);
        Assert.Equal(1, ws.Prefetches);
    }

    // ---- short summaries of long values ----

    private static string OldShorten(string value, int max)
    {
        var text = value.ReplaceLineEndings(" ");
        return text.Length > max ? text[..(max - 1)] + "…" : text;
    }

    private static string OldOneLine(string? s, int max)
    {
        var one = string.Join(' ', (s ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return one.Length <= max ? one : one[..(max - 1)] + "…";
    }

    public static TheoryData<string> Values() => new()
    {
        "", "short", "a\nb", "a\r\nb\r\n", "\n\n\n", "  padded  \n\t next \r\n\r\n last  ",
        new string('x', 59), new string('x', 60), new string('x', 61), new string('x', 5000),
        string.Concat(Enumerable.Repeat("\r\n", 200)) + "tail", string.Concat(Enumerable.Repeat("ab\r\n", 500)),
        new string('x', 59) + "\r\nrest", new string('x', 58) + "\r\n\r\nrest", new string(' ', 300) + "after spaces\nx",
        string.Concat(Enumerable.Repeat("  \n", 400)) + "late content " + new string('y', 400),
        "ERROR [edit.no_match]: nope\n" + new string('z', 20_000),
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void Shortening_a_value_from_its_start_gives_the_same_summary(string value)
    {
        foreach (var max in new[] { 2, 10, 60, 70, 80, 120, 300, 700 })
        {
            Assert.Equal(OldShorten(value, max), ToolArguments.Shorten(value, max));
            Assert.Equal(OldOneLine(value, max), SessionJournal.OneLine(value, max));
        }
    }

    [Fact]
    public void Summary_and_journal_shorten_long_arguments_and_results()
    {
        var summary = ToolArguments.Summarize(new Dictionary<string, object?> { ["path"] = "a.cs", ["content"] = "line1\r\n" + new string('c', 10_000), ["n"] = null });
        Assert.Equal("path=a.cs, content=line1 " + new string('c', 53) + "…, n=null", summary);
        Assert.Equal("", SessionJournal.OneLine(null, 5));

        var j = new SessionJournal();
        j.RecordUser("go");
        j.Record(new ToolCallStarted("1", "shell", new Dictionary<string, object?> { ["command"] = "echo " + new string('a', 500) }));
        j.Record(new ToolCallCompleted("1", "shell", "first\n\n  second  \n" + new string('r', 10_000), false));
        Assert.Contains("TOOL shell(command=echo " + new string('a', 64) + "…) -> first second " + new string('r', 66) + "…", j.Render());
    }

    // ---- diffs ----

    [Fact]
    public void Diff_stat_reads_several_diffs_like_one_joined_diff()
    {
        const string a = "diff --git a/a b/a\r\n--- a/a\r\n+++ b/a\r\n@@ -1 +1,2 @@\r\n-x\r\n+y\r\n+z\r\n";
        const string b = "diff --git a/b b/b\n--- a/b\n+++ b/b\n@@ -1 +0,0 @@\n-gone\ndiff --git a/a b/a\n@@ -5 +5 @@\n+again\n";
        var joined = DiffStat.Compute(a + "\n" + b);
        var separate = DiffStat.Compute(a, b);
        Assert.Equal(joined, separate);
        Assert.Equal([new DiffStatEntry("a", 3, 1), new DiffStatEntry("b", 0, 1)], separate);
        Assert.Empty(DiffStat.Compute(null, ""));
    }

    [Fact]
    public void Collapsed_diff_counts_hidden_lines_for_any_line_ending_and_ignores_trailing_blank_lines()
    {
        foreach (var nl in new[] { "\n", "\r\n" })
        {
            var diff = "@@ -1,50 +1,50 @@" + nl + string.Join(nl, Enumerable.Range(0, 50).Select(i => $"+l{i}")) + nl + nl + nl;
            var c = T.Console();
            Assert.Equal(41, new DiffRenderer(c, T.Theme(c)).Render(diff, 10));
            Assert.Contains("41 more lines", c.Output);
            Assert.Contains("+l8", c.Output);
            Assert.DoesNotContain("+l9", c.Output);
            var full = T.Console();
            Assert.Equal(0, new DiffRenderer(full, T.Theme(full)).Render(diff, null));
            Assert.Equal(51, full.Output.TrimEnd('\n').Split('\n').Length);
        }
    }
}

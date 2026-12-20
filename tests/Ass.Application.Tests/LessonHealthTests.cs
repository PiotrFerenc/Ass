using Ass.Application.Features.Lessons;
using Ass.Application.Models;

namespace Ass.Application.Tests;

public class LessonHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    private static Lesson L(string id, string[]? paths = null, int hits = 1, int helped = 0, int misled = 0, int ageDays = 10, int? lastUsedDaysAgo = null) =>
        new(id, id, LessonKind.Practice, "", "rule", null, [], paths ?? [], Now.AddDays(-ageDays), lastUsedDaysAgo is { } d ? Now.AddDays(-d) : null, hits, 1, false, helped, misled);

    private static async Task<IReadOnlyList<StaleLesson>> Stale(TestHost host) =>
        (await host.Mediator.Send(new FindStaleLessonsQuery(Now))).Value;

    [Fact]
    public async Task Healthy_lessons_are_not_reported()
    {
        var host = new TestHost();
        host.Lessons.Items.Add(L("fine", ["src/**"], hits: 3, helped: 2, misled: 1));
        host.Lessons.Items.Add(L("fresh-unused", hits: 0, ageDays: 30));
        Assert.Empty(await Stale(host));
    }

    [Fact]
    public async Task Misleading_lessons_are_reported_only_when_they_misled_more_than_they_helped()
    {
        var host = new TestHost();
        host.Lessons.Items.Add(L("bad", misled: 2, helped: 1));
        host.Lessons.Items.Add(L("mixed", misled: 2, helped: 2));
        host.Lessons.Items.Add(L("once", misled: 1));
        var stale = Assert.Single(await Stale(host));
        Assert.Equal("bad", stale.Lesson.Id);
        Assert.Contains("misled the agent 2× (helped 1×)", Assert.Single(stale.Reasons));
    }

    [Fact]
    public async Task Lessons_with_dead_paths_are_reported_and_literal_paths_are_probed_without_a_tree_walk()
    {
        var host = new TestHost();
        host.Fs.ExistsFor = p => p switch { "src/Moved" => PathKind.Directory, "src/Kept.cs" => PathKind.File, _ => PathKind.Missing };
        host.Fs.GlobFor = p => p == "src/Moved/**" ? ["src/Moved/a.cs"] : [];
        host.Lessons.Items.Add(L("dead", ["src/Gone", "src/Gone/**/*.cs"]));
        host.Lessons.Items.Add(L("alive-dir", ["src/Moved/"]));     // literal directory, trailing slash ignored
        host.Lessons.Items.Add(L("alive-file", ["src/Kept.cs"]));
        host.Lessons.Items.Add(L("one-alive", ["src/Gone/**", "src/Moved/**"]));
        var stale = Assert.Single(await Stale(host));
        Assert.Equal("dead", stale.Lesson.Id);
        Assert.Contains("none of its paths exist any more", stale.Reasons[0]);

        // literal paths never reach the glob (a full tree walk); wildcard patterns do
        Assert.Equal(["exists:src/Gone", "glob:src/Gone/**/*.cs", "exists:src/Moved", "exists:src/Kept.cs", "glob:src/Gone/**", "glob:src/Moved/**"], host.Fs.Calls);
    }

    [Fact]
    public async Task Each_path_is_checked_once_per_request_and_an_unanswerable_probe_is_not_stale()
    {
        var host = new TestHost();
        host.Fs.ExistsFor = _ => PathKind.Missing;
        host.Fs.GlobFor = _ => [];
        host.Lessons.Items.Add(L("a", ["src/Gone", "docs/**"]));
        host.Lessons.Items.Add(L("b", ["src/Gone", "docs/**"]));
        Assert.Equal(2, (await Stale(host)).Count);
        Assert.Equal(["exists:src/Gone", "glob:docs/**"], host.Fs.Calls);

        host.Fs.Fail = Ass.Domain.Common.Error.Of("path.outside_root", "outside");
        Assert.Empty(await Stale(host));             // cannot tell: do not call it stale
    }

    [Fact]
    public async Task Lessons_that_are_never_or_no_longer_recalled_are_reported()
    {
        var host = new TestHost();
        host.Lessons.Items.Add(L("never", hits: 0, ageDays: 120));
        host.Lessons.Items.Add(L("long-idle", hits: 4, ageDays: 400, lastUsedDaysAgo: 200));
        host.Lessons.Items.Add(L("recent-use", hits: 4, ageDays: 400, lastUsedDaysAgo: 5));
        var stale = await Stale(host);
        Assert.Equal(["never", "long-idle"], stale.Select(s => s.Lesson.Id).Order(StringComparer.Ordinal).Reverse());
        Assert.Contains("never recalled in 120 days", stale.Single(s => s.Lesson.Id == "never").Reasons);
        Assert.Contains("not recalled for 200 days", stale.Single(s => s.Lesson.Id == "long-idle").Reasons);
    }
}

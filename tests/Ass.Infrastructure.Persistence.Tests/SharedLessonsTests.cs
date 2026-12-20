using Ass.Application.Models;

namespace Ass.Infrastructure.Persistence.Tests;

public class SharedLessonsTests
{
    private static LessonDraft Draft(string title, string rule, params string[] tags) =>
        new(title, LessonKind.Practice, "Adding an EF migration", rule, null, tags.Length == 0 ? ["ef"] : tags, []);

    private static Lesson Shared(string id, string title, string rule, params string[] tags) =>
        new(id, title, LessonKind.Practice, "Adding an EF migration", rule, null, tags.Length == 0 ? ["ef"] : tags, [], DateTimeOffset.UnixEpoch, null, 0, 1, false, Shared: true);

    private sealed class Setup : IDisposable
    {
        public TestEnv Env { get; } = new();
        public string SharedDir => Path.Combine(Env.Root, "shared");
        public CompositeLessonStore Store { get; }
        public Setup(bool configured = true)
        {
            Store = new CompositeLessonStore(new LessonStore(new FakeRoot(Env.Project)), new SharedLessonSource(configured ? SharedDir : null));
        }
        public void Dispose() => Env.Dispose();
    }

    [Fact]
    public async Task Publish_writes_a_shared_marker_and_never_overwrites_without_consent()
    {
        using var s = new Setup();
        var l = Shared("ef-startup", "EF startup project", "Pass --startup-project");
        Assert.True((await s.Store.PublishAsync(l, false, default)).IsSuccess);
        var file = Path.Combine(s.SharedDir, "ef-startup.md");
        Assert.Contains("scope: shared", File.ReadAllText(file));

        var again = await s.Store.PublishAsync(l with { Rule = "changed" }, false, default);
        Assert.True(again.IsFailure);
        Assert.Contains("Pass --startup-project", File.ReadAllText(file));
        Assert.True((await s.Store.PublishAsync(l with { Rule = "changed" }, true, default)).IsSuccess);
        Assert.Contains("changed", File.ReadAllText(file));
    }

    [Fact]
    public async Task Shared_lessons_are_listed_and_searched_with_the_shared_flag_and_local_wins_ties()
    {
        using var s = new Setup();
        await s.Store.PublishAsync(Shared("shared-ef", "Migrations need startup project", "Use startup project for ef"), false, default);
        await s.Store.SaveAsync(Draft("Migrations need startup project locally", "Use startup project for ef locally"), default);

        var list = await s.Store.ListAsync(false, default);
        Assert.Equal(2, list.Count);
        Assert.Contains(list, l => l.Shared && l.Id == "shared-ef");
        Assert.Contains(list, l => !l.Shared);

        var hits = await s.Store.SearchAsync("ef startup project migrations", 5, 1, default);
        Assert.Equal(2, hits.Count);
        Assert.Equal(hits[0].Score, hits[1].Score);
        Assert.False(hits[0].Lesson.Shared);
        Assert.True(hits[1].Lesson.Shared);
    }

    [Fact]
    public async Task A_higher_scoring_shared_lesson_still_beats_a_weaker_local_one()
    {
        using var s = new Setup();
        await s.Store.PublishAsync(Shared("shared-ef", "Migrations startup project", "Rule", "ef", "migrations", "startup"), false, default);
        await s.Store.SaveAsync(Draft("Unrelated", "mentions migrations once", "other"), default);
        var hits = await s.Store.SearchAsync("ef migrations startup", 5, 1, default);
        Assert.Equal("shared-ef", hits[0].Lesson.Id);
    }

    [Fact]
    public async Task Forgetting_a_shared_lesson_writes_a_local_tombstone_that_hides_it_and_leaves_the_shared_file_alone()
    {
        using var s = new Setup();
        await s.Store.PublishAsync(Shared("shared-ef", "Migrations startup project", "Use startup"), false, default);
        var sharedFile = Path.Combine(s.SharedDir, "shared-ef.md");
        var before = File.ReadAllText(sharedFile);

        Assert.True((await s.Store.RetireAsync("shared-ef", default)).IsSuccess);

        var tomb = Path.Combine(s.Env.Project, ".ass", "lessons", "shared-ef.md");
        Assert.Contains("status: retired", File.ReadAllText(tomb));
        Assert.DoesNotContain("scope: shared", File.ReadAllText(tomb));
        Assert.Empty(await s.Store.SearchAsync("migrations startup", 5, 1, default));
        Assert.Empty(await s.Store.ListAsync(false, default));
        Assert.Equal(before, File.ReadAllText(sharedFile));
    }

    [Fact]
    public async Task An_active_local_lesson_with_the_same_id_overrides_the_shared_one()
    {
        using var s = new Setup();
        await s.Store.PublishAsync(Shared("same-id", "Shared title", "Shared rule"), false, default);
        var dir = Path.Combine(s.Env.Project, ".ass", "lessons");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "same-id.md"), LessonStore.Serialize(Shared("same-id", "Local title", "Local rule") with { Shared = false }));

        var only = Assert.Single(await s.Store.ListAsync(false, default));
        Assert.Equal("Local title", only.Title);
        Assert.False(only.Shared);
    }

    [Fact]
    public async Task Ratings_and_use_never_touch_shared_files()
    {
        using var s = new Setup();
        await s.Store.PublishAsync(Shared("shared-ef", "Migrations startup", "Use startup"), false, default);
        var file = Path.Combine(s.SharedDir, "shared-ef.md");
        var before = File.ReadAllText(file);

        await s.Store.MarkUsedAsync(["shared-ef"], default);
        var rated = await s.Store.RateAsync("shared-ef", LessonVerdict.Misled, default);

        Assert.True(rated.IsFailure);
        Assert.Equal("lessons.shared_readonly", rated.Error!.Code);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.False(Directory.Exists(Path.Combine(s.Env.Project, ".ass", "lessons")));
    }

    [Fact]
    public async Task Without_a_configured_directory_nothing_shared_exists()
    {
        using var s = new Setup(configured: false);
        Assert.False(s.Store.IsConfigured);
        Assert.Empty(await s.Store.ListAsync(true, default));
        Assert.True((await s.Store.PublishAsync(Shared("x", "t", "r"), false, default)).IsFailure);
    }

    [Fact]
    public async Task The_shared_directory_is_confined_symlinked_and_oddly_named_files_are_ignored()
    {
        using var s = new Setup();
        Directory.CreateDirectory(s.SharedDir);
        var outside = Path.Combine(s.Env.Root, "outside.md");
        File.WriteAllText(outside, LessonStore.Serialize(Shared("outside", "Outside lesson", "Leaked")));
        try { File.CreateSymbolicLink(Path.Combine(s.SharedDir, "linked.md"), outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        File.WriteAllText(Path.Combine(s.SharedDir, "Bad Name.md"), LessonStore.Serialize(Shared("bad-name", "Bad name", "Rule")));
        await s.Store.PublishAsync(Shared("fine", "Fine lesson", "Rule"), false, default);

        Assert.Equal(["fine"], (await s.Store.ListAsync(false, default)).Select(l => l.Id));
        Assert.True((await s.Store.PublishAsync(Shared("../escape", "t", "r"), false, default)).IsFailure);
        Assert.False(File.Exists(Path.Combine(s.Env.Root, "escape.md")));
    }

    [Fact]
    public async Task A_symlinked_shared_directory_is_resolved_and_a_symlinked_target_file_is_not_written_through()
    {
        using var s = new Setup();
        var real = Path.Combine(s.Env.Root, "real-shared");
        Directory.CreateDirectory(real);
        var link = Path.Combine(s.Env.Root, "link-shared");
        try { Directory.CreateSymbolicLink(link, real); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var src = new SharedLessonSource(link);
        Assert.Equal(real, src.SharedDirectory);

        var victim = Path.Combine(s.Env.Root, "victim.md");
        File.WriteAllText(victim, "keep");
        File.CreateSymbolicLink(Path.Combine(real, "evil.md"), victim);
        var r = await src.PublishAsync(Shared("evil", "t", "r"), true, default);
        Assert.True(r.IsFailure);
        Assert.Equal("keep", File.ReadAllText(victim));
    }

    [Fact]
    public async Task Relative_or_blank_paths_mean_not_configured_and_tilde_expands()
    {
        Assert.False(new SharedLessonSource("relative/dir").IsConfigured);
        Assert.False(new SharedLessonSource("  ").IsConfigured);
        var home = new SharedLessonSource("~/ass-shared-test-dir");
        Assert.True(home.IsConfigured);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), home.SharedDirectory);
        Assert.Empty(await Task.FromResult(await home.LoadAllAsync(default)));
    }
}

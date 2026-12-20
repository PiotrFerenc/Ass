using System.Diagnostics;
using Ass.Application.Models;

namespace Ass.Infrastructure.Persistence.Tests;

public class LessonUsageAndCacheTests
{
    private static LessonDraft Draft(string title = "Run EF migrations with the Cli startup project", string rule = "Pass --startup-project src/Ass.Cli to dotnet ef.", params string[] tags) =>
        new(title, LessonKind.Practice, "Adding an EF migration", rule, null, tags.Length == 0 ? ["ef", "migrations"] : tags, ["src/Ass.Cli/**"]);

    private static string LessonsDir(TestEnv e) => Path.Combine(e.Project, ".ass", "lessons");
    private static string UsageFile(TestEnv e) => Path.Combine(e.Project, ".ass", "state", "lesson-usage.json");

    /// <summary>A lesson file exactly as earlier versions wrote it, counters included.</summary>
    private static string OldFile(string id, string title, int hits, string? lastUsed, string status = "active") =>
        $"---\nid: {id}\ntitle: {title}\nkind: practice\ntags: ef, migrations\npaths: \ncreated: 2026-01-01T00:00:00.0000000+00:00\nlast_used: {lastUsed}\nhits: {hits}\nconfirmations: 2\nhelped: 1\nmisled: 0\nstatus: {status}\n---\n\n## Situation\nAdding an EF migration\n\n## Rule\nUse the startup project for {id}.\n";

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task MarkUsed_writes_one_side_file_and_never_touches_the_lesson_files()
    {
        using var env = new TestEnv();
        var clock = new FixedClock(new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero));
        var store = new LessonStore(new FakeRoot(env.Project), clock);
        var a = (await store.SaveAsync(Draft(), default)).Value.Lesson.Id;
        var b = (await store.SaveAsync(Draft("Never run the UI tests without a filter", "They hang the terminal.", "tests"), default)).Value.Lesson.Id;
        var before = Directory.GetFiles(LessonsDir(env)).ToDictionary(f => f, File.ReadAllText);
        Assert.False(File.Exists(UsageFile(env)));   // nothing is written until a lesson is used

        await store.MarkUsedAsync([a, b, "missing"], default);
        clock.Now = clock.Now.AddHours(1);
        await store.MarkUsedAsync([a], default);

        Assert.Equal(before, Directory.GetFiles(LessonsDir(env)).ToDictionary(f => f, File.ReadAllText));
        Assert.Equal(before.Count, Directory.GetFiles(LessonsDir(env), "*", SearchOption.AllDirectories).Length);   // no temp files, no counters here
        var parsed = LessonUsageFile.Parse(File.ReadAllText(UsageFile(env)));
        Assert.Equal(2, parsed.Count);
        Assert.Equal(new LessonUsage(2, clock.Now), parsed[a]);
        Assert.Equal(new LessonUsage(1, clock.Now.AddHours(-1)), parsed[b]);
        Assert.Equal(["*"], File.ReadAllLines(Path.Combine(env.Project, ".ass", "state", ".gitignore")).Where(l => !l.StartsWith('#')));
        Assert.Empty(Directory.GetFiles(Path.Combine(env.Project, ".ass", "state"), "*.tmp"));

        // Every read path reports the merged values.
        Assert.Equal((2, (DateTimeOffset?)clock.Now), ((await store.GetAsync(a, default))!.Hits, (await store.GetAsync(a, default))!.LastUsed));
        Assert.Equal(2, (await store.ListAsync(false, default)).Single(l => l.Id == a).Hits);
        Assert.Equal(1, (await store.ListAsync(true, default)).Single(l => l.Id == b).Hits);
        Assert.Equal(2, (await store.SearchAsync("ef migrations", 5, 1, default)).Single(m => m.Lesson.Id == a).Lesson.Hits);

        // And so does a second store over the same workspace (a new process).
        var other = new LessonStore(new FakeRoot(env.Project));
        Assert.Equal(2, (await other.GetAsync(a, default))!.Hits);
    }

    [Fact]
    public async Task Lessons_saved_by_an_earlier_version_keep_their_counters_until_they_are_used_again()
    {
        using var env = new TestEnv();
        Directory.CreateDirectory(LessonsDir(env));
        var last = "2026-02-03T04:05:06.0000000+00:00";
        File.WriteAllText(Path.Combine(LessonsDir(env), "old-one.md"), OldFile("old-one", "Old lesson one", 7, last));
        File.WriteAllText(Path.Combine(LessonsDir(env), "old-two.md"), OldFile("old-two", "Old lesson two", 3, ""));
        var clock = new FixedClock(new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero));
        var store = new LessonStore(new FakeRoot(env.Project), clock);

        // No side file yet: the values in the lesson files apply.
        var one = (await store.GetAsync("old-one", default))!;
        Assert.Equal((7, (DateTimeOffset?)DateTimeOffset.Parse(last), 2, 1), (one.Hits, one.LastUsed, one.Confirmations, one.Helped));
        Assert.Equal([7, 3], (await store.ListAsync(false, default)).OrderBy(l => l.Id).Select(l => l.Hits));

        // Using one continues from the file's value; the other still reads from its file.
        await store.MarkUsedAsync(["old-one"], default);
        var list = (await store.ListAsync(false, default)).OrderBy(l => l.Id).ToList();
        Assert.Equal((8, (DateTimeOffset?)clock.Now), (list[0].Hits, list[0].LastUsed));
        Assert.Equal((3, (DateTimeOffset?)null), (list[1].Hits, list[1].LastUsed));
        Assert.Equal(OldFile("old-one", "Old lesson one", 7, last), File.ReadAllText(Path.Combine(LessonsDir(env), "old-one.md")));

        // An unreadable side file means "no entries", not "no lessons".
        File.WriteAllText(UsageFile(env), "{ broken");
        Assert.Equal(7, (await new LessonStore(new FakeRoot(env.Project)).GetAsync("old-one", default))!.Hits);
    }

    [Fact]
    public async Task Rating_retiring_and_merging_keep_the_counters_out_of_the_lesson_file_and_return_merged_values()
    {
        using var env = new TestEnv();
        var store = new LessonStore(new FakeRoot(env.Project));
        var id = (await store.SaveAsync(Draft(), default)).Value.Lesson.Id;
        await store.MarkUsedAsync([id], default);
        await store.MarkUsedAsync([id], default);
        var file = Path.Combine(LessonsDir(env), id + ".md");

        var rated = await store.RateAsync(id, LessonVerdict.Helped, default);
        Assert.Equal((2, 1), (rated.Value.Hits, rated.Value.Helped));
        Assert.NotNull(rated.Value.LastUsed);
        Assert.Contains("\nhits: 0\n", File.ReadAllText(file));
        Assert.Contains("\nhelped: 1\n", File.ReadAllText(file));

        var merged = await store.SaveAsync(Draft(rule: "Always pass --startup-project src/Ass.Cli."), default);
        Assert.True(merged.Value.Merged);
        Assert.Equal((2, 2, 1), (merged.Value.Lesson.Hits, merged.Value.Lesson.Confirmations, merged.Value.Lesson.Helped));
        Assert.Contains("\nhits: 0\n", File.ReadAllText(file));

        Assert.True((await store.RetireAsync(id, default)).IsSuccess);
        var retired = (await store.GetAsync(id, default))!;
        Assert.True(retired.Retired);
        Assert.Equal(2, retired.Hits);
        Assert.Contains("\nhits: 0\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task A_new_lesson_does_not_inherit_the_counters_of_a_deleted_lesson_with_the_same_id()
    {
        using var env = new TestEnv();
        var store = new LessonStore(new FakeRoot(env.Project));
        var id = (await store.SaveAsync(Draft(), default)).Value.Lesson.Id;
        await store.MarkUsedAsync([id], default);
        File.Delete(Path.Combine(LessonsDir(env), id + ".md"));
        Assert.Null(await store.GetAsync(id, default));

        var again = (await store.SaveAsync(Draft(), default)).Value.Lesson;
        Assert.Equal(id, again.Id);
        Assert.Equal(0, (await store.GetAsync(id, default))!.Hits);
        Assert.Null((await store.GetAsync(id, default))!.LastUsed);
    }

    [Fact]
    public async Task Prune_candidates_and_search_order_see_the_side_file()
    {
        using var env = new TestEnv();
        Directory.CreateDirectory(LessonsDir(env));
        File.WriteAllText(Path.Combine(LessonsDir(env), "aaa.md"), OldFile("aaa", "Startup project lesson", 0, ""));
        File.WriteAllText(Path.Combine(LessonsDir(env), "bbb.md"), OldFile("bbb", "Startup project lesson", 0, ""));
        var store = new LessonStore(new FakeRoot(env.Project));
        Assert.Equal(["aaa", "bbb"], (await store.SearchAsync("startup project", 5, 1, default)).Select(m => m.Lesson.Id));

        await store.MarkUsedAsync(["bbb"], default);   // equal score: more confirmations + hits wins
        Assert.Equal(["bbb", "aaa"], (await store.SearchAsync("startup project", 5, 1, default)).Select(m => m.Lesson.Id));
        // What /learn prune looks at: never used lessons.
        Assert.Equal(["aaa"], (await store.ListAsync(false, default)).Where(l => l.Hits == 0 && l.LastUsed is null).Select(l => l.Id));
    }

    [Fact]
    public async Task Parsed_lessons_are_cached_and_every_change_on_disk_is_picked_up()
    {
        using var env = new TestEnv();
        Directory.CreateDirectory(LessonsDir(env));
        var file = Path.Combine(LessonsDir(env), "aaa.md");
        var old = DateTime.UtcNow.AddHours(-1);
        File.WriteAllText(file, OldFile("aaa", "Startup project lesson", 1, ""));
        File.SetLastWriteTimeUtc(file, old);
        var store = new LessonStore(new FakeRoot(env.Project));
        Assert.Equal("Startup project lesson", (await store.ListAsync(false, default)).Single().Title);
        Assert.Empty(await store.SearchAsync("zzzzzzz", 5, 1, default));

        // Same size, same old timestamp: indistinguishable by design, so the cached lesson is returned. It shows the file was not read again.
        File.WriteAllText(file, OldFile("aaa", "Zzzzzzz project lesson", 1, ""));
        File.SetLastWriteTimeUtc(file, old);
        Assert.Equal("Startup project lesson", (await store.ListAsync(false, default)).Single().Title);
        Assert.Equal("Startup project lesson", (await store.GetAsync("aaa", default))!.Title);

        // A new timestamp: read again, and the search index follows.
        File.SetLastWriteTimeUtc(file, old.AddMinutes(1));
        Assert.Equal("Zzzzzzz project lesson", (await store.ListAsync(false, default)).Single().Title);
        Assert.Single(await store.SearchAsync("zzzzzzz", 5, 1, default));

        // A new size with the old timestamp.
        File.WriteAllText(file, OldFile("aaa", "Longer title for the project lesson", 1, ""));
        File.SetLastWriteTimeUtc(file, old.AddMinutes(1));
        Assert.Equal("Longer title for the project lesson", (await store.GetAsync("aaa", default))!.Title);

        // Files that appear and disappear.
        File.WriteAllText(Path.Combine(LessonsDir(env), "bbb.md"), OldFile("bbb", "Another lesson", 0, ""));
        Assert.Equal(2, (await store.ListAsync(false, default)).Count);
        File.Delete(file);
        Assert.Equal(["bbb"], (await store.ListAsync(false, default)).Select(l => l.Id));
        Assert.Null(await store.GetAsync("aaa", default));

        // A file that turns invalid, then valid again.
        File.WriteAllText(Path.Combine(LessonsDir(env), "bbb.md"), "not a lesson");
        Assert.Empty(await store.ListAsync(true, default));
        File.WriteAllText(Path.Combine(LessonsDir(env), "bbb.md"), OldFile("bbb", "Another lesson", 0, ""));
        Assert.Single(await store.ListAsync(true, default));
    }

    [Fact]
    public async Task Files_rewritten_back_to_back_with_the_same_size_are_never_served_stale()
    {
        using var env = new TestEnv();
        Directory.CreateDirectory(LessonsDir(env));
        var file = Path.Combine(LessonsDir(env), "aaa.md");
        var store = new LessonStore(new FakeRoot(env.Project));
        for (var i = 0; i < 20; i++)
        {
            File.WriteAllText(file, OldFile("aaa", $"Title number {i:00}", 0, ""));
            Assert.Equal($"Title number {i:00}", (await store.ListAsync(false, default)).Single().Title);
        }
        // The store's own writes (same size: helped 1 -> 2 -> ... -> 9) too.
        for (var i = 2; i <= 9; i++)
            Assert.Equal(i, (await store.RateAsync("aaa", LessonVerdict.Helped, default)).Value.Helped);
        Assert.Equal(9, (await store.GetAsync("aaa", default))!.Helped);
    }

    [Fact]
    public async Task With_a_shared_directory_counters_stay_local_and_shared_files_are_cached_too()
    {
        using var env = new TestEnv();
        var sharedDir = Path.Combine(env.Root, "shared");
        Directory.CreateDirectory(sharedDir);
        Directory.CreateDirectory(LessonsDir(env));
        var old = DateTime.UtcNow.AddHours(-1);
        var sharedFile = Path.Combine(sharedDir, "shared-one.md");
        File.WriteAllText(sharedFile, OldFile("shared-one", "Startup project shared", 5, ""));
        File.SetLastWriteTimeUtc(sharedFile, old);
        File.WriteAllText(Path.Combine(LessonsDir(env), "local-one.md"), OldFile("local-one", "Startup project local", 4, ""));
        var store = new CompositeLessonStore(new LessonStore(new FakeRoot(env.Project)), new SharedLessonSource(sharedDir));

        await store.MarkUsedAsync(["local-one", "shared-one"], default);
        var hits = await store.SearchAsync("startup project", 5, 1, default);
        Assert.Equal(["local-one", "shared-one"], hits.Select(m => m.Lesson.Id));
        Assert.Equal([5, 5], hits.Select(m => m.Lesson.Hits));   // local 4 + 1 from the side file; shared: its file, never counted
        Assert.True(hits[1].Lesson.Shared);
        Assert.Equal(["local-one"], LessonUsageFile.Parse(File.ReadAllText(UsageFile(env))).Keys);
        Assert.Equal(5, (await store.GetAsync("local-one", default))!.Hits);
        Assert.Equal(5, (await store.ListAsync(false, default)).Single(l => !l.Shared).Hits);

        // Shared files go through the same cache: a changed file is seen, a forgotten one is hidden by its tombstone.
        File.WriteAllText(sharedFile, OldFile("shared-one", "Renamed shared lesson about startup", 5, ""));
        Assert.Equal("Renamed shared lesson about startup", (await store.GetAsync("shared-one", default))!.Title);
        Assert.True((await store.RetireAsync("shared-one", default)).IsSuccess);
        Assert.Equal(["local-one"], (await store.SearchAsync("startup project", 5, 1, default)).Select(m => m.Lesson.Id));
        Assert.Equal(["local-one"], (await store.ListAsync(false, default)).Select(l => l.Id));
    }

    [Fact]
    public async Task A_state_directory_that_leaves_the_workspace_is_neither_read_nor_written()
    {
        using var env = new TestEnv();
        var outside = Path.Combine(env.Root, "outside-state");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Combine(env.Project, ".ass"));
        try { Directory.CreateSymbolicLink(Path.Combine(env.Project, ".ass", "state"), outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var store = new LessonStore(new FakeRoot(env.Project));
        var id = (await store.SaveAsync(Draft(), default)).Value.Lesson.Id;
        File.WriteAllText(Path.Combine(outside, "lesson-usage.json"), LessonUsageFile.Serialize(new Dictionary<string, LessonUsage> { [id] = new(99, null) }));

        await store.MarkUsedAsync([id], default);   // best effort: nothing recorded, nothing thrown

        Assert.Equal(0, (await store.GetAsync(id, default))!.Hits);
        Assert.Equal(["lesson-usage.json"], Directory.GetFiles(outside).Select(Path.GetFileName));
        Assert.Contains("99", File.ReadAllText(Path.Combine(outside, "lesson-usage.json")));
    }

    [Fact]
    public async Task Recalling_a_lesson_leaves_a_git_working_tree_clean()
    {
        using var env = new TestEnv();
        var store = new LessonStore(new FakeRoot(env.Project));
        var id = (await store.SaveAsync(Draft(), default)).Value.Lesson.Id;
        if (Git(env.Project, "init", "-q") is null) return;   // no git on this machine
        Git(env.Project, "add", "-A");
        Git(env.Project, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-qm", "lessons");
        Assert.Equal("", Git(env.Project, "status", "--porcelain", "--untracked-files=all"));

        await store.MarkUsedAsync([id], default);
        await store.SearchAsync("ef migrations", 5, 1, default);

        Assert.True(File.Exists(UsageFile(env)));
        Assert.Equal("", Git(env.Project, "status", "--porcelain", "--untracked-files=all"));
    }

    private static string? Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? o.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)} failed");
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}

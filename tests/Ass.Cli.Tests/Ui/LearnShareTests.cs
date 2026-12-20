using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Hosting;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;

namespace Ass.Cli.Tests.Ui;

public class LearnShareTests
{
    private sealed class Store(params Lesson[] items) : ILessonStore
    {
        public string DirectoryPath => ".ass/lessons";
        public Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct) => Task.FromResult<IReadOnlyList<Lesson>>(items);
        public Task<Lesson?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(l => l.Id == id));
        public Task<Result<LessonSaved>> SaveAsync(LessonDraft d, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<LessonMatch>> SearchAsync(string q, int max, int min, CancellationToken ct) => Task.FromResult<IReadOnlyList<LessonMatch>>([]);
        public Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct) => Task.CompletedTask;
        public Task<Result<Lesson>> RateAsync(string id, LessonVerdict v, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> RetireAsync(string id, CancellationToken ct) => Task.FromResult(Result.Ok());
    }

    private sealed class Shared(bool exists = false, bool configured = true) : ISharedLessons
    {
        public List<(Lesson Lesson, bool Overwrite)> Published { get; } = [];
        public bool IsConfigured => configured;
        public string? SharedDirectory => "/shared";
        public Task<bool> ExistsAsync(string id, CancellationToken ct) => Task.FromResult(exists);
        public Task<Result> PublishAsync(Lesson l, bool overwrite, CancellationToken ct) { Published.Add((l, overwrite)); return Task.FromResult(Result.Ok()); }
    }

    private static Lesson L(string id = "ef-startup", string rule = "Pass --startup-project", string[]? paths = null, bool shared = false) =>
        new(id, "Run EF with startup project", LessonKind.Practice, "adding a migration", rule, "it failed once", ["ef"], paths ?? ["src/Ass.Cli/**"],
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 5, 3, false, 2, 1, shared);

    private static async Task<(string Output, Shared Sh)> Run(string keys, Lesson? lesson, Shared? sh = null, string cmd = "/learn share ef-startup", SecretRegistry? secrets = null, bool interactive = true)
    {
        var c = T.Console(interactive);
        foreach (var k in keys) c.Input.PushCharacter(k);
        sh ??= new Shared();
        var s = new LearnTests.NoSession();
        var r = SlashCommandRegistry.CreateDefault();
        var ctx = new SlashContext(c, T.Theme(c), s, s, s, r, default, new SlashServices
        {
            Lessons = lesson is null ? new Store() : new Store(lesson), SharedLessons = sh, Secrets = secrets,
        });
        await r.TryExecuteAsync(cmd, ctx);
        return (c.Output, sh);
    }

    [Fact]
    public async Task Share_strips_paths_when_asked_resets_counters_and_publishes_after_confirmation()
    {
        var (output, sh) = await Run("yy", L());   // strip paths, copy
        var (copy, overwrite) = Assert.Single(sh.Published);
        Assert.Empty(copy.Paths);
        Assert.True(copy.Shared);
        Assert.False(overwrite);
        Assert.Equal((0, 0, 0, 1), (copy.Hits, copy.Helped, copy.Misled, copy.Confirmations));
        Assert.Null(copy.LastUsed);
        Assert.Contains("Copy to /shared", output);
        Assert.Contains("Pass --startup-project", output);
        Assert.Contains("Shared 'ef-startup'", output);
    }

    [Fact]
    public async Task Share_can_keep_the_paths()
    {
        var (_, sh) = await Run("ny", L());
        Assert.Equal(["src/Ass.Cli/**"], Assert.Single(sh.Published).Lesson.Paths);
    }

    [Fact]
    public async Task Share_scrubs_secret_like_text_and_says_so()
    {
        var secrets = new SecretRegistry();
        secrets.Register("tenant-secret-42");
        var (output, sh) = await Run("yy", L(rule: "Call with api_key=abcd1234efgh and tenant-secret-42 and sk-abcdefghijklmnopqrstuv"), secrets: secrets);
        var rule = Assert.Single(sh.Published).Lesson.Rule;
        Assert.DoesNotContain("abcd1234efgh", rule);
        Assert.DoesNotContain("tenant-secret-42", rule);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuv", rule);
        Assert.Contains("***", rule);
        Assert.Contains("secret-like text was replaced", output);
        Assert.DoesNotContain("abcd1234efgh", output);
    }

    [Fact]
    public async Task Share_declined_copies_nothing()
    {
        var (output, sh) = await Run("yn", L());
        Assert.Empty(sh.Published);
        Assert.Contains("Not shared.", output);
    }

    [Fact]
    public async Task Share_never_overwrites_without_a_second_confirmation()
    {
        var (_, no) = await Run("yyn", L(), new Shared(exists: true));
        Assert.Empty(no.Published);
        var (_, yes) = await Run("yyy", L(), new Shared(exists: true));
        Assert.True(Assert.Single(yes.Published).Overwrite);
    }

    [Fact]
    public async Task Share_refuses_unknown_shared_unconfigured_and_non_interactive()
    {
        Assert.Contains("No lesson", (await Run("", null)).Output);
        var (o1, s1) = await Run("", L(shared: true));
        Assert.Contains("already comes from the shared directory", o1);
        Assert.Empty(s1.Published);
        var (o2, s2) = await Run("", L(), new Shared(configured: false));
        Assert.Contains("Ass:SharedLessonsPath", o2);
        Assert.Empty(s2.Published);
        var (o3, s3) = await Run("yy", L(), interactive: false);
        Assert.Contains("needs an interactive console", o3);
        Assert.Empty(s3.Published);
    }

    [Fact]
    public async Task List_marks_shared_lessons()
    {
        var (output, _) = await Run("", L(shared: true), cmd: "/learn list");
        Assert.Contains("[shared]", output);
    }
}

using System.Text.Json.Nodes;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence.Tests;

public sealed class TestEnv : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ass-persist-" + Guid.NewGuid().ToString("N"));
    public string UserDir => Path.Combine(Root, "user");
    public string Project => Path.Combine(Root, "proj");
    public Dictionary<string, string?> Env { get; } = new();
    public ListLogger Log { get; } = new();
    public TestEnv() { Directory.CreateDirectory(UserDir); Directory.CreateDirectory(Project); }
    public string UserFile => Path.Combine(UserDir, "settings.json");
    public string ProjectFile => Path.Combine(Project, ".ass", "settings.json");
    public void WriteUser(string json) => File.WriteAllText(UserFile, json);
    public void WriteProject(string json) { Directory.CreateDirectory(Path.GetDirectoryName(ProjectFile)!); File.WriteAllText(ProjectFile, json); }
    internal SettingsProvider Settings() => new(new FakeRoot(Project),
        new PersistenceOptions { UserConfigDirectory = UserDir, EnvironmentReader = n => Env.GetValueOrDefault(n) }, new ListLogger<SettingsProvider>(Log));
    internal SessionStore Sessions() => new(new FakeRoot(Project), new ListLogger<SessionStore>(Log));
    public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
}

internal sealed class FakeRoot(string path) : IWorkspaceRoot
{
    public string RootPath => path;
    public Result<string> Resolve(string p) => p;
    public string ToRelative(string p) => p;
}

public sealed class ListLogger { public List<string> Messages { get; } = []; }
internal sealed class ListLogger<T>(ListLogger sink) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => sink.Messages.Add($"{logLevel}: {formatter(state, exception)}");
}

public class SettingsTests
{
    [Fact]
    public async Task Missing_files_give_defaults()
    {
        using var e = new TestEnv();
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.Null(s.ApiKey);
    }

    [Fact]
    public async Task Project_overrides_user_for_non_secret_keys_and_tolerates_comments()
    {
        using var e = new TestEnv();
        e.WriteUser("{ // c\n \"model\": \"u-model\", \"provider\": \"anthropic\", \"MaxOutputTokens\": 100, }");
        e.WriteProject("{ \"Model\": \"p-model\", \"AllowedCommands\": [\"dotnet build\"], }");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal("p-model", s.Model);
        Assert.Equal("anthropic", s.Provider);
        Assert.Equal(100, s.MaxOutputTokens);
        Assert.Equal(["dotnet build"], s.AllowedCommands);
    }

    [Fact]
    public async Task Project_secrets_are_ignored_and_warning_hides_value()
    {
        using var e = new TestEnv();
        e.WriteUser("{\"ApiKey\":\"user-key\",\"TrustedSkillSets\":[\"a#1\"]}");
        e.WriteProject("{\"ApiKey\":\"SECRET-PROJECT\",\"TrustedSkillSets\":[\"evil#2\"],\"Model\":\"m\"}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal("user-key", s.ApiKey);
        Assert.Equal(["a#1"], s.TrustedSkillSets);
        Assert.Equal("m", s.Model);
        Assert.Contains(e.Log.Messages, m => m.StartsWith("Warning") && m.Contains("ApiKey"));
        Assert.DoesNotContain(e.Log.Messages, m => m.Contains("SECRET-PROJECT"));
    }

    [Fact]
    public async Task Env_vars_override_user_key()
    {
        using var e = new TestEnv();
        e.WriteUser("{\"ApiKey\":\"file\",\"Provider\":\"openai\"}");
        e.Env["OPENAI_API_KEY"] = "env-openai";
        Assert.Equal("env-openai", (await e.Settings().LoadAsync(default)).ApiKey);
        e.Env["ASS_API_KEY"] = "env-ass";
        Assert.Equal("env-ass", (await e.Settings().LoadAsync(default)).ApiKey);
    }

    [Fact]
    public async Task Corrupt_files_fall_back_with_warning()
    {
        using var e = new TestEnv();
        e.WriteUser("{ not json");
        e.WriteProject("[1,2]");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxContextWindowTokens, s.MaxContextWindowTokens);
        Assert.True(e.Log.Messages.Count(m => m.StartsWith("Warning")) >= 2);
    }

    [Fact]
    public async Task Invalid_value_types_fall_back_to_defaults()
    {
        using var e = new TestEnv();
        e.WriteUser("{\"MaxOutputTokens\":\"lots\"}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
    }

    [Fact]
    public async Task Save_project_setting_preserves_siblings_and_leaves_no_temp_files()
    {
        using var e = new TestEnv();
        e.WriteProject("{\"Model\":\"keep\",\"AllowedCommands\":[\"x\"]}");
        var p = e.Settings();
        await p.SaveProjectSettingAsync("offergitinit", false, default);
        var json = JsonNode.Parse(File.ReadAllText(e.ProjectFile))!.AsObject();
        Assert.Equal("keep", (string?)json["Model"]);
        Assert.False((bool)json["OfferGitInit"]!);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(e.ProjectFile)!));
        Assert.False((await p.LoadAsync(default)).OfferGitInit);
    }

    [Fact]
    public async Task Save_project_refuses_secret_keys()
    {
        using var e = new TestEnv();
        var p = e.Settings();
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SaveProjectSettingAsync("apikey", "x", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.SaveProjectSettingAsync("TrustedSkillSets", new[] { "a" }, default));
        Assert.False(File.Exists(e.ProjectFile));
    }

    [Fact]
    public async Task Save_user_setting_creates_file_with_0600()
    {
        using var e = new TestEnv();
        await e.Settings().SaveUserSettingAsync("ApiKey", "k", default);
        Assert.Equal("k", (await e.Settings().LoadAsync(default)).ApiKey);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(e.UserFile));
    }

    [Fact]
    public async Task Save_refuses_to_overwrite_corrupt_file()
    {
        using var e = new TestEnv();
        e.WriteProject("{ broken");
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.Settings().SaveProjectSettingAsync("Model", "m", default));
        Assert.Equal("{ broken", File.ReadAllText(e.ProjectFile));
    }
}

public class SessionTests
{
    private static SessionMeta Meta(string id, DateTimeOffset t) => new(id, t, "anthropic", "m", "h", "title");

    [Fact]
    public async Task Round_trip_and_list_sorted_by_updated_desc()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        var now = DateTimeOffset.UtcNow;
        await s.SaveAsync(Meta("old", now.AddHours(-1)), "{\"a\":1}\n\"quoted\"", default);
        await s.SaveAsync(Meta("new", now), "x", default);
        var loaded = await s.LoadAsync("old", default);
        Assert.Equal("{\"a\":1}\n\"quoted\"", loaded!.Value.Serialized);
        Assert.Equal("title", loaded.Value.Meta.Title);
        Assert.Equal(["new", "old"], (await s.ListAsync(default)).Select(m => m.Id));
        Assert.Null(await s.LoadAsync("missing", default));
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("a\\b")]
    public async Task Traversal_ids_rejected(string id)
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await Assert.ThrowsAsync<ArgumentException>(() => s.SaveAsync(Meta(id, DateTimeOffset.UtcNow), "x", default));
        Assert.Null(await s.LoadAsync(id, default));
    }

    [Fact]
    public async Task Corrupted_session_skipped_with_warning()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await s.SaveAsync(Meta("good", DateTimeOffset.UtcNow), "x", default);
        File.WriteAllText(Path.Combine(e.Project, ".ass", "sessions", "bad.json"), "{{{");
        Assert.Equal(["good"], (await s.ListAsync(default)).Select(m => m.Id));
        Assert.Null(await s.LoadAsync("bad", default));
        Assert.Contains(e.Log.Messages, m => m.StartsWith("Warning"));
    }

    [Fact]
    public void Compatibility_detects_changes()
    {
        var h = SessionCompatibility.Compute("anthropic", "m1", "v1");
        var meta = new SessionMeta("i", DateTimeOffset.UtcNow, "anthropic", "m1", h, null);
        Assert.True(SessionCompatibility.IsCompatible(meta, "anthropic", "m1", "v1"));
        Assert.False(SessionCompatibility.IsCompatible(meta, "anthropic", "m2", "v1"));
        Assert.False(SessionCompatibility.IsCompatible(meta, "openai", "m1", "v1"));
        Assert.False(SessionCompatibility.IsCompatible(meta, "anthropic", "m1", "v2"));
        Assert.False(SessionCompatibility.IsCompatible(meta, "anthropic", "m1", "v1", "extra"));
        Assert.NotEqual(SessionCompatibility.Compute("ab", "c", "d"), SessionCompatibility.Compute("a", "bc", "d"));
    }
}

public class MemoryAndTrustTests
{
    [Fact]
    public async Task Memory_precedence_and_none()
    {
        using var e = new TestEnv();
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.Null(await m.LoadAsync(default));
        File.WriteAllText(Path.Combine(e.Project, "CLAUDE.md"), "claude");
        Assert.Equal("claude", await m.LoadAsync(default));
        File.WriteAllText(Path.Combine(e.Project, "ASS.md"), "ass");
        Assert.Equal("ass", await m.LoadAsync(default));
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass"));
        File.WriteAllText(Path.Combine(e.Project, ".ass", "MEMORY.md"), "mem");
        Assert.Equal("mem", await m.LoadAsync(default));
    }

    [Fact]
    public async Task Memory_truncated_at_cap()
    {
        using var e = new TestEnv();
        File.WriteAllText(Path.Combine(e.Project, "ASS.md"), new string('a', ProjectMemory.MaxBytes + 500));
        var text = await new ProjectMemory(new FakeRoot(e.Project)).LoadAsync(default);
        Assert.EndsWith(ProjectMemory.TruncationMarker, text);
        Assert.Equal(ProjectMemory.MaxBytes + ProjectMemory.TruncationMarker.Length, text!.Length);
    }

    [Fact]
    public async Task Trust_invalidated_by_content_change_and_stored_in_user_file_only()
    {
        using var e = new TestEnv();
        var skills = Path.Combine(e.Project, "skills", "a");
        Directory.CreateDirectory(skills);
        File.WriteAllText(Path.Combine(skills, "SKILL.md"), "v1");
        var dir = Path.Combine(e.Project, "skills");
        var settings = e.Settings();
        var store = new SkillTrustStore(settings);

        var key1 = $"{dir}#{SkillSetHasher.Compute(dir)}";
        Assert.False(await store.IsTrustedAsync(key1, default));
        await store.TrustAsync(key1, default);
        await store.TrustAsync(key1, default);
        Assert.True(await store.IsTrustedAsync(key1, default));
        Assert.Single((await settings.LoadAsync(default)).TrustedSkillSets);
        Assert.False(File.Exists(e.ProjectFile));

        File.WriteAllText(Path.Combine(skills, "SKILL.md"), "v2");
        Assert.False(await store.IsTrustedAsync($"{dir}#{SkillSetHasher.Compute(dir)}", default));
    }

    [Fact]
    public async Task Trust_preserves_other_user_settings()
    {
        using var e = new TestEnv();
        e.WriteUser("{\"Model\":\"m\"}");
        await new SkillTrustStore(e.Settings()).TrustAsync("k#h", default);
        Assert.Equal("m", (await e.Settings().LoadAsync(default)).Model);
    }

    [Fact]
    public void Hasher_is_deterministic_ignores_timestamps_and_sees_renames()
    {
        using var e = new TestEnv();
        var d = Path.Combine(e.Project, "s");
        Directory.CreateDirectory(d);
        var f = Path.Combine(d, "a.md");
        File.WriteAllText(f, "x");
        var h1 = SkillSetHasher.Compute(d);
        File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-9));
        Assert.Equal(h1, SkillSetHasher.Compute(d));
        File.Move(f, Path.Combine(d, "b.md"));
        Assert.NotEqual(h1, SkillSetHasher.Compute(d));
        Assert.Equal(SkillSetHasher.Compute(Path.Combine(e.Root, "nonexistent")), SkillSetHasher.Compute(Path.Combine(e.Root, "nonexistent2")));
    }
}

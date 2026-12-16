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
    public string ProgramDir => Path.Combine(Root, "prog");
    public string UserFile => Path.Combine(UserDir, "appsettings.user.json");
    public string ProgramFile => Path.Combine(ProgramDir, "appsettings.json");
    public void WriteUser(string json) => File.WriteAllText(UserFile, json);
    public void WriteProgram(string json) { Directory.CreateDirectory(ProgramDir); File.WriteAllText(ProgramFile, json); }
    internal SettingsProvider Settings() => new(new FakeRoot(Project),
        new PersistenceOptions { UserConfigDirectory = UserDir, AppSettingsDirectory = ProgramDir, Environment = Env }, new ListLogger<SettingsProvider>(Log));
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
    private static JsonObject ReadUser(TestEnv e) => JsonNode.Parse(File.ReadAllText(e.UserFile))!.AsObject();

    [Fact]
    public async Task Missing_files_give_defaults()
    {
        using var e = new TestEnv();
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.Null(s.ApiKey);
        Assert.True(s.OfferGitInit);
        Assert.Empty(s.AllowedCommands);
    }

    [Fact]
    public async Task Precedence_program_then_user_file_then_env_and_binds_all_types()
    {
        using var e = new TestEnv();
        e.WriteProgram("{ // c\n \"Ass\": { \"Model\": \"p-model\", \"Provider\": \"anthropic\", \"MaxOutputTokens\": 100, \"ShellTimeout\": \"00:00:30\", \"AllowedCommands\": [\"dotnet build\"], \"Endpoint\": \"http://p\", } }");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(("p-model", "anthropic", 100), (s.Model, s.Provider, s.MaxOutputTokens));
        Assert.Equal(TimeSpan.FromSeconds(30), s.ShellTimeout);
        Assert.Equal(["dotnet build"], s.AllowedCommands);

        e.WriteUser("{\"Ass\":{\"model\":\"u-model\",\"Endpoint\":\"http://u\"}}");
        s = await e.Settings().LoadAsync(default);
        Assert.Equal(("u-model", "anthropic", "http://u"), (s.Model, s.Provider, s.Endpoint));

        e.Env["ASS_Ass__Model"] = "env-model";
        e.Env["ass_ass__MaxOutputTokens"] = "7";
        s = await e.Settings().LoadAsync(default);
        Assert.Equal(("env-model", "http://u", 7), (s.Model, s.Endpoint, s.MaxOutputTokens));
    }

    [Fact]
    public async Task Real_environment_variables_use_ASS_prefix_and_double_underscore()
    {
        using var e = new TestEnv();
        var name = "ASS_Ass__Model";
        var before = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, "from-real-env");
        try
        {
            var p = new SettingsProvider(new FakeRoot(e.Project),
                new PersistenceOptions { UserConfigDirectory = e.UserDir, AppSettingsDirectory = e.ProgramDir }, new ListLogger<SettingsProvider>(e.Log));
            Assert.Equal("from-real-env", (await p.LoadAsync(default)).Model);
        }
        finally { Environment.SetEnvironmentVariable(name, before); }
    }

    [Fact]
    public async Task Project_level_ass_settings_json_is_no_longer_a_source()
    {
        using var e = new TestEnv();
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass"));
        File.WriteAllText(Path.Combine(e.Project, ".ass", "settings.json"), "{\"Model\":\"proj\",\"AllowedCommands\":[\"x\"]}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Null(s.Model);
        Assert.Empty(s.AllowedCommands);
    }

    [Fact]
    public async Task TrustedSkillSets_only_from_user_file_and_ignored_in_program_file_without_logging_values()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"TrustedSkillSets\":[\"evil#SECRET-VALUE\"],\"Model\":\"m\"}}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Empty(s.TrustedSkillSets);
        Assert.Equal("m", s.Model);
        Assert.Contains(e.Log.Messages, m => m.StartsWith("Warning") && m.Contains("TrustedSkillSets"));
        Assert.DoesNotContain(e.Log.Messages, m => m.Contains("SECRET-VALUE"));

        e.WriteUser("{\"Ass\":{\"TrustedSkillSets\":[\"a#1\"]}}");
        Assert.Equal(["a#1"], (await e.Settings().LoadAsync(default)).TrustedSkillSets);
    }

    [Fact]
    public async Task Api_key_from_program_file_is_honoured_and_never_logged()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"ApiKey\":\"sk-PROGRAM-FILE-KEY\",\"MaxOutputTokens\":\"lots\"}}");
        e.WriteUser("{ broken sk-PROGRAM-FILE-KEY");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.DoesNotContain(e.Log.Messages, m => m.Contains("sk-PROGRAM-FILE-KEY"));
        Assert.NotEmpty(e.Log.Messages);

        e.WriteUser("{\"Ass\":{\"ApiKey\":\"user-key\"}}");
        e.WriteProgram("{\"Ass\":{\"ApiKey\":\"sk-PROGRAM-FILE-KEY\"}}");
        Assert.Equal("user-key", (await e.Settings().LoadAsync(default)).ApiKey);
        Assert.DoesNotContain(e.Log.Messages, m => m.Contains("user-key"));
    }

    [Fact]
    public async Task Headers_bind_from_json_user_file_and_env_with_dashes()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"Endpoint\":\"https://llm.internal.example/v1\",\"Headers\":{\"X-Tenant\":\"prog\",\"X-Keep\":\"k\"}}}");
        e.WriteUser("{\"Ass\":{\"Headers\":{\"X-Tenant\":\"user\",\"X-User\":\"u\"}}}");
        e.Env["ASS_Ass__Headers__X-Env"] = "env";
        e.Env["ASS_Ass__Headers__x-user"] = "env-override";
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal("https://llm.internal.example/v1", s.Endpoint);
        Assert.Equal("user", s.Headers["X-Tenant"]);
        Assert.Equal("k", s.Headers["X-Keep"]);
        Assert.Equal("env", s.Headers["X-Env"]);
        Assert.Equal("env-override", s.Headers["X-User"]);
        Assert.Null(s.Provider);
        Assert.Equal("openai", s.EffectiveProvider);
    }

    [Fact]
    public async Task Env_api_key_variables_override_files()
    {
        using var e = new TestEnv();
        e.WriteUser("{\"Ass\":{\"ApiKey\":\"file\",\"Provider\":\"openai\"}}");
        e.Env["ASS_Ass__ApiKey"] = "env-section";
        Assert.Equal("env-section", (await e.Settings().LoadAsync(default)).ApiKey);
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
        e.WriteProgram("[1,2]");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxContextWindowTokens, s.MaxContextWindowTokens);
        Assert.True(e.Log.Messages.Count(m => m.StartsWith("Warning")) >= 2);
    }

    [Fact]
    public async Task Invalid_value_types_fall_back_to_defaults()
    {
        using var e = new TestEnv();
        e.WriteUser("{\"Ass\":{\"MaxOutputTokens\":\"lots\"}}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.Contains(e.Log.Messages, m => m.StartsWith("Warning"));
    }

    [Fact]
    public async Task Runtime_write_goes_to_user_file_preserves_siblings_and_leaves_no_temp_files()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"Model\":\"prog\"}}");
        e.WriteUser("{\"Other\":{\"x\":1},\"Ass\":{\"Provider\":\"ollama\",\"AllowedCommands\":[\"x\"]}}");
        var programBefore = File.ReadAllText(e.ProgramFile);
        var p = e.Settings();
        await p.SaveUserSettingAsync("model", "new-model", default);
        var json = ReadUser(e);
        Assert.Equal("new-model", (string?)json["Ass"]!["Model"]);
        Assert.Equal("ollama", (string?)json["Ass"]!["Provider"]);
        Assert.Equal("x", (string?)json["Ass"]!["AllowedCommands"]![0]);
        Assert.Equal(1, (int)json["Other"]!["x"]!);
        Assert.Single(Directory.GetFiles(e.UserDir));
        Assert.Equal(programBefore, File.ReadAllText(e.ProgramFile));
        Assert.Equal("new-model", (await p.LoadAsync(default)).Model);
    }

    [Fact]
    public async Task Git_init_declined_round_trip_is_per_root()
    {
        using var e = new TestEnv();
        var p = e.Settings();
        Assert.True((await p.LoadAsync(default)).OfferGitInit);
        await p.RememberGitInitDeclinedAsync(e.Project + Path.DirectorySeparatorChar, default);
        await p.RememberGitInitDeclinedAsync(e.Project, default);
        var arr = ReadUser(e)["Ass"]!["GitInitDeclinedRoots"]!.AsArray();
        Assert.Single(arr);
        Assert.False((await e.Settings().LoadAsync(default)).OfferGitInit);

        var other = new SettingsProvider(new FakeRoot(Path.Combine(e.Root, "other")),
            new PersistenceOptions { UserConfigDirectory = e.UserDir, AppSettingsDirectory = e.ProgramDir, Environment = e.Env }, new ListLogger<SettingsProvider>(e.Log));
        Assert.True((await other.LoadAsync(default)).OfferGitInit);
    }

    [Fact]
    public async Task Save_user_setting_creates_file_with_0600()
    {
        using var e = new TestEnv();
        File.Delete(e.UserFile);
        await e.Settings().SaveUserSettingAsync("ApiKey", "k", default);
        Assert.Equal("k", (await e.Settings().LoadAsync(default)).ApiKey);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(e.UserFile));
    }

    [Fact]
    public async Task Save_refuses_to_overwrite_corrupt_file()
    {
        using var e = new TestEnv();
        e.WriteUser("{ broken");
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.Settings().SaveUserSettingAsync("Model", "m", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.Settings().RememberGitInitDeclinedAsync(e.Project, default));
        Assert.Equal("{ broken", File.ReadAllText(e.UserFile));
    }

    [Fact]
    public void Default_locations_resolve_next_to_program_and_in_user_config()
    {
        var o = new PersistenceOptions { Environment = new Dictionary<string, string?> { ["XDG_CONFIG_HOME"] = "/xdg", ["APPDATA"] = "/appdata" } };
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), o.ResolveAppSettingsFile());
        if (OperatingSystem.IsLinux())
            Assert.Equal(Path.Combine("/xdg", "ass", "appsettings.user.json"), o.ResolveUserSettingsFile());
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
        Assert.False(File.Exists(e.ProgramFile));
        Assert.Contains("TrustedSkillSets", File.ReadAllText(e.UserFile));

        File.WriteAllText(Path.Combine(skills, "SKILL.md"), "v2");
        Assert.False(await store.IsTrustedAsync($"{dir}#{SkillSetHasher.Compute(dir)}", default));
    }

    [Fact]
    public async Task Trust_preserves_other_user_settings()
    {
        using var e = new TestEnv();
        e.WriteUser("{\"Ass\":{\"Model\":\"m\"}}");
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

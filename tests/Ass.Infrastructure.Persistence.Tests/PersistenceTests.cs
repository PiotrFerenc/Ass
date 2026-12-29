using System.Text.Json.Nodes;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Persistence.Tests;

public sealed class TestEnv : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ass-persist-" + Guid.NewGuid().ToString("N"));
    public string Project => Path.Combine(Root, "proj");
    public Dictionary<string, string?> Env { get; } = new();
    public ListLogger Log { get; } = new();
    public TestEnv() { Directory.CreateDirectory(Project); }
    public string ProgramDir => Path.Combine(Root, "prog");
    public string ProgramFile => Path.Combine(ProgramDir, "appsettings.json");
    public void WriteProgram(string json) { Directory.CreateDirectory(ProgramDir); File.WriteAllText(ProgramFile, json); }
    public List<string> Warnings { get; } = [];
    internal SettingsProvider Settings() => new(new FakeRoot(Project),
        new PersistenceOptions { AppSettingsDirectory = ProgramDir, Environment = Env, WriteWarning = Warnings.Add }, new ListLogger<SettingsProvider>(Log));
    internal SessionStore Sessions() => new(new FakeRoot(Project), new ListLogger<SessionStore>(Log));
    public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
}

internal sealed class FakeRoot(string path) : IWorkspaceRoot
{
    public string RootPath => path;
    public Result<string> Resolve(string p)
    {
        var full = Path.GetFullPath(Path.Combine(path, p));
        var real = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        return (Path.GetFullPath(real) + Path.DirectorySeparatorChar).StartsWith(rootFull, StringComparison.Ordinal) || Path.GetFullPath(real) == Path.GetFullPath(path)
            ? real : Result<string>.Fail("path.outside_root", "outside");
    }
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
    private static JsonObject ReadCfg(TestEnv e) => JsonNode.Parse(File.ReadAllText(e.ProgramFile))!.AsObject();

    [Fact]
    public async Task Missing_files_give_defaults()
    {
        using var e = new TestEnv();
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.Null(s.ApiKey);
        Assert.True(s.OfferGitInit);
        Assert.True(s.Notifications);
        Assert.Empty(s.AllowedCommands);
    }

    [Fact]
    public async Task Notifications_can_be_turned_off_in_the_file_and_back_on_by_the_environment()
    {
        using var e = new TestEnv();
        e.WriteProgram("""{"Ass":{"Notifications":false}}""");
        Assert.False((await e.Settings().LoadAsync(default)).Notifications);
        e.Env["ASS_Ass__Notifications"] = "true";
        Assert.True((await e.Settings().LoadAsync(default)).Notifications);
    }

    [Fact]
    public async Task Precedence_appsettings_then_env_and_binds_all_types()
    {
        using var e = new TestEnv();
        e.WriteProgram("{ // c\n \"Ass\": { \"Model\": \"p-model\", \"Provider\": \"anthropic\", \"MaxOutputTokens\": 100, \"ShellTimeout\": \"00:00:30\", \"AllowedCommands\": [\"dotnet build\"], \"Endpoint\": \"http://p\", } }");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(("p-model", "anthropic", 100), (s.Model, s.Provider, s.MaxOutputTokens));
        Assert.Equal(TimeSpan.FromSeconds(30), s.ShellTimeout);
        Assert.Equal(["dotnet build"], s.AllowedCommands);

        e.Env["ASS_Ass__Model"] = "env-model";
        e.Env["ass_ass__MaxOutputTokens"] = "7";
        s = await e.Settings().LoadAsync(default);
        Assert.Equal(("env-model", "http://p", 7), (s.Model, s.Endpoint, s.MaxOutputTokens));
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
                new PersistenceOptions { AppSettingsDirectory = e.ProgramDir }, new ListLogger<SettingsProvider>(e.Log));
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
    public async Task TrustedSkillSets_honoured_from_appsettings_and_project_dir_is_ignored()
    {
        using var e = new TestEnv();
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass"));
        File.WriteAllText(Path.Combine(e.Project, ".ass", "settings.json"), "{\"Ass\":{\"TrustedSkillSets\":[\"evil#1\"]},\"TrustedSkillSets\":[\"evil#1\"]}");
        File.WriteAllText(Path.Combine(e.Project, ".ass", "appsettings.json"), "{\"Ass\":{\"TrustedSkillSets\":[\"evil#1\"]}}");
        Assert.Empty((await e.Settings().LoadAsync(default)).TrustedSkillSets);

        e.WriteProgram("{\"Ass\":{\"TrustedSkillSets\":[\"a#1\"],\"Model\":\"m\"}}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(["a#1"], s.TrustedSkillSets);
        Assert.Equal("m", s.Model);
    }

    [Fact]
    public async Task Api_key_from_program_file_is_honoured_and_never_logged()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"ApiKey\":\"sk-PROGRAM-FILE-KEY\",\"MaxOutputTokens\":\"lots\"}}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.DoesNotContain(e.Log.Messages, m => m.Contains("sk-PROGRAM-FILE-KEY"));
        Assert.NotEmpty(e.Log.Messages);

        e.WriteProgram("{\"Ass\":{\"ApiKey\":\"sk-PROGRAM-FILE-KEY\"}}");
        Assert.Equal("sk-PROGRAM-FILE-KEY", (await e.Settings().LoadAsync(default)).ApiKey);
        Assert.DoesNotContain(e.Log.Messages, m => m.Contains("sk-PROGRAM-FILE-KEY"));
    }

    [Fact]
    public async Task Headers_bind_from_json_and_env_with_dashes()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"Endpoint\":\"https://llm.internal.example/v1\",\"Headers\":{\"X-Tenant\":\"prog\",\"X-Keep\":\"k\",\"X-User\":\"u\"}}}");
        e.Env["ASS_Ass__Headers__X-Env"] = "env";
        e.Env["ASS_Ass__Headers__x-user"] = "env-override";
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal("https://llm.internal.example/v1", s.Endpoint);
        Assert.Equal("prog", s.Headers["X-Tenant"]);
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
        e.WriteProgram("{\"Ass\":{\"ApiKey\":\"file\",\"Provider\":\"openai\"}}");
        e.Env["ASS_Ass__ApiKey"] = "env-section";
        Assert.Equal("env-section", (await e.Settings().LoadAsync(default)).ApiKey);
        e.Env["OPENAI_API_KEY"] = "env-openai";
        Assert.Equal("env-openai", (await e.Settings().LoadAsync(default)).ApiKey);
        e.Env["ASS_API_KEY"] = "env-ass";
        Assert.Equal("env-ass", (await e.Settings().LoadAsync(default)).ApiKey);
    }

    [Fact]
    public async Task Corrupt_file_falls_back_with_warning()
    {
        using var e = new TestEnv();
        e.WriteProgram("[1,2]");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxContextWindowTokens, s.MaxContextWindowTokens);
        Assert.True(e.Log.Messages.Count(m => m.StartsWith("Warning")) >= 1);
    }

    [Fact]
    public async Task Invalid_value_types_fall_back_to_defaults()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"MaxOutputTokens\":\"lots\"}}");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.Contains(e.Log.Messages, m => m.StartsWith("Warning"));
    }

    [Fact]
    public async Task Runtime_write_goes_to_appsettings_preserves_siblings_and_leaves_no_temp_files()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Other\":{\"x\":1},\"Ass\":{\"Model\":\"prog\",\"Provider\":\"ollama\",\"AllowedCommands\":[\"x\"],\"ApiKey\":\"keep-me\",\"Headers\":{\"X-T\":\"v\"}}}");
        var p = e.Settings();
        await p.SaveSettingAsync("model", "new-model", default);
        var json = ReadCfg(e);
        Assert.Equal("new-model", (string?)json["Ass"]!["Model"]);
        Assert.Equal("ollama", (string?)json["Ass"]!["Provider"]);
        Assert.Equal("x", (string?)json["Ass"]!["AllowedCommands"]![0]);
        Assert.Equal("keep-me", (string?)json["Ass"]!["ApiKey"]);
        Assert.Equal("v", (string?)json["Ass"]!["Headers"]!["X-T"]);
        Assert.Equal(1, (int)json["Other"]!["x"]!);
        Assert.Single(Directory.GetFiles(e.ProgramDir));
        Assert.Equal("new-model", (await p.LoadAsync(default)).Model);
        Assert.Empty(e.Warnings);
    }

    [Fact]
    public async Task Api_key_and_headers_are_never_written()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"Model\":\"m\"}}");
        var before = File.ReadAllText(e.ProgramFile);
        await Assert.ThrowsAsync<ArgumentException>(() => e.Settings().SaveSettingAsync("ApiKey", "k", default));
        await Assert.ThrowsAsync<ArgumentException>(() => e.Settings().SaveSettingAsync("headers", "x", default));
        await Assert.ThrowsAsync<ArgumentException>(() => e.Settings().SaveSettingAsync("Headers:X-T", "x", default));
        Assert.Equal(before, File.ReadAllText(e.ProgramFile));
    }

    [Fact]
    public async Task Unchanged_file_is_not_read_again_but_every_change_is_visible_at_once()
    {
        using var e = new TestEnv();
        var old = DateTime.UtcNow.AddHours(-1);
        e.WriteProgram("{\"Ass\":{\"Model\":\"m1\",\"MaxOutputTokens\":100}}");
        File.SetLastWriteTimeUtc(e.ProgramFile, old);
        var p = e.Settings();
        Assert.Equal("m1", (await p.LoadAsync(default)).Model);
        Assert.Equal("m1", (await p.LoadAsync(default)).Model);

        // Same size and same (old) timestamp: by design indistinguishable, so this is the cached value. It shows the file was not read.
        File.WriteAllText(e.ProgramFile, "{\"Ass\":{\"Model\":\"zz\",\"MaxOutputTokens\":100}}");
        File.SetLastWriteTimeUtc(e.ProgramFile, old);
        Assert.Equal("m1", (await p.LoadAsync(default)).Model);

        // A different timestamp alone is enough.
        File.SetLastWriteTimeUtc(e.ProgramFile, old.AddMinutes(1));
        Assert.Equal("zz", (await p.LoadAsync(default)).Model);

        // A different size alone is enough.
        File.WriteAllText(e.ProgramFile, "{\"Ass\":{\"Model\":\"longer\"}}");
        File.SetLastWriteTimeUtc(e.ProgramFile, old.AddMinutes(1));
        Assert.Equal("longer", (await p.LoadAsync(default)).Model);

        // Deleted, then created again.
        File.Delete(e.ProgramFile);
        Assert.Null((await p.LoadAsync(default)).Model);
        e.WriteProgram("{\"Ass\":{\"Model\":\"back\"}}");
        Assert.Equal("back", (await p.LoadAsync(default)).Model);
    }

    [Fact]
    public async Task A_file_edited_moments_ago_is_always_read_even_when_size_and_timestamp_could_collide()
    {
        using var e = new TestEnv();
        var p = e.Settings();
        for (var i = 0; i < 20; i++)
        {
            e.WriteProgram($"{{\"Ass\":{{\"Model\":\"m{i:00}\"}}}}");   // always the same length, written back to back
            Assert.Equal($"m{i:00}", (await p.LoadAsync(default)).Model);
        }
    }

    [Fact]
    public async Task Cached_settings_follow_the_environment_own_writes_and_are_not_shared_mutably()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"Model\":\"file\",\"Headers\":{\"X-T\":\"v\"},\"TrustedSkillSets\":[\"a#1\"]}}");
        File.SetLastWriteTimeUtc(e.ProgramFile, DateTime.UtcNow.AddHours(-1));
        var p = e.Settings();
        Assert.Equal("file", (await p.LoadAsync(default)).Model);

        e.Env["ASS_Ass__Model"] = "env";
        Assert.Equal("env", (await p.LoadAsync(default)).Model);
        e.Env.Remove("ASS_Ass__Model");
        Assert.Equal("file", (await p.LoadAsync(default)).Model);
        e.Env["ASS_API_KEY"] = "k1";
        Assert.Equal("k1", (await p.LoadAsync(default)).ApiKey);
        e.Env["ASS_API_KEY"] = "k2";
        Assert.Equal("k2", (await p.LoadAsync(default)).ApiKey);

        var first = await p.LoadAsync(default);
        first.Headers["X-T"] = "changed by a caller";
        first.Headers["X-New"] = "n";
        var second = await p.LoadAsync(default);
        Assert.Equal("v", second.Headers["X-T"]);
        Assert.False(second.Headers.ContainsKey("x-new"));
        Assert.True(second.Headers.ContainsKey("x-t"));   // still case-insensitive

        Assert.True(await p.IsTrustedAsync("a#1", default));
        Assert.False(await p.IsTrustedAsync("b#2", default));
        await p.AddTrustedSkillSetAsync("b#2", default);
        Assert.True(await p.IsTrustedAsync("b#2", default));
        await p.SaveSettingAsync("Model", "saved", default);
        Assert.Equal("saved", (await p.LoadAsync(default)).Model);

        // A second provider on the same file (as SkillTrustStore's would be) sees the first one's writes.
        var other = e.Settings();
        Assert.Equal("saved", (await other.LoadAsync(default)).Model);
        await p.SaveSettingAsync("Model", "again", default);
        Assert.Equal("again", (await other.LoadAsync(default)).Model);
    }

    [Fact]
    public async Task Read_only_directory_keeps_change_in_memory_with_single_warning()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"Model\":\"old\"}}");
        var before = File.ReadAllText(e.ProgramFile);
        var p = e.Settings();
        File.SetUnixFileMode(e.ProgramDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            File.SetUnixFileMode(e.ProgramFile, UnixFileMode.UserRead);
            await p.SaveSettingAsync("Model", "new", default);
            await p.SaveSettingAsync("Model", "newer", default);
            await p.RememberGitInitDeclinedAsync(e.Project, default);
            var s = await p.LoadAsync(default);
            Assert.Equal("newer", s.Model);
            Assert.False(s.OfferGitInit);
            var w = Assert.Single(e.Warnings);
            Assert.Contains(e.ProgramFile, w);
            Assert.Equal(before, File.ReadAllText(e.ProgramFile));
        }
        finally { File.SetUnixFileMode(e.ProgramDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public async Task Existing_file_mode_is_preserved_on_write()
    {
        if (OperatingSystem.IsWindows()) return;
        using var e = new TestEnv();
        e.WriteProgram("{}");
        File.SetUnixFileMode(e.ProgramFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await e.Settings().SaveSettingAsync("Model", "m", default);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(e.ProgramFile));
        File.SetUnixFileMode(e.ProgramFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        await e.Settings().SaveSettingAsync("Model", "m2", default);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(e.ProgramFile));
    }

    [Fact]
    public async Task Git_init_declined_round_trip_is_per_root()
    {
        using var e = new TestEnv();
        var p = e.Settings();
        Assert.True((await p.LoadAsync(default)).OfferGitInit);
        await p.RememberGitInitDeclinedAsync(e.Project + Path.DirectorySeparatorChar, default);
        await p.RememberGitInitDeclinedAsync(e.Project, default);
        var arr = ReadCfg(e)["Ass"]!["GitInitDeclinedRoots"]!.AsArray();
        Assert.Single(arr);
        Assert.False((await e.Settings().LoadAsync(default)).OfferGitInit);

        var other = new SettingsProvider(new FakeRoot(Path.Combine(e.Root, "other")),
            new PersistenceOptions { AppSettingsDirectory = e.ProgramDir, Environment = e.Env }, new ListLogger<SettingsProvider>(e.Log));
        Assert.True((await other.LoadAsync(default)).OfferGitInit);
    }

    [Fact]
    public async Task Save_never_overwrites_a_corrupt_file_and_keeps_the_change_for_this_run()
    {
        using var e = new TestEnv();
        e.WriteProgram("{ broken");
        var settings = e.Settings();

        await settings.SaveSettingAsync("Model", "m", default);                 // must not throw: /model and the git-init answer call this
        await settings.RememberGitInitDeclinedAsync(e.Project, default);

        Assert.Equal("{ broken", File.ReadAllText(e.ProgramFile));
        var loaded = await settings.LoadAsync(default);
        Assert.Equal("m", loaded.Model);
        Assert.False(loaded.OfferGitInit);
        var warning = Assert.Single(e.Warnings);                                // one line, however many saves
        Assert.Contains("not valid JSON", warning);
    }

    [Fact]
    public async Task One_invalid_value_costs_only_its_own_key()
    {
        using var e = new TestEnv();
        e.WriteProgram("""{ "Ass": { "Model": "m", "MaxOutputTokens": "lots", "ShellTimeout": "soon", "MaximumIterationsPerRequest": 7, "AllowedCommands": ["make"] } }""");
        e.Env["ASS_Ass__SessionTokenBudget"] = "1000";

        var s = await e.Settings().LoadAsync(default);

        Assert.Equal("m", s.Model);
        Assert.Equal(7, s.MaximumIterationsPerRequest);
        Assert.Equal(["make"], s.AllowedCommands);
        Assert.Equal(1000, s.SessionTokenBudget);
        Assert.Equal(new Ass.Application.Models.AssSettings().MaxOutputTokens, s.MaxOutputTokens);
        Assert.Equal(new Ass.Application.Models.AssSettings().ShellTimeout, s.ShellTimeout);
        var log = Assert.Single(e.Log.Messages, m => m.Contains("invalid values"));
        Assert.Contains("MaxOutputTokens", log);
        Assert.Contains("ShellTimeout", log);
        Assert.DoesNotContain("lots", log);
    }

    [Fact]
    public void Default_location_is_next_to_program()
    {
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), new PersistenceOptions().ResolveAppSettingsFile());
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

    private static string SessionFile(TestEnv e, string name) => Path.Combine(e.Project, ".ass", "sessions", name);

    [Fact]
    public async Task Session_json_is_stored_as_a_raw_value_and_reads_back_exactly()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        var deep = string.Concat(Enumerable.Repeat("[", 200)) + string.Concat(Enumerable.Repeat("]", 200));
        var json = "{\"messages\":[{\"role\":\"user\",\"text\":\"za\u017c\u00f3\u0142\u0107 \\\"quoted\\\" \\\\ path\\n\"}],  \"n\": 1.50,\n \"deep\":" + deep + "}";
        await s.SaveAsync(Meta("raw", DateTimeOffset.UtcNow), json, default);

        var onDisk = File.ReadAllText(SessionFile(e, "raw.json"));
        Assert.Contains("\"Session\":{\"messages\"", onDisk);
        Assert.DoesNotContain("Serialized", onDisk);
        using (var doc = System.Text.Json.JsonDocument.Parse(onDisk, new System.Text.Json.JsonDocumentOptions { MaxDepth = 1000 }))
            Assert.Equal("user", doc.RootElement.GetProperty("Session").GetProperty("messages")[0].GetProperty("role").GetString());

        var loaded = await s.LoadAsync("raw", default);
        Assert.Equal(json, loaded!.Value.Serialized);
        Assert.Equal("raw", loaded.Value.Meta.Id);
        Assert.Empty(e.Log.Messages);
    }

    [Theory]
    [InlineData("x")]                              // not JSON
    [InlineData("{\"a\":1}\n\"quoted\"")]          // two values
    [InlineData(" {\"a\":1}")]                     // surrounding whitespace would be lost as a raw value
    [InlineData("{\"a\":1}\n")]
    [InlineData("{\"a\":1,}")]                     // not strict JSON
    [InlineData("\"just a string\"")]              // a JSON primitive
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("")]
    public async Task Any_payload_string_round_trips(string payload)
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await s.SaveAsync(Meta("p", DateTimeOffset.UtcNow), payload, default);
        Assert.Equal(payload, (await s.LoadAsync("p", default))!.Value.Serialized);
        Assert.Equal(["p"], (await s.ListAsync(default)).Select(m => m.Id));
    }

    [Fact]
    public async Task Session_files_in_the_old_format_still_load_and_list()
    {
        using var e = new TestEnv();
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass", "sessions"));
        var payload = "{\"messages\":[{\"text\":\"he said \\\"hi\\\"\\n\"}]}";
        var when = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(1));
        // Exactly what earlier versions wrote: JsonSerializer.Serialize(new Envelope(meta, serialized)), the session as an escaped string.
        var old = System.Text.Json.JsonSerializer.Serialize(new { Meta = Meta("legacy", when), Serialized = payload });
        Assert.Contains("\"Serialized\":\"{\\u0022messages", old);
        File.WriteAllText(SessionFile(e, "legacy.json"), old);

        var s = e.Sessions();
        var loaded = await s.LoadAsync("legacy", default);
        Assert.Equal(payload, loaded!.Value.Serialized);
        Assert.Equal(Meta("legacy", when), loaded.Value.Meta);
        Assert.Equal(old, File.ReadAllText(SessionFile(e, "legacy.json")));   // reading does not rewrite the session

        // Listing reads the old file once and leaves a meta file for the next time.
        Assert.False(File.Exists(SessionFile(e, "legacy.meta.json")));
        Assert.Equal(Meta("legacy", when), Assert.Single(await s.ListAsync(default)));
        Assert.True(File.Exists(SessionFile(e, "legacy.meta.json")));
        Assert.Equal(Meta("legacy", when), Assert.Single(await s.ListAsync(default)));

        // Saving again moves it to the new form.
        await s.SaveAsync(Meta("legacy", when.AddHours(1)), payload, default);
        Assert.Contains("\"Session\":{", File.ReadAllText(SessionFile(e, "legacy.json")));
        Assert.Equal(payload, (await s.LoadAsync("legacy", default))!.Value.Serialized);
        Assert.Empty(e.Log.Messages);
    }

    [Fact]
    public async Task Listing_uses_the_meta_file_and_falls_back_to_the_session_file()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        var now = DateTimeOffset.UtcNow;
        await s.SaveAsync(Meta("a", now.AddMinutes(-2)), "{\"big\":true}", default);
        await s.SaveAsync(Meta("b", now.AddMinutes(-1)), "{\"big\":true}", default);
        Assert.True(File.Exists(SessionFile(e, "a.meta.json")));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(Meta("a", now.AddMinutes(-2))), File.ReadAllText(SessionFile(e, "a.meta.json")));
        Assert.Equal(["b", "a"], (await s.ListAsync(default)).Select(m => m.Id));   // meta files are not sessions

        // Proof that listing does not open the session file: make it unreadable as a session but leave it older than its meta file.
        var stamp = File.GetLastWriteTimeUtc(SessionFile(e, "a.json"));
        File.WriteAllText(SessionFile(e, "a.json"), "{{{");
        File.SetLastWriteTimeUtc(SessionFile(e, "a.json"), stamp);
        Assert.Equal(["b", "a"], (await s.ListAsync(default)).Select(m => m.Id));
        Assert.Empty(e.Log.Messages);

        // Missing meta file: the session file is read.
        File.Delete(SessionFile(e, "b.meta.json"));
        Assert.Contains("b", (await s.ListAsync(default)).Select(m => m.Id));

        // Meta file older than the session file (the write after it was lost): not trusted, the session file wins.
        await s.SaveAsync(Meta("c", now), "{}", default);
        File.WriteAllText(SessionFile(e, "c.meta.json"), System.Text.Json.JsonSerializer.Serialize(Meta("c", now.AddYears(-5)) with { Title = "stale" }));
        File.SetLastWriteTimeUtc(SessionFile(e, "c.meta.json"), File.GetLastWriteTimeUtc(SessionFile(e, "c.json")).AddSeconds(-10));
        Assert.Equal("title", (await s.ListAsync(default)).Single(m => m.Id == "c").Title);

        // Meta file that is garbage or names another session: ignored.
        File.WriteAllText(SessionFile(e, "c.meta.json"), "not json");
        Assert.Equal("title", (await s.ListAsync(default)).Single(m => m.Id == "c").Title);
        File.WriteAllText(SessionFile(e, "c.meta.json"), System.Text.Json.JsonSerializer.Serialize(Meta("other", now) with { Title = "wrong" }));
        Assert.Equal("c", (await s.ListAsync(default)).Single(m => m.Title == "title" && m.UpdatedAt == now).Id);

        // An orphaned meta file is not a session.
        File.WriteAllText(SessionFile(e, "ghost.meta.json"), System.Text.Json.JsonSerializer.Serialize(Meta("ghost", now)));
        Assert.DoesNotContain("ghost", (await s.ListAsync(default)).Select(m => m.Id));
        Assert.Empty(Directory.GetFiles(Path.Combine(e.Project, ".ass", "sessions"), "*.tmp"));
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
    public async Task Memory_symlinked_outside_the_workspace_is_ignored()
    {
        using var e = new TestEnv();
        var secret = Path.Combine(Path.GetTempPath(), "ass-secret-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(secret, "TOP-SECRET");
        try
        {
            File.CreateSymbolicLink(Path.Combine(e.Project, "CLAUDE.md"), secret);
            Assert.Null(await new ProjectMemory(new FakeRoot(e.Project)).LoadAsync(default));
        }
        finally { File.Delete(secret); }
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

    private static void Rule(TestEnv e, string name, string text)
    {
        var dir = Path.Combine(e.Project, ".ass", "rules");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, name))!);
        File.WriteAllText(Path.Combine(dir, name), text);
    }

    [Fact]
    public async Task Memory_rules_are_appended_alphabetically_with_headings()
    {
        using var e = new TestEnv();
        File.WriteAllText(Path.Combine(e.Project, "ASS.md"), "base");
        Rule(e, "b.md", "second");
        Rule(e, "a.md", "first");
        Rule(e, "notes.txt", "ignored");
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.Equal("base\n\n## rule: a.md\n\nfirst\n\n## rule: b.md\n\nsecond", await m.LoadAsync(default));
        Assert.Equal(["ASS.md", ".ass/rules/a.md", ".ass/rules/b.md"], await m.ListSourcesAsync(default));
    }

    [Fact]
    public async Task Memory_rules_alone_are_enough_and_blank_rules_are_skipped()
    {
        using var e = new TestEnv();
        Rule(e, "r.md", "only rule");
        Rule(e, "blank.md", "  \n");
        Assert.Equal("## rule: r.md\n\nonly rule", await new ProjectMemory(new FakeRoot(e.Project)).LoadAsync(default));
    }

    [Fact]
    public async Task Memory_rule_symlinked_outside_the_workspace_is_ignored()
    {
        using var e = new TestEnv();
        var secret = Path.Combine(Path.GetTempPath(), "ass-secret-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(secret, "TOP-SECRET");
        try
        {
            Rule(e, "ok.md", "fine");
            File.CreateSymbolicLink(Path.Combine(e.Project, ".ass", "rules", "evil.md"), secret);
            var text = await new ProjectMemory(new FakeRoot(e.Project)).LoadAsync(default);
            Assert.DoesNotContain("TOP-SECRET", text);
            Assert.Contains("fine", text);
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public async Task Memory_rules_directory_symlinked_outside_is_ignored()
    {
        using var e = new TestEnv();
        var outside = Path.Combine(e.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "x.md"), "TOP-SECRET");
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass"));
        Directory.CreateSymbolicLink(Path.Combine(e.Project, ".ass", "rules"), outside);
        Assert.Null(await new ProjectMemory(new FakeRoot(e.Project)).LoadAsync(default));
    }

    [Fact]
    public async Task Memory_total_cap_covers_primary_and_rules()
    {
        using var e = new TestEnv();
        File.WriteAllText(Path.Combine(e.Project, "ASS.md"), new string('a', ProjectMemory.MaxBytes - 200));
        Rule(e, "r.md", new string('b', 5000));
        var text = await new ProjectMemory(new FakeRoot(e.Project)).LoadAsync(default);
        Assert.EndsWith(ProjectMemory.TruncationMarker, text);
        Assert.Equal(ProjectMemory.MaxBytes + ProjectMemory.TruncationMarker.Length, text!.Length);
        Assert.Contains("## rule: r.md", text);
    }

    [Fact]
    public async Task Memory_append_creates_file_adds_bullets_and_collapses_newlines()
    {
        using var e = new TestEnv();
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.True((await m.AppendAsync("use tabs", default)).IsSuccess);
        Assert.True((await m.AppendAsync("two\nlines", default)).IsSuccess);
        var file = Path.Combine(e.Project, ".ass", "MEMORY.md");
        Assert.Equal("- use tabs\n- two lines\n", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
        Assert.Equal("- use tabs\n- two lines\n", await m.LoadAsync(default));
    }

    [Fact]
    public async Task Memory_append_adds_newline_to_unterminated_file_and_rejects_blank()
    {
        using var e = new TestEnv();
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass"));
        File.WriteAllText(Path.Combine(e.Project, ".ass", "MEMORY.md"), "intro");
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.True((await m.AppendAsync("x", default)).IsSuccess);
        Assert.Equal("intro\n- x\n", File.ReadAllText(Path.Combine(e.Project, ".ass", "MEMORY.md")));
        Assert.True((await m.AppendAsync("  \n ", default)).IsFailure);
    }

    [Fact]
    public async Task Memory_append_and_ensure_refuse_a_memory_file_symlinked_outside()
    {
        using var e = new TestEnv();
        var target = Path.Combine(e.Root, "outside.md");
        File.WriteAllText(target, "orig");
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass"));
        File.CreateSymbolicLink(Path.Combine(e.Project, ".ass", "MEMORY.md"), target);
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.True((await m.AppendAsync("x", default)).IsFailure);
        Assert.True((await m.EnsureFileAsync(default)).IsFailure);
        Assert.Equal("orig", File.ReadAllText(target));
    }

    [Fact]
    public async Task Memory_ensure_file_creates_it_once()
    {
        using var e = new TestEnv();
        var m = new ProjectMemory(new FakeRoot(e.Project));
        var r = await m.EnsureFileAsync(default);
        Assert.True(r.IsSuccess);
        Assert.True(File.Exists(r.Value));
        File.WriteAllText(r.Value, "keep");
        Assert.Equal("keep", File.ReadAllText((await m.EnsureFileAsync(default)).Value));
    }

    [Fact]
    public async Task Settings_bind_price_and_budget_keys()
    {
        using var e = new TestEnv();
        Assert.Null((await e.Settings().LoadAsync(default)).SessionTokenBudget);
        Assert.Null((await e.Settings().LoadAsync(default)).CachedInputPricePerMillionTokens);
        e.WriteProgram("{ \"Ass\": { \"Model\": \"m\", \"InputPricePerMillionTokens\": 2.5, \"OutputPricePerMillionTokens\": null, \"CachedInputPricePerMillionTokens\": 0.25, \"SessionTokenBudget\": 100000 } }");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(2.5m, s.InputPricePerMillionTokens);
        Assert.Null(s.OutputPricePerMillionTokens);
        Assert.Equal(0.25m, s.CachedInputPricePerMillionTokens);
        Assert.Equal(100_000L, s.SessionTokenBudget);
    }

    [Fact]
    public async Task Settings_bind_workspace_idle_unload_minutes()
    {
        using var e = new TestEnv();
        Assert.Equal(30, (await e.Settings().LoadAsync(default)).WorkspaceIdleUnloadMinutes);
        e.WriteProgram("{ \"Ass\": { \"Model\": \"m\", \"WorkspaceIdleUnloadMinutes\": 5 } }");
        Assert.Equal(5, (await e.Settings().LoadAsync(default)).WorkspaceIdleUnloadMinutes);
        e.WriteProgram("{ \"Ass\": { \"Model\": \"m\", \"WorkspaceIdleUnloadMinutes\": 0 } }");
        Assert.Equal(0, (await e.Settings().LoadAsync(default)).WorkspaceIdleUnloadMinutes);
        // Without the key the default is back.
        e.WriteProgram("{ \"Ass\": { \"Model\": \"m\" } }");
        Assert.Equal(30, (await e.Settings().LoadAsync(default)).WorkspaceIdleUnloadMinutes);
    }

    [Fact]
    public async Task Trust_invalidated_by_content_change_and_stored_in_appsettings()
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
        Assert.Contains("TrustedSkillSets", File.ReadAllText(e.ProgramFile));

        File.WriteAllText(Path.Combine(skills, "SKILL.md"), "v2");
        Assert.False(await store.IsTrustedAsync($"{dir}#{SkillSetHasher.Compute(dir)}", default));
    }

    [Fact]
    public async Task Trust_preserves_other_settings()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"Model\":\"m\"}}");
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

public class SessionSummaryStoreTests
{
    [Fact]
    public async Task Summary_roundtrips_beside_the_session_and_is_not_listed_as_a_session()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        var path = await s.SaveSummaryAsync("abc123", "## Goal\nship it", default);
        Assert.Equal(".ass/sessions/abc123.summary.md", path);
        Assert.True(File.Exists(Path.Combine(e.Project, ".ass", "sessions", "abc123.summary.md")));
        Assert.Equal("## Goal\nship it", await s.LoadSummaryAsync("abc123", default));
        Assert.Empty(await s.ListAsync(default));
        Assert.Null(await s.LoadSummaryAsync("missing", default));
        Assert.Empty(Directory.GetFiles(Path.Combine(e.Project, ".ass", "sessions"), "*.tmp"));
    }

    [Fact]
    public async Task Invalid_ids_are_rejected()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await Assert.ThrowsAsync<ArgumentException>(() => s.SaveSummaryAsync("../evil", "x", default));
        Assert.Null(await s.LoadSummaryAsync("../evil", default));
    }

    [Theory]
    [InlineData(null, "Compact", "Auto")]
    [InlineData("\"Banner\": \"full\", \"Theme\": \"light\"", "Full", "Light")]
    [InlineData("\"Banner\": \"NONE\", \"Theme\": \"Dark\"", "None", "Dark")]
    [InlineData("\"Banner\": \"huge\", \"Theme\": [1]", "Compact", "Auto")]
    [InlineData("\"Banner\": true, \"Theme\": \"pink\"", "Compact", "Auto")]
    [InlineData("\"Banner\": null, \"Theme\": \"\"", "Compact", "Auto")]
    public async Task Banner_and_theme_bind_by_name_and_fall_back_to_their_defaults(string? keys, string banner, string theme)
    {
        using var e = new TestEnv();
        e.WriteProgram("{ \"Ass\": { \"Model\": \"m\"" + (keys is null ? "" : ", " + keys) + " } }");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal("m", s.Model);
        Assert.Equal(banner, s.Banner.ToString());
        Assert.Equal(theme, s.Theme.ToString());
    }

    [Fact]
    public async Task Theme_is_saved_beside_the_other_keys()
    {
        using var e = new TestEnv();
        e.WriteProgram("{ \"Ass\": { \"Model\": \"m\", \"theme\": \"dark\" } }");
        var settings = e.Settings();
        await settings.SaveSettingAsync("Theme", "light", default);
        var s = await settings.LoadAsync(default);
        Assert.Equal(("m", Ass.Application.Models.ThemeSetting.Light), (s.Model, s.Theme));
        Assert.DoesNotContain("dark", File.ReadAllText(e.ProgramFile));
    }
}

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
        Assert.Empty(s.AllowedCommands);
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
    public async Task Save_refuses_to_overwrite_corrupt_file()
    {
        using var e = new TestEnv();
        e.WriteProgram("{ broken");
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.Settings().SaveSettingAsync("Model", "m", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.Settings().RememberGitInitDeclinedAsync(e.Project, default));
        Assert.Equal("{ broken", File.ReadAllText(e.ProgramFile));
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
        e.WriteProgram("{ \"Ass\": { \"Model\": \"m\", \"InputPricePerMillionTokens\": 2.5, \"OutputPricePerMillionTokens\": null, \"SessionTokenBudget\": 100000 } }");
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(2.5m, s.InputPricePerMillionTokens);
        Assert.Null(s.OutputPricePerMillionTokens);
        Assert.Equal(100_000L, s.SessionTokenBudget);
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
}

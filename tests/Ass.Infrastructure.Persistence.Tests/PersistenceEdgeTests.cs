using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ass.Application.Abstractions;
using Ass.Application.Models;

namespace Ass.Infrastructure.Persistence.Tests;

public class SessionFileDamageTests
{
    private static SessionMeta Meta(string id) => new(id, new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero), "anthropic", "m", "h", "title");
    private static string Dir(TestEnv e) => Path.Combine(e.Project, ".ass", "sessions");
    private static string SessionFile(TestEnv e, string name) => Path.Combine(Dir(e), name);
    private static string MetaJson(string id) => JsonSerializer.Serialize(Meta(id));

    private static void Put(TestEnv e, string name, string content)
    {
        Directory.CreateDirectory(Dir(e));
        File.WriteAllText(SessionFile(e, name), content);
    }

    [Fact]
    public async Task Listing_without_a_sessions_directory_is_empty_and_creates_nothing()
    {
        using var e = new TestEnv();
        Assert.Empty(await e.Sessions().ListAsync(default));
        Assert.Null(await e.Sessions().LoadAsync("any", default));
        Assert.Null(await e.Sessions().LoadSummaryAsync("any", default));
        Assert.False(Directory.Exists(Path.Combine(e.Project, ".ass")));
    }

    [Theory]
    [InlineData("")]                                                            // empty file (crash before the first byte)
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    [InlineData("{\"Meta\":META}")]                                             // no session at all
    [InlineData("{\"Session\":{\"a\":1}}")]                                     // no meta
    [InlineData("{\"Meta\":null,\"Session\":{}}")]
    [InlineData("{\"Meta\":META,\"Serialized\":null}")]
    [InlineData("{\"Meta\":META,\"Serialized\":123}")]
    [InlineData("{\"Meta\":META,\"Serialized\":{\"a\":1}}")]
    [InlineData("{\"Meta\":META,\"Session\":{\"messages\":[{\"text\":\"cut off")]   // truncated in the middle of the transcript
    [InlineData("{\"Meta\":META,\"Session\":{\"a\":1}")]                        // missing the last brace
    [InlineData("{\"Meta\":META,\"Session\":{\"a\":1}} trailing")]
    [InlineData("{\"Meta\":META,\"Session\":{\"a\":1}}{\"Meta\":META}")]
    [InlineData("{\"Meta\":\"not an object\",\"Session\":{}}")]
    [InlineData("{\"Meta\":{\"Id\":\"../escape\",\"UpdatedAt\":\"2026-05-06T07:08:09+00:00\",\"Provider\":\"p\",\"Model\":\"m\",\"ConfigHash\":\"h\",\"Title\":null},\"Session\":{}}")]
    public async Task Damaged_or_partial_session_files_are_skipped_with_one_warning_and_never_throw(string content)
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await s.SaveAsync(Meta("good"), "{\"ok\":true}", default);
        Put(e, "bad.json", content.Replace("META", MetaJson("bad")));

        Assert.Null(await s.LoadAsync("bad", default));
        Assert.Equal(["good"], (await s.ListAsync(default)).Select(m => m.Id));
        Assert.All(e.Log.Messages, m => Assert.StartsWith("Warning: Skipping corrupted session file", m));
        Assert.Equal(2, e.Log.Messages.Count);                                  // once for the load, once for the listing
        // the damaged file is left for the user to inspect, and no meta file is invented for it
        Assert.Equal(content.Replace("META", MetaJson("bad")), File.ReadAllText(SessionFile(e, "bad.json")));
        Assert.False(File.Exists(SessionFile(e, "bad.meta.json")));
        Assert.Equal("{\"ok\":true}", (await s.LoadAsync("good", default))!.Value.Serialized);
    }

    [Fact]
    public async Task A_session_file_with_bytes_that_are_not_utf8_is_skipped()
    {
        using var e = new TestEnv();
        Directory.CreateDirectory(Dir(e));
        File.WriteAllBytes(SessionFile(e, "bad.json"), [.. Encoding.UTF8.GetBytes("{\"Meta\":" + MetaJson("bad") + ",\"Session\":{\"t\":\""), 0xFF, 0xFE, .. "\"}}"u8]);
        var s = e.Sessions();
        Assert.Null(await s.LoadAsync("bad", default));
        Assert.Empty(await s.ListAsync(default));
        Assert.NotEmpty(e.Log.Messages);
    }

    [Fact]
    public async Task A_session_file_copied_under_another_name_is_not_a_second_session()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await s.SaveAsync(Meta("original"), "{\"n\":1}", default);
        File.Copy(SessionFile(e, "original.json"), SessionFile(e, "copy.json"));
        File.Copy(SessionFile(e, "original.json"), SessionFile(e, "original (1).json"));
        File.Copy(SessionFile(e, "original.meta.json"), SessionFile(e, "copy.meta.json"));

        Assert.Equal(["original"], (await s.ListAsync(default)).Select(m => m.Id));
        Assert.Null(await s.LoadAsync("copy", default));
        Assert.Equal("{\"n\":1}", (await s.LoadAsync("original", default))!.Value.Serialized);
        // the listing did not "repair" the original's meta file from one of the copies
        Assert.Equal(MetaJson("original"), File.ReadAllText(SessionFile(e, "original.meta.json")));
    }

    [Fact]
    public async Task Envelope_with_a_bom_unknown_properties_and_either_property_order_still_loads()
    {
        using var e = new TestEnv();
        Directory.CreateDirectory(Dir(e));
        const string session = "{\"messages\":[ {\"t\":\"a\"} ],\"n\":1.0}";
        File.WriteAllBytes(SessionFile(e, "bom.json"), [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(
            "{ \"Future\": {\"x\":[1,2,{\"y\":null}]}, \"Session\": " + session + " , \"Note\": \"n\", \"Meta\": " + MetaJson("bom") + " }")]);
        var s = e.Sessions();

        var loaded = await s.LoadAsync("bom", default);
        Assert.Equal(session, loaded!.Value.Serialized);                        // exactly the stored text, inner spacing included
        Assert.Equal(Meta("bom"), loaded.Value.Meta);
        Assert.Equal([Meta("bom")], await s.ListAsync(default));
        Assert.Empty(e.Log.Messages);
    }

    [Theory]
    [InlineData("{\"a\":\"\ud83d\ude00 emoji and \\ud83d\\ude00 escaped\"}")]
    [InlineData("{\"a\":1} ")]
    [InlineData("\t{\"a\":1}")]
    [InlineData("{\"a\":1}{\"b\":2}")]
    [InlineData("[1,2,3]")]
    [InlineData("true")]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"Meta\":{},\"Session\":{},\"Serialized\":\"x\"}")]          // a payload that looks like an envelope
    [InlineData("\u00a0")]
    public async Task Unusual_payloads_read_back_character_for_character(string payload)
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await s.SaveAsync(Meta("p"), payload, default);
        Assert.Equal(payload, (await s.LoadAsync("p", default))!.Value.Serialized);
        Assert.Empty(e.Log.Messages);
    }

    [Fact]
    public async Task Json_nested_deeper_than_the_reader_accepts_is_still_stored_and_read_back()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        foreach (var depth in new[] { 511, 512, 513, 2000 })
        {
            var payload = new string('[', depth) + new string(']', depth);
            await s.SaveAsync(Meta("deep"), payload, default);
            Assert.Equal(payload, (await s.LoadAsync("deep", default))!.Value.Serialized);
        }
        Assert.Equal(["deep"], (await s.ListAsync(default)).Select(m => m.Id));
        Assert.Empty(e.Log.Messages);
    }

    [Fact]
    public async Task Saving_again_replaces_the_session_as_a_whole_and_leaves_no_temp_files()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        await s.SaveAsync(Meta("s"), "{\"long\":\"" + new string('x', 5000) + "\"}", default);
        var later = Meta("s") with { UpdatedAt = Meta("s").UpdatedAt.AddHours(1), Title = "renamed" };
        await s.SaveAsync(later, "{\"short\":1}", default);

        var loaded = await s.LoadAsync("s", default);
        Assert.Equal("{\"short\":1}", loaded!.Value.Serialized);
        Assert.Equal(later, loaded.Value.Meta);
        Assert.Equal([later], await s.ListAsync(default));
        Assert.Equal(["s.json", "s.meta.json"], Directory.GetFiles(Dir(e)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_meta_file_that_cannot_be_written_does_not_fail_the_save_and_listing_reads_the_session_itself()
    {
        using var e = new TestEnv();
        Directory.CreateDirectory(SessionFile(e, "s.meta.json"));               // a directory sits where the meta file belongs
        var s = e.Sessions();

        await s.SaveAsync(Meta("s"), "{\"a\":1}", default);

        Assert.Equal("{\"a\":1}", (await s.LoadAsync("s", default))!.Value.Serialized);
        Assert.Equal([Meta("s")], await s.ListAsync(default));
        Assert.True(Directory.Exists(SessionFile(e, "s.meta.json")));
        Assert.Empty(Directory.GetFiles(Dir(e), "*.tmp"));
        Assert.DoesNotContain(e.Log.Messages, m => m.StartsWith("Warning") || m.StartsWith("Error"));
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData("a b")]
    [InlineData("ä")]
    [InlineData(".")]
    [InlineData("con:")]
    public async Task Ids_with_characters_outside_the_safe_set_are_rejected_everywhere(string id)
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        Assert.False(SessionStore.IsValidId(id));
        await Assert.ThrowsAsync<ArgumentException>(() => s.SaveAsync(Meta(id), "{}", default));
        await Assert.ThrowsAsync<ArgumentException>(() => s.SaveSummaryAsync(id, "text", default));
        Assert.Null(await s.LoadAsync(id, default));
        Assert.Null(await s.LoadSummaryAsync(id, default));
        Assert.False(Directory.Exists(Dir(e)));
    }

    [Fact]
    public async Task Id_length_limit_is_128_characters()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        var longest = new string('a', 128);
        await s.SaveAsync(Meta(longest), "{}", default);
        Assert.NotNull(await s.LoadAsync(longest, default));
        await Assert.ThrowsAsync<ArgumentException>(() => s.SaveAsync(Meta(longest + "a"), "{}", default));
        Assert.True(SessionStore.IsValidId("A-Z_a-z_0-9"));
    }

    [Fact]
    public async Task Summary_is_replaced_as_a_whole_and_survives_next_to_a_damaged_session()
    {
        using var e = new TestEnv();
        var s = e.Sessions();
        Assert.Equal(".ass/sessions/s.summary.md", await s.SaveSummaryAsync("s", "first, much longer summary text", default));
        await s.SaveSummaryAsync("s", "second", default);
        Put(e, "s.json", "{{{");
        Assert.Equal("second", await s.LoadSummaryAsync("s", default));
        Assert.Empty(await s.ListAsync(default));
        Assert.Empty(Directory.GetFiles(Dir(e), "*.tmp"));
    }
}

public class SettingsFileShapeTests
{
    private static JsonObject ReadCfg(TestEnv e) => JsonNode.Parse(File.ReadAllText(e.ProgramFile))!.AsObject();

    [Theory]
    [InlineData("{\"Ass\": 5, \"Other\": 1}")]
    [InlineData("{\"Ass\": \"text\", \"Other\": 1}")]
    [InlineData("{\"Ass\": [1,2], \"Other\": 1}")]
    [InlineData("{\"Ass\": null, \"Other\": 1}")]
    public async Task A_section_that_is_not_an_object_reads_as_defaults_and_is_replaced_by_the_first_save(string json)
    {
        using var e = new TestEnv();
        e.WriteProgram(json);
        var p = e.Settings();
        Assert.Equal(new AssSettings().Model, (await p.LoadAsync(default)).Model);

        await p.SaveSettingAsync("Model", "m", default);

        var cfg = ReadCfg(e);
        Assert.Equal("m", (string?)cfg["Ass"]!["Model"]);
        Assert.Equal(1, (int)cfg["Other"]!);
        Assert.Equal(2, cfg.Count);
        Assert.Equal("m", (await p.LoadAsync(default)).Model);
        Assert.Empty(e.Warnings);
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("\"just text\"")]
    [InlineData("42")]
    public async Task A_file_that_is_json_but_not_an_object_is_ignored_with_a_warning_and_never_overwritten(string json)
    {
        using var e = new TestEnv();
        e.WriteProgram(json);
        var p = e.Settings();
        Assert.Equal(new AssSettings().Model, (await p.LoadAsync(default)).Model);
        Assert.Contains(e.Log.Messages, m => m.StartsWith("Warning") && m.Contains("not a JSON object"));

        await p.SaveSettingAsync("Model", "m", default);
        Assert.Equal(json, File.ReadAllText(e.ProgramFile));
        Assert.Equal("m", (await p.LoadAsync(default)).Model);
        Assert.Single(e.Warnings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    public async Task An_empty_file_is_an_empty_configuration_and_can_be_saved_to(string content)
    {
        using var e = new TestEnv();
        e.WriteProgram(content);
        var p = e.Settings();
        Assert.Equal(new AssSettings().Model, (await p.LoadAsync(default)).Model);
        await p.SaveSettingAsync("Model", "m", default);
        Assert.Equal("m", (string?)ReadCfg(e)["Ass"]!["Model"]);
        Assert.Empty(e.Log.Messages);
        Assert.Empty(e.Warnings);
    }

    [Fact]
    public async Task Saving_keeps_the_spelling_of_an_existing_section_and_replaces_a_key_whatever_its_case()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"ass\":{\"MODEL\":\"old\",\"provider\":\"ollama\",\"custom\":{\"keep\":true}}}");
        var p = e.Settings();
        await p.SaveSettingAsync("model", "new", default);
        await p.SaveSettingAsync("MaxOutputTokens", 123, default);
        await p.SaveSettingAsync("AllowedCommands", new[] { "make", "npm test" }, default);
        await p.SaveSettingAsync("NotAKnownSetting", true, default);
        await p.SaveSettingAsync("provider", null, default);

        var cfg = ReadCfg(e);
        Assert.Equal(["ass"], cfg.Select(kv => kv.Key));
        var section = cfg["ass"]!.AsObject();
        Assert.Equal(["custom", "Model", "MaxOutputTokens", "AllowedCommands", "NotAKnownSetting", "Provider"], section.Select(kv => kv.Key));
        Assert.Equal("new", (string?)section["Model"]);
        Assert.Equal(123, (int)section["MaxOutputTokens"]!);
        Assert.Equal(["make", "npm test"], section["AllowedCommands"]!.AsArray().Select(n => (string?)n));
        Assert.True((bool)section["NotAKnownSetting"]!);
        Assert.Null(section["Provider"]);                                        // known keys are written with their canonical spelling
        Assert.True((bool)section["custom"]!["keep"]!);

        var s = await p.LoadAsync(default);
        Assert.Equal(("new", 123), (s.Model, s.MaxOutputTokens));
        Assert.Equal(["make", "npm test"], s.AllowedCommands);
        Assert.Equal(new AssSettings().Provider, s.Provider);
    }

    [Theory]
    [InlineData("APIKEY")]
    [InlineData("apiKey")]
    [InlineData("ApiKey:Nested")]
    [InlineData("ApiKey.Nested")]
    [InlineData("HEADERS")]
    [InlineData("Headers.Authorization")]
    [InlineData("headers:Authorization")]
    public async Task Secret_keys_are_refused_in_any_case_and_with_any_sub_path_and_nothing_is_created(string key)
    {
        using var e = new TestEnv();
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => e.Settings().SaveSettingAsync(key, "secret-value", default));
        Assert.DoesNotContain("secret-value", ex.Message);
        Assert.False(File.Exists(e.ProgramFile));
    }

    [Fact]
    public async Task Declined_roots_ignore_blank_entries_and_keep_the_other_entries_and_the_keys_spelling()
    {
        using var e = new TestEnv();
        var elsewhere = Path.Combine(e.Root, "elsewhere");
        e.WriteProgram(JsonSerializer.Serialize(new Dictionary<string, object> { ["Ass"] = new Dictionary<string, object> { ["gitinitdeclinedroots"] = new object?[] { "", "  ", elsewhere } } }));
        Assert.True((await e.Settings().LoadAsync(default)).OfferGitInit);       // blank entries never match the current root

        e.WriteProgram(JsonSerializer.Serialize(new Dictionary<string, object> { ["Ass"] = new Dictionary<string, object> { ["gitinitdeclinedroots"] = new object?[] { 5, elsewhere } } }));
        var p = e.Settings();
        await p.RememberGitInitDeclinedAsync(e.Project, default);
        await p.RememberGitInitDeclinedAsync(Path.Combine(e.Project, "sub", ".."), default);   // the same directory, written differently

        var section = ReadCfg(e)["Ass"]!.AsObject();
        Assert.Equal(["gitinitdeclinedroots"], section.Select(kv => kv.Key));    // the existing spelling of the key is kept, not duplicated
        Assert.Equal(["5", elsewhere, SettingsProvider.CanonicalRoot(e.Project)], section["gitinitdeclinedroots"]!.AsArray().Select(n => n!.ToString()));
        Assert.False((await p.LoadAsync(default)).OfferGitInit);
    }

    [Theory]
    [InlineData("\"not a list\"")]
    [InlineData("{\"a\":1}")]
    [InlineData("7")]
    public async Task A_declined_or_trusted_value_that_is_not_a_list_is_replaced_by_a_list(string value)
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"GitInitDeclinedRoots\":" + value + ",\"TrustedSkillSets\":" + value + ",\"Model\":\"m\"}}");
        var p = e.Settings();
        await p.RememberGitInitDeclinedAsync(e.Project, default);
        await p.AddTrustedSkillSetAsync("key-1", default);

        var section = ReadCfg(e)["Ass"]!.AsObject();
        Assert.Equal([SettingsProvider.CanonicalRoot(e.Project)], section["GitInitDeclinedRoots"]!.AsArray().Select(n => (string?)n));
        Assert.Equal(["key-1"], section["TrustedSkillSets"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("m", (string?)section["Model"]);
        Assert.True(await p.IsTrustedAsync("key-1", default));
        Assert.False((await p.LoadAsync(default)).OfferGitInit);
    }

    [Fact]
    public async Task Trusted_keys_are_stored_once_matched_exactly_and_blank_entries_are_not_trust()
    {
        using var e = new TestEnv();
        e.WriteProgram("{\"Ass\":{\"trustedskillsets\":[\"\",\"  \",5,\"old-key\"]}}");
        var p = e.Settings();
        Assert.True(await p.IsTrustedAsync("old-key", default));
        Assert.False(await p.IsTrustedAsync("", default));
        Assert.False(await p.IsTrustedAsync("  ", default));
        Assert.False(await p.IsTrustedAsync("OLD-KEY", default));
        Assert.False(await p.IsTrustedAsync("old", default));

        await p.AddTrustedSkillSetAsync("new-key", default);
        await p.AddTrustedSkillSetAsync("new-key", default);
        await p.AddTrustedSkillSetAsync("old-key", default);

        var section = ReadCfg(e)["Ass"]!.AsObject();
        Assert.Equal(["trustedskillsets"], section.Select(kv => kv.Key));
        Assert.Equal(5, section["trustedskillsets"]!.AsArray().Count);
        Assert.Equal("new-key", (string?)section["trustedskillsets"]![4]);
        Assert.True(await p.IsTrustedAsync("new-key", default));
        Assert.Equal(["5", "old-key", "new-key"], (await p.LoadAsync(default)).TrustedSkillSets);
    }

    [Fact]
    public async Task Environment_variables_without_a_name_after_the_prefix_or_with_another_prefix_are_ignored()
    {
        using var e = new TestEnv();
        e.Env["ASS_"] = "nothing";
        e.Env["ASSISTANT_Ass__Model"] = "wrong-prefix";
        e.Env["Ass__Model"] = "no-prefix";
        e.Env["ASS_Ass__Model"] = null;
        var s = await e.Settings().LoadAsync(default);
        Assert.Equal(new AssSettings().Model, s.Model);

        // the key shortcuts: ASS_API_KEY first, then OPENAI_API_KEY; blank values do not count
        e.Env["OPENAI_API_KEY"] = "openai";
        Assert.Equal("openai", (await e.Settings().LoadAsync(default)).ApiKey);
        e.Env["ASS_API_KEY"] = "   ";
        Assert.Equal("openai", (await e.Settings().LoadAsync(default)).ApiKey);
        e.Env["ASS_API_KEY"] = "ass";
        Assert.Equal("ass", (await e.Settings().LoadAsync(default)).ApiKey);
    }

    [Fact]
    public void Canonical_root_drops_trailing_separators_and_dot_segments_but_keeps_the_filesystem_root()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        Assert.Equal(root, SettingsProvider.CanonicalRoot(root));
        var dir = Path.Combine(root, "a", "b");
        Assert.Equal(dir, SettingsProvider.CanonicalRoot(dir + Path.DirectorySeparatorChar));
        Assert.Equal(dir, SettingsProvider.CanonicalRoot(Path.Combine(dir, "c", "..")));
        Assert.Equal(dir, SettingsProvider.CanonicalRoot(Path.Combine(dir, ".")));
    }
}

public class ProjectMemoryFailureTests
{
    private static bool Unix => !OperatingSystem.IsWindows();

    [Fact]
    public async Task A_file_where_the_ass_directory_belongs_makes_writes_fail_with_a_code()
    {
        using var e = new TestEnv();
        File.WriteAllText(Path.Combine(e.Project, ".ass"), "not a directory");
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.Equal("memory.write_failed", (await m.AppendAsync("note", default)).Error?.Code);
        Assert.Equal("memory.write_failed", (await m.EnsureFileAsync(default)).Error?.Code);
        Assert.Null(await m.LoadAsync(default));
        Assert.Empty(await m.ListSourcesAsync(default));
        Assert.Equal("not a directory", File.ReadAllText(Path.Combine(e.Project, ".ass")));
    }

    [Fact]
    public async Task A_directory_where_the_memory_file_belongs_makes_writes_fail_and_leaves_no_temp_file()
    {
        using var e = new TestEnv();
        var path = Path.Combine(e.Project, ".ass", "MEMORY.md");
        Directory.CreateDirectory(path);
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.Equal("memory.write_failed", (await m.AppendAsync("note", default)).Error?.Code);
        Assert.Equal("memory.write_failed", (await m.EnsureFileAsync(default)).Error?.Code);
        Assert.Null(await m.LoadAsync(default));
        Assert.Equal(["MEMORY.md"], Directory.GetFileSystemEntries(Path.Combine(e.Project, ".ass")).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFileSystemEntries(path));
    }

    [Fact]
    public async Task A_read_only_memory_directory_keeps_the_old_content_and_reports_failure()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        using var e = new TestEnv();
        var dir = Path.Combine(e.Project, ".ass");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "MEMORY.md"), "- old\n");
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var m = new ProjectMemory(new FakeRoot(e.Project));
            Assert.Equal("memory.write_failed", (await m.AppendAsync("new", default)).Error?.Code);
            Assert.Equal("- old\n", File.ReadAllText(Path.Combine(dir, "MEMORY.md")));
            Assert.Equal(["MEMORY.md"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName));
            Assert.Equal("- old\n", await m.LoadAsync(default));
        }
        finally { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public async Task Text_with_a_nul_character_or_only_line_breaks_is_refused_and_nothing_is_written()
    {
        using var e = new TestEnv();
        var m = new ProjectMemory(new FakeRoot(e.Project));
        Assert.Equal("memory.invalid", (await m.AppendAsync("a\0b", default)).Error?.Code);
        Assert.Equal("memory.empty", (await m.AppendAsync("\r\n\r\n", default)).Error?.Code);
        Assert.Equal("memory.empty", (await m.AppendAsync(null!, default)).Error?.Code);
        Assert.False(File.Exists(Path.Combine(e.Project, ".ass", "MEMORY.md")));

        Assert.True((await m.AppendAsync("  one\r\n\r\n   two  \n three ", default)).IsSuccess);
        Assert.Equal("- one two three\n", File.ReadAllText(Path.Combine(e.Project, ".ass", "MEMORY.md")));
        Assert.Equal(".ass/MEMORY.md", m.MemoryFilePath);
        Assert.Equal([".ass/MEMORY.md"], await m.ListSourcesAsync(default));
    }

    [Fact]
    public async Task A_symlinked_ass_directory_that_leaves_the_workspace_is_never_written_or_read()
    {
        if (!Unix) return;
        using var e = new TestEnv();
        var outside = Path.Combine(e.Root, "outside-ass");
        Directory.CreateDirectory(Path.Combine(outside, "rules"));
        File.WriteAllText(Path.Combine(outside, "MEMORY.md"), "outside memory\n");
        File.WriteAllText(Path.Combine(outside, "rules", "r.md"), "outside rule\n");
        Directory.CreateSymbolicLink(Path.Combine(e.Project, ".ass"), outside);
        File.WriteAllText(Path.Combine(e.Project, "CLAUDE.md"), "inside fallback\n");
        var m = new ProjectMemory(new PhysicalRoot(e.Project));

        Assert.Equal("path.outside_root", (await m.AppendAsync("note", default)).Error?.Code);
        Assert.Equal("path.outside_root", (await m.EnsureFileAsync(default)).Error?.Code);
        Assert.Equal("inside fallback\n", await m.LoadAsync(default));
        Assert.Equal(["CLAUDE.md"], await m.ListSourcesAsync(default));
        Assert.Equal("outside memory\n", File.ReadAllText(Path.Combine(outside, "MEMORY.md")));
        Assert.Equal(["MEMORY.md", "rules"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Fallback_files_are_used_in_order_and_a_blank_one_is_passed_over()
    {
        using var e = new TestEnv();
        var m = new ProjectMemory(new FakeRoot(e.Project));
        File.WriteAllText(Path.Combine(e.Project, "CLAUDE.md"), "claude");
        Assert.Equal(["CLAUDE.md"], await m.ListSourcesAsync(default));
        File.WriteAllText(Path.Combine(e.Project, "ASS.md"), "ass");
        Assert.Equal("ass", await m.LoadAsync(default));
        Directory.CreateDirectory(Path.Combine(e.Project, ".ass"));
        File.WriteAllText(Path.Combine(e.Project, ".ass", "MEMORY.md"), " \n\t\n");
        Assert.Equal("ass", await m.LoadAsync(default));                         // a blank memory file does not hide the fallback
        File.WriteAllText(Path.Combine(e.Project, ".ass", "MEMORY.md"), "memory");
        Assert.Equal("memory", await m.LoadAsync(default));
        Assert.Equal([".ass/MEMORY.md"], await m.ListSourcesAsync(default));
    }
}

public class LessonUsageFileTests
{
    private static LessonDraft Draft(string title = "Run EF migrations with the Cli startup project") =>
        new(title, LessonKind.Practice, "Adding an EF migration", "Pass --startup-project src/Ass.Cli to dotnet ef.", null, ["ef", "migrations"], []);

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{}")]
    [InlineData("{\"lessons\":[]}")]
    [InlineData("{\"lessons\":\"x\"}")]
    [InlineData("{\"lessons\":{\"good\":{\"hits\":1}}")]                         // truncated
    public void Unreadable_usage_files_count_as_no_entries(string text) => Assert.Empty(LessonUsageFile.Parse(text));

    [Fact]
    public void Each_entry_is_read_on_its_own_and_bad_fields_fall_back_to_zero_and_never()
    {
        var usage = LessonUsageFile.Parse("""
            { "version": 99, "lessons": {
                "good": { "hits": 3, "last_used": "2026-01-02T03:04:05.0000000+02:00", "extra": true },
                "negative": { "hits": -4 },
                "fraction": { "hits": 1.5, "last_used": 7 },
                "text": { "hits": "3", "last_used": "yesterday" },
                "huge": { "hits": 99999999999 },
                "empty": {},
                "not-an-object": 5,
                "../escape": { "hits": 9 },
                "Bad Id": { "hits": 9 }
            } }
            """);
        Assert.Equal(["empty", "fraction", "good", "huge", "negative", "text"], usage.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new LessonUsage(3, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))), usage["good"]);
        foreach (var id in new[] { "empty", "fraction", "huge", "negative", "text" }) Assert.Equal(new LessonUsage(0, null), usage[id]);
    }

    [Fact]
    public void Serialized_usage_is_sorted_versioned_and_reads_back_the_same()
    {
        var when = new DateTimeOffset(2026, 3, 4, 5, 6, 7, 123, TimeSpan.FromHours(-5));
        var usage = new Dictionary<string, LessonUsage> { ["zeta"] = new(2, when), ["alpha"] = new(0, null) };
        var text = LessonUsageFile.Serialize(usage);
        Assert.EndsWith("}\n", text);
        Assert.True(text.IndexOf("alpha", StringComparison.Ordinal) < text.IndexOf("zeta", StringComparison.Ordinal));
        Assert.Equal(1, JsonNode.Parse(text)!["version"]!.GetValue<int>());
        var back = LessonUsageFile.Parse(text);
        Assert.Equal(2, back.Count);
        Assert.Equal(new LessonUsage(2, when), back["zeta"]);
        Assert.Equal(when.Offset, back["zeta"].LastUsed!.Value.Offset);
        Assert.Equal(new LessonUsage(0, null), back["alpha"]);
    }

    [Fact]
    public async Task A_usage_file_that_is_a_link_is_neither_read_nor_written_through()
    {
        if (OperatingSystem.IsWindows()) return;
        using var env = new TestEnv();
        var store = new LessonStore(new FakeRoot(env.Project));
        var id = (await store.SaveAsync(Draft(), default)).Value.Lesson.Id;
        var stateDir = Path.Combine(env.Project, ".ass", "state");
        Directory.CreateDirectory(stateDir);
        var target = Path.Combine(env.Project, "elsewhere.json");                // inside the workspace: only the link itself is the problem
        var planted = LessonUsageFile.Serialize(new Dictionary<string, LessonUsage> { [id] = new(41, null) });
        File.WriteAllText(target, planted);
        File.CreateSymbolicLink(Path.Combine(stateDir, "lesson-usage.json"), target);

        Assert.Equal(0, (await store.GetAsync(id, default))!.Hits);
        await store.MarkUsedAsync([id], default);

        Assert.Equal(planted, File.ReadAllText(target));
        Assert.NotNull(new FileInfo(Path.Combine(stateDir, "lesson-usage.json")).LinkTarget);
        Assert.Equal(0, (await store.GetAsync(id, default))!.Hits);
        Assert.Empty(Directory.GetFiles(stateDir, "*.tmp"));
    }

    [Fact]
    public async Task A_damaged_usage_file_costs_only_the_counters_and_is_rewritten_by_the_next_use()
    {
        using var env = new TestEnv();
        var store = new LessonStore(new FakeRoot(env.Project));
        var id = (await store.SaveAsync(Draft(), default)).Value.Lesson.Id;
        await store.MarkUsedAsync([id], default);
        var file = Path.Combine(env.Project, ".ass", "state", "lesson-usage.json");
        Assert.Equal(1, (await store.GetAsync(id, default))!.Hits);

        File.WriteAllText(file, "{ \"lessons\": { \"" + id + "\": { \"hits\": 1");   // cut off mid-write
        var fresh = new LessonStore(new FakeRoot(env.Project));
        var lesson = await fresh.GetAsync(id, default);
        Assert.NotNull(lesson);
        Assert.Equal(0, lesson.Hits);
        Assert.Single(await fresh.ListAsync(false, default));

        await fresh.MarkUsedAsync([id], default);
        Assert.Equal(1, LessonUsageFile.Parse(File.ReadAllText(file))[id].Hits);
        Assert.Equal(1, (await fresh.GetAsync(id, default))!.Hits);
        Assert.True(File.Exists(Path.Combine(env.Project, ".ass", "state", ".gitignore")));
    }
}

public class SharedLessonEdgeTests
{
    private static Lesson Shared(string id, string title = "EF startup project", string rule = "Pass --startup-project") =>
        new(id, title, LessonKind.Practice, "Adding an EF migration", rule, null, ["ef"], [], DateTimeOffset.UnixEpoch, null, 0, 1, false, Shared: true);

    private static (CompositeLessonStore Store, string SharedDir) New(TestEnv env, bool configured = true)
    {
        var dir = Path.Combine(env.Root, "shared");
        return (new CompositeLessonStore(new LessonStore(new FakeRoot(env.Project)), new SharedLessonSource(configured ? dir : null)), dir);
    }

    [Fact]
    public async Task Publishing_needs_a_configured_directory_and_a_valid_id()
    {
        using var env = new TestEnv();
        var (unconfigured, dir) = New(env, configured: false);
        Assert.Equal("lessons.shared_not_configured", (await unconfigured.PublishAsync(Shared("ok-id"), false, default)).Error?.Code);
        Assert.False(await unconfigured.ExistsAsync("ok-id", default));
        Assert.Null(unconfigured.SharedDirectory);
        Assert.False(Directory.Exists(dir));

        var (store, _) = New(env);
        foreach (var bad in new[] { "../escape", "a/b", "Has Space", "" })
        {
            Assert.Equal("lessons.invalid", (await store.PublishAsync(Shared(bad), true, default)).Error?.Code);
            Assert.False(await store.ExistsAsync(bad, default));
        }
        Assert.False(Directory.Exists(dir));                                     // nothing is created for a refused lesson
        Assert.Equal(["proj"], Directory.GetFileSystemEntries(env.Root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_published_lesson_exists_is_visible_at_once_and_is_stored_active_whatever_was_passed_in()
    {
        using var env = new TestEnv();
        var (store, dir) = New(env);
        Assert.False(await store.ExistsAsync("ef-startup", default));
        Assert.True((await store.PublishAsync(Shared("ef-startup") with { Retired = true, Shared = false }, false, default)).IsSuccess);

        Assert.True(await store.ExistsAsync("ef-startup", default));
        Assert.Equal("lessons.exists", (await store.PublishAsync(Shared("ef-startup"), false, default)).Error?.Code);
        var listed = Assert.Single(await store.ListAsync(false, default));
        Assert.True(listed.Shared);
        Assert.False(listed.Retired);
        Assert.Equal(JsonSerializer.Serialize(listed), JsonSerializer.Serialize(await store.GetAsync("ef-startup", default)));
        Assert.Equal(["ef-startup.md"], Directory.GetFiles(dir).Select(Path.GetFileName));
        Assert.Equal(dir, store.SharedDirectory);
        Assert.True(store.IsConfigured);

        // an overwrite is seen by the very next read although the file is cached
        Assert.True((await store.PublishAsync(Shared("ef-startup", rule: "A different rule now"), true, default)).IsSuccess);
        Assert.Equal("A different rule now", (await store.GetAsync("ef-startup", default))!.Rule);
    }

    [Fact]
    public async Task Search_with_no_usable_terms_or_no_room_returns_nothing_and_shared_results_respect_the_cap()
    {
        using var env = new TestEnv();
        var (store, _) = New(env);
        await store.PublishAsync(Shared("shared-a", "EF startup project alpha"), false, default);
        await store.PublishAsync(Shared("shared-b", "EF startup project beta"), false, default);
        await store.PublishAsync(Shared("shared-retired", "EF startup project gamma"), false, default);
        await store.RetireAsync("shared-retired", default);                       // local tombstone hides it

        Assert.Empty(await store.SearchAsync("   ", 5, 1, default));
        Assert.Empty(await store.SearchAsync("startup", 0, 1, default));
        Assert.Empty(await store.SearchAsync("startup", -1, 1, default));
        Assert.Empty(await store.SearchAsync("unrelated-word", 5, 1, default));
        Assert.Equal(["shared-a", "shared-b"], (await store.SearchAsync("startup project", 5, 1, default)).Select(m => m.Lesson.Id).Order());
        Assert.Single(await store.SearchAsync("startup project", 1, 1, default));
        Assert.Empty(await store.SearchAsync("startup", 5, 1000, default));
    }

    [Fact]
    public async Task Rating_or_retiring_an_id_that_exists_nowhere_fails_like_the_local_store_and_bad_ids_are_not_looked_up()
    {
        using var env = new TestEnv();
        var (store, dir) = New(env);
        await store.PublishAsync(Shared("shared-one"), false, default);
        var sharedText = File.ReadAllText(Path.Combine(dir, "shared-one.md"));

        Assert.Equal("lessons.shared_readonly", (await store.RateAsync("shared-one", LessonVerdict.Misled, default)).Error?.Code);
        var missing = await store.RateAsync("nobody", LessonVerdict.Helped, default);
        Assert.True(missing.IsFailure);
        Assert.NotEqual("lessons.shared_readonly", missing.Error?.Code);
        Assert.True((await store.RetireAsync("nobody", default)).IsFailure);
        Assert.True((await store.RateAsync("../shared-one", LessonVerdict.Helped, default)).IsFailure);
        Assert.True((await store.RetireAsync("../shared-one", default)).IsFailure);

        Assert.Equal(sharedText, File.ReadAllText(Path.Combine(dir, "shared-one.md")));
        Assert.False(Directory.Exists(Path.Combine(env.Project, ".ass", "lessons")) && Directory.GetFiles(Path.Combine(env.Project, ".ass", "lessons")).Length > 0);
    }
}

/// <summary>
/// Like the real workspace root: every component of the path is followed through links before the containment check
/// (<see cref="FakeRoot"/> only follows a link in the last component).
/// </summary>
internal sealed class PhysicalRoot(string path) : IWorkspaceRoot
{
    public string RootPath => path;

    public Ass.Domain.Common.Result<string> Resolve(string p)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var current = root;
        foreach (var part in Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(root, p))).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            current = Path.GetFullPath(Path.Combine(current, part));
            if (new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true) is { } target) current = target.FullName;
        }
        return current == root || current.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? current
            : Ass.Domain.Common.Result<string>.Fail("path.outside_root", "outside");
    }

    public string ToRelative(string p) => p;
}

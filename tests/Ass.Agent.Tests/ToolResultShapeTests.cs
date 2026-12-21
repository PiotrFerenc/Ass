using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Features.Build;
using Ass.Application.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

/// <summary>Shape of tool results that stay in the conversation: read_file paging, short edit_file / apply_format_code results.</summary>
public class ToolResultShapeTests
{
    private static FileContent Content(int from, int count, int total, int width = 40, bool truncated = false) =>
        new("src/Big.cs", string.Join('\n', Enumerable.Range(from, count).Select(i => $"line{i} ".PadRight(width, 'x'))), total, truncated);

    [Fact]
    public void A_file_that_fits_is_returned_whole_without_a_paging_hint()
    {
        var text = ToolOutput.File(new FileContent("a.cs", "one\ntwo\n", 2, false), null);
        Assert.Equal("a.cs (2 lines total; line numbers are 1-based and not part of the file)\n1\tone\n2\ttwo", text);
    }

    [Fact]
    public void A_long_range_is_cut_on_a_line_boundary_and_ends_with_the_offset_to_continue_from()
    {
        // 2000 lines of ~45 characters: far more than the output limit, which used to cut mid-line and drop the hint.
        var text = ToolOutput.File(Content(1, 2000, 5000, truncated: true), null);

        Assert.True(text.Length <= ToolOutput.MaxChars, text.Length.ToString());
        var lines = text.Split('\n');
        var last = int.Parse(lines[^2].Split('\t')[0]);
        Assert.EndsWith("x", lines[^2]);                                    // the last shown line is complete
        Assert.Equal($"line{last} ".PadRight(40, 'x'), lines[^2].Split('\t')[1]);
        Assert.Equal($"[showing lines 1-{last} of 5000; continue with offset_line={last + 1}]", lines[^1]);
        Assert.True(last is > 100 and < 2000);
        Assert.DoesNotContain("output truncated", text);
    }

    [Fact]
    public void Paging_continues_from_the_given_offset()
    {
        var text = ToolOutput.File(Content(301, 2000, 5000, truncated: true), 301);
        var lines = text.Split('\n');
        Assert.StartsWith("301\tline301 ", lines[1]);
        var last = int.Parse(lines[^2].Split('\t')[0]);
        Assert.Equal($"[showing lines 301-{last} of 5000; continue with offset_line={last + 1}]", lines[^1]);
    }

    [Fact]
    public void A_range_cut_by_the_line_limit_of_the_file_system_also_gets_the_hint()
    {
        var text = ToolOutput.File(Content(1, 50, 5000, truncated: true), null);
        Assert.EndsWith("[showing lines 1-50 of 5000; continue with offset_line=51]", text);
    }

    [Fact]
    public void The_last_page_has_no_hint()
    {
        var text = ToolOutput.File(Content(4951, 50, 5000), 4951);
        Assert.DoesNotContain("[showing", text);
        Assert.EndsWith("x", text);
    }

    [Fact]
    public void A_single_line_longer_than_the_limit_is_cut_and_the_read_still_moves_on()
    {
        var text = ToolOutput.File(new FileContent("min.js", new string('a', 50_000) + "\nsecond", 2, false), null);
        Assert.True(text.Length <= ToolOutput.MaxChars);
        Assert.Contains("[line 1 is longer than the output limit and was cut]", text);
        Assert.EndsWith("[showing lines 1-1 of 2; continue with offset_line=2]", text);
    }

    [Fact]
    public async Task Read_file_tool_pages_a_large_file_end_to_end()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "big.cs"), string.Join('\n', Enumerable.Range(1, 3000).Select(i => $"// line {i} {new string('y', 30)}")));

        var first = await host.Call("read_file", ("path", "big.cs"));
        var hint = first.Split('\n')[^1];
        Assert.Matches(@"^\[showing lines 1-\d+ of 3000; continue with offset_line=\d+\]$", hint);
        var next = int.Parse(hint.Split("offset_line=")[1].TrimEnd(']'));

        var second = await host.Call("read_file", ("path", "big.cs"), ("offset_line", next));
        Assert.StartsWith($"{next}\t// line {next} ", second.Split('\n')[1]);
    }

    // ---- edit_file ----

    private const string TwoHunks = "--- a.cs\n+++ a.cs\n@@ -10,3 +10,4 @@\n ctx\n-old\n+new\n+more\n ctx\n@@ -40 +41 @@\n-x\n+y\n";

    [Fact]
    public void Edit_result_is_a_one_line_summary_with_the_changed_line_ranges()
    {
        var r = ToolOutput.Edited(new FileDiff("a.cs", "--- a.cs\n+++ a.cs\n@@ -10,3 +10,4 @@\n ctx\n-old\n+new\n+more\n ctx\n", 2, 1), replaceAll: false);
        Assert.Equal("Edited a.cs (+2 -1), lines 10-13.", r);
    }

    [Fact]
    public void Edit_result_never_repeats_the_diff_for_a_single_replacement()
    {
        var diff = "--- a.cs\n+++ a.cs\n@@ -1,400 +1,400 @@\n" + string.Join('\n', Enumerable.Range(0, 400).Select(i => $"-old line {i}\n+new line {i}"));
        var r = ToolOutput.Edited(new FileDiff("a.cs", diff, 400, 400), replaceAll: false);
        Assert.Equal("Edited a.cs (+400 -400), lines 1-400.", r);
    }

    [Fact]
    public void Replace_all_keeps_a_bounded_diff_because_the_model_did_not_pick_the_places()
    {
        var small = ToolOutput.Edited(new FileDiff("a.cs", TwoHunks, 3, 2), replaceAll: true);
        Assert.StartsWith("Edited a.cs (+3 -2), 2 places, lines 10-13, 41.\n--- a.cs", small);
        Assert.Contains("+more", small);

        var diff = "--- a.cs\n+++ a.cs\n" + string.Concat(Enumerable.Range(0, 300).Select(i => $"@@ -{i * 10 + 1} +{i * 10 + 1} @@\n-old value {i}\n+new value {i}\n"));
        var big = ToolOutput.Edited(new FileDiff("a.cs", diff, 300, 300), replaceAll: true);
        Assert.Contains("300 places", big);
        Assert.Contains("...", big.Split('\n')[0]);
        Assert.Contains("output truncated", big);
        Assert.True(big.Length < ToolOutput.MaxEditDiffChars + 500, big.Length.ToString());
    }

    [Fact]
    public void Hunk_ranges_and_diff_stat_are_read_from_the_unified_diff()
    {
        Assert.Equal(["10-13", "41"], ToolOutput.HunkRanges(TwoHunks));
        Assert.Empty(ToolOutput.HunkRanges("no hunks here"));
        Assert.Equal((3, 2), ToolOutput.DiffStat(TwoHunks));
    }

    [Fact]
    public async Task Edit_file_tool_description_and_result_agree()
    {
        using var host = new ToolHost();
        var description = host.Tools.Single(t => t.Name == "edit_file").Description;
        Assert.Contains("one-line summary", description);
        Assert.DoesNotContain("Returns the applied diff", description);
        File.WriteAllText(Path.Combine(host.Dir.Path, "a.txt"), "hello hello");
        var all = await host.Call("edit_file", ("path", "a.txt"), ("old_text", "hello"), ("new_text", "bye"), ("replace_all", true));
        Assert.StartsWith("Edited a.txt (+1 -1).\n", all);
        Assert.Contains("+bye", all);
    }

    // ---- apply_format_code ----

    [Fact]
    public void Format_result_reports_files_and_counts_instead_of_the_whole_diff()
    {
        var diff = "--- a/a.cs\n+++ b/a.cs\n@@ -1,2 +1,2 @@\n-class A{}\n+class A { }\n ctx\n" + new string('z', 20_000);
        var r = TestingToolOutput.RenderApplied(new FormatApplied(["a.cs", "b.cs"], diff, true));
        Assert.StartsWith("Formatted. Files: a.cs, b.cs\nChanged lines: +1 -1.", r);
        Assert.DoesNotContain("class A { }", r);
        Assert.True(r.Length < 300);
        Assert.Contains("no git diff available", TestingToolOutput.RenderApplied(new FormatApplied(["a.cs"], "", false)));
    }

    // ---- format previews outlive the turn, but not their age ----

    [Fact]
    public async Task Format_previews_survive_a_turn_boundary()
    {
        using var host = new ToolHost();
        var store = host.Services.GetRequiredService<FormatPreviewStore>();
        _ = host.Tools; // builds the catalog, which must share the registered store
        store.Store(new FormatPreview("fmt-1", null, ["a.cs"], [], 0, 0, true, 0, false, null, new Dictionary<string, string>()));

        // "Here is the preview, shall I apply it?" / "yes" is two turns.
        await host.Services.GetRequiredService<IAgentTurnHooks>().BeginTurnAsync(default);

        Assert.NotNull(store.Get("fmt-1"));
        // The tool reads the registered store (it used to keep a private one), so the id is still known to it.
        Assert.DoesNotContain("format.unknown_preview", await host.Call("apply_format_code", ("preview_id", "fmt-1")));
    }

    [Fact]
    public void Format_previews_are_bounded_and_expire()
    {
        static FormatPreview P(string id) => new(id, null, ["a.cs"], [], 0, 0, true, 0, false, null, new Dictionary<string, string>());
        var clock = new ManualClock();
        var store = new FormatPreviewStore(clock);

        for (var i = 0; i <= FormatPreviewStore.Capacity; i++) store.Store(P("fmt-" + i));
        Assert.Null(store.Get("fmt-0"));                           // the oldest left when the bound was exceeded
        Assert.NotNull(store.Get("fmt-" + FormatPreviewStore.Capacity));

        clock.Advance(FormatPreviewStore.DefaultTtl);
        Assert.NotNull(store.Get("fmt-1"));                        // exactly at the limit: still there
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(store.Get("fmt-1"));

        store.Store(P("fmt-new"));
        Assert.NotNull(store.Get("fmt-new"));
        store.Clear();
        Assert.Null(store.Get("fmt-new"));
    }

    [Fact]
    public void The_approval_diff_cache_expires_with_the_previews()
    {
        var clock = new ManualClock();
        var cache = new PreviewCache(clock);
        cache.Store("p1", "DIFF");
        clock.Advance(PreviewCache.DefaultTtl);
        Assert.Equal("DIFF", cache.Get("p1"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.Get("p1"));
        cache.Store("p1", "AGAIN");                                // an expired id can be stored again
        Assert.Equal("AGAIN", cache.Get("p1"));
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}

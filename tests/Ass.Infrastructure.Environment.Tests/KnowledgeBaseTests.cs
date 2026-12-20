namespace Ass.Infrastructure.Environment.Tests;

public class KnowledgeBaseTests : IDisposable
{
    private readonly TestDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private KnowledgeBaseService Kb() => new(_dir.Root);

    [Fact]
    public async Task Not_configured_and_missing_directory_are_reported()
    {
        var none = new KnowledgeBaseService(null);
        Assert.Equal("kb.not_configured", (await none.SearchAsync("x", null, 10, default)).Error!.Code);
        Assert.Equal("kb.not_configured", (await none.ReadAsync("a", null, null, default)).Error!.Code);
        Assert.Equal("kb.not_configured", (await none.ListAsync(null, default)).Error!.Code);
        var missing = new KnowledgeBaseService(Path.Combine(_dir.Path, "nope"));
        Assert.Equal("kb.not_found", (await missing.SearchAsync("x", null, 10, default)).Error!.Code);
    }

    [Fact]
    public async Task Search_ranks_files_with_more_distinct_words_first_and_shows_section()
    {
        _dir.Write("ops/deploy.md", "# Deploy\n\n## Rollback\nTo rollback a staging release run the script.\nnothing here\n");
        _dir.Write("ops/other.md", "rollback rollback rollback rollback\n");
        _dir.Write("misc/unrelated.md", "cats and dogs\n");

        var r = (await Kb().SearchAsync("rollback staging", null, 10, default)).Value;
        Assert.Equal(["ops/deploy.md", "ops/other.md"], r.Hits.Select(h => h.Path));
        Assert.Equal(2, r.Hits[0].MatchedTerms);
        var line = r.Hits[0].Lines.Single(l => l.Line == 4);     // the heading (line 3) matches too
        Assert.Contains("staging", line.Text);
        Assert.Equal("Rollback", line.Section);
        Assert.Equal(2, r.TotalMatchingFiles);
        Assert.Equal(3, r.FilesScanned);
    }

    [Fact]
    public async Task Search_ignores_case_and_polish_diacritics_in_both_directions()
    {
        _dir.Write("a.md", "Zażółć gęślą jaźń\n");
        _dir.Write("b.txt", "wdrozenie srodowiska\n");
        var kb = Kb();
        Assert.Equal("a.md", (await kb.SearchAsync("ZAZOLC", null, 10, default)).Value.Hits.Single().Path);
        Assert.Equal("b.txt", (await kb.SearchAsync("wdrożenie środowiska", null, 10, default)).Value.Hits.Single().Path);
    }

    [Fact]
    public async Task File_name_counts_and_glob_filters()
    {
        _dir.Write("deployment.md", "unrelated body\n");
        _dir.Write("notes.txt", "deployment is mentioned once\n");
        var kb = Kb();
        var all = (await kb.SearchAsync("deployment", null, 10, default)).Value;
        Assert.Equal(2, all.Hits.Count);
        Assert.Equal("deployment.md", all.Hits[0].Path);          // name bonus
        var md = (await kb.SearchAsync("deployment", "*.txt", 10, default)).Value;
        Assert.Equal("notes.txt", md.Hits.Single().Path);
        Assert.Equal("path.outside_root", (await kb.SearchAsync("x", "../*", 10, default)).Error!.Code);
    }

    [Fact]
    public async Task Skips_binary_hidden_and_linked_content()
    {
        _dir.Write("ok.md", "needle\n");
        File.WriteAllBytes(_dir.InRoot("blob.bin"), [0x6e, 0x65, 0x65, 0x64, 0x6c, 0x65, 0x00, 0x01]);
        _dir.Write(".git/config", "needle\n");
        _dir.Write(".hidden.md", "needle\n");
        File.WriteAllText(Path.Combine(_dir.Outside, "secret.md"), "needle\n");
        try { Directory.CreateSymbolicLink(_dir.InRoot("link"), _dir.Outside); File.CreateSymbolicLink(_dir.InRoot("flink.md"), Path.Combine(_dir.Outside, "secret.md")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }

        var hits = (await Kb().SearchAsync("needle", null, 10, default)).Value.Hits;
        Assert.Equal("ok.md", hits.Single().Path);
        var list = (await Kb().ListAsync(null, default)).Value;
        Assert.DoesNotContain(list, e => e.Path.Contains("secret") || e.Path.StartsWith(".") || e.Path.StartsWith("link"));
    }

    [Fact]
    public async Task Read_is_confined_to_the_knowledge_base()
    {
        _dir.Write("docs/a.md", "l1\nl2\nl3\n");
        File.WriteAllText(Path.Combine(_dir.Outside, "secret.md"), "top secret\n");
        var kb = Kb();

        var f = (await kb.ReadAsync("docs/a.md", 2, 1, default)).Value;
        Assert.Equal("docs/a.md", f.Path);
        Assert.Equal("l2", f.Text);
        Assert.True(f.Truncated);

        Assert.Equal("path.outside_root", (await kb.ReadAsync("../outside/secret.md", null, null, default)).Error!.Code);
        Assert.Equal("path.outside_root", (await kb.ReadAsync(Path.Combine(_dir.Outside, "secret.md"), null, null, default)).Error!.Code);
        try
        {
            File.CreateSymbolicLink(_dir.InRoot("docs/sneaky.md"), Path.Combine(_dir.Outside, "secret.md"));
            Assert.Equal("path.outside_root", (await kb.ReadAsync("docs/sneaky.md", null, null, default)).Error!.Code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        Assert.Equal("path.outside_root", (await kb.ListAsync("../outside", default)).Error!.Code);
    }

    [Fact]
    public async Task List_can_start_in_a_subdirectory()
    {
        _dir.Write("a/one.md", "1");
        _dir.Write("b/two.md", "22");
        var list = (await Kb().ListAsync("b", default)).Value;
        var e = Assert.Single(list);
        Assert.Equal("b/two.md", e.Path);
        Assert.Equal(2, e.Bytes);
        Assert.Equal("kb.not_found", (await Kb().ListAsync("a/one.md", default)).Error!.Code);
    }

    [Fact]
    public async Task Result_count_is_capped()
    {
        for (var i = 0; i < 60; i++) _dir.Write($"f{i:00}.md", "word\n");
        var r = (await Kb().SearchAsync("word", null, 500, default)).Value;
        Assert.Equal(50, r.Hits.Count);
        Assert.Equal(60, r.TotalMatchingFiles);
    }

    [Fact]
    public async Task Bom_is_not_part_of_the_first_line()
    {
        File.WriteAllBytes(_dir.InRoot("bom.md"), [0xEF, 0xBB, 0xBF, .. "# Release notes\nthe rollout is described here\n"u8]);
        File.WriteAllBytes(_dir.InRoot("first.md"), [0xEF, 0xBB, 0xBF, .. "rollout\n"u8]);
        var hits = (await Kb().SearchAsync("rollout", null, 10, default)).Value.Hits;
        var bom = hits.Single(h => h.Path == "bom.md");
        Assert.Equal("Release notes", bom.Lines.Single().Section);          // the heading on line 1 is recognised despite the BOM
        var first = hits.Single(h => h.Path == "first.md");
        Assert.Equal("rollout", first.Lines.Single().Text);                  // no stray U+FEFF in the reported text
    }

    [Fact]
    public async Task Sections_and_line_choice_for_reported_lines()
    {
        _dir.Write("doc.md", "alpha before any heading\n# One\nbeta\n##  Two  \r\nalpha beta\nalpha\n### Three\nalpha beta alpha\n#Four\nALPHA Beta\n");
        var hit = (await Kb().SearchAsync("alpha beta", null, 10, default)).Value.Hits.Single();
        // Best three lines (both terms, then more occurrences, then earlier), reported in file order with the heading above each.
        Assert.Equal([(5, "alpha beta", "Two"), (8, "alpha beta alpha", "Three"), (10, "ALPHA Beta", "Four")], hit.Lines.Select(l => (l.Line, l.Text, l.Section)));

        _dir.Write("plain.txt", "gamma\n");
        var plain = (await Kb().SearchAsync("gamma", null, 10, default)).Value.Hits.Single();
        Assert.Null(plain.Lines.Single().Section);
    }

    [Fact]
    public void Fold_ascii_shortcut_agrees_with_full_normalisation()
    {
        static string Reference(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (var ch in s.Normalize(System.Text.NormalizationForm.FormD))
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
                var c = char.ToLowerInvariant(ch);
                sb.Append(c switch { 'ł' => 'l', 'ø' => 'o', 'đ' => 'd', 'ß' => 's', _ => c });
            }
            return sb.ToString();
        }
        var all = new string(Enumerable.Range(0, 128).Select(i => (char)i).ToArray());
        foreach (var s in new[] { "", "lower only", "MiXed Case 123", all, "Zażółć GĘŚLĄ jaźń", "ASCII then é", "Straße Ø đ Ł", "İstanbul", "K\u212A" })
            Assert.Equal(Reference(s), KnowledgeBaseService.Fold(s));
    }

    [Fact]
    public async Task Mixed_case_and_non_ascii_lines_in_one_file()
    {
        _dir.Write("m.md", "DEPLOY Wdrożenie\ndeploy\nWDROZENIE deploy DePlOy\n");
        var hit = (await Kb().SearchAsync("deploy wdrozenie", null, 10, default)).Value.Hits.Single();
        Assert.Equal(2, hit.MatchedTerms);
        Assert.Equal([1, 2, 3], hit.Lines.Select(l => l.Line));
        Assert.Equal(2 * 100 + 6, hit.Score);
    }
}

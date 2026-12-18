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
}

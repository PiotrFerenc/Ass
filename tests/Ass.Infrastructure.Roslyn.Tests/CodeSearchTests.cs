using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Search;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

public sealed class SearchTextTests
{
    [Theory]
    [InlineData("OrderService", "Order Service")]
    [InlineData("HTTPServerError", "HTTP Server Error")]
    [InlineData("_max_retry2Count", "max retry 2 Count")]
    [InlineData("Sha256", "Sha 256")]
    [InlineData("IOrder", "I Order")]
    [InlineData("a-b, zażółćGęśl", "a b zażółć Gęśl")]
    [InlineData("", "")]
    public void Identifiers_split_into_words(string identifier, string words) => Assert.Equal(words, string.Join(' ', SearchText.Split(identifier)));

    [Theory]
    [InlineData("validate validates validated validating validation validator")]
    [InlineData("retry retries retried")]
    [InlineData("cancel cancelled cancelling cancellation")]
    [InlineData("run running")]
    [InlineData("map mapped mapping mapper")]
    [InlineData("order orders ordering")]
    [InlineData("cache caches cached caching")]
    [InlineData("render renderer rendering rendered")]
    [InlineData("install installation installer")]
    [InlineData("class classes")]
    public void Forms_of_a_word_share_a_stem(string forms) => Assert.Single(forms.Split(' ').Select(SearchText.Stem).Distinct());

    [Fact]
    public void Different_words_keep_different_stems() =>
        Assert.Equal(8, "interface internal process string status address user use".Split(' ').Select(SearchText.Stem).Distinct().Count());

    [Fact]
    public void Case_and_diacritics_do_not_matter() => Assert.Equal("zazolc gesla", SearchText.Normalize("ZAŻÓŁĆ Gęślą"));

    [Theory]
    [InlineData("tests/App/Orders.cs", true)]
    [InlineData("src/App.Tests/Orders.cs", true)]
    [InlineData("src/App.Tests.Common/Orders.cs", true)]
    [InlineData("src/App/OrderServiceTests.cs", true)]
    [InlineData("src/App/Testing/TestRunner.cs", false)]
    [InlineData("src/Contest/Latest.cs", false)]
    public void Test_code_is_recognised_by_its_path(string path, bool expected) => Assert.Equal(expected, Ass.Application.Common.TestCode.IsTest(path));
}

/// <summary>Search over plain files, with a workspace service that must not be asked to load anything.</summary>
public sealed class CodeSearchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ass-search-").FullName;
    private readonly DirectoryFiles _files;
    private readonly StubWorkspace _workspace = new(new InvalidOperationException("must not load"));
    private readonly RoslynCodeSearch _search;

    public CodeSearchTests()
    {
        _files = new DirectoryFiles(_dir);
        _search = new RoslynCodeSearch(_files, new TestRoot(_dir), _workspace, NullLogger<RoslynCodeSearch>.Instance);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>Stands in for the walk with ignore rules, which belongs to another project (and is tested there).</summary>
    private sealed class DirectoryFiles(string dir) : IWorkspaceFiles
    {
        public Action<string>? Yielding { get; set; }
        public IEnumerable<string> Enumerate(CancellationToken ct)
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                Yielding?.Invoke(f);
                yield return Path.GetRelativePath(dir, f).Replace('\\', '/');
            }
        }
    }

    /// <param name="aged">Old enough that its timestamp is trusted.</param>
    private string Write(string path, string source, bool aged = true)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, source);
        if (aged) File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddHours(-1));
        return full;
    }

    private async Task<CodeSearchResult> Search(string query, string? path = null, string? kind = null, int max = 15)
    {
        var r = await _search.SearchAsync(new CodeSearchRequest(query, path, kind, max), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(0, _workspace.Acquired);
        return r.Value;
    }

    private async Task<string[]> Names(string query, string? path = null, string? kind = null) => (await Search(query, path, kind)).Hits.Select(h => h.Name).ToArray();

    private void Shop()
    {
        Write("src/Shop/Shop.csproj", "<Project />");
        Write("src/Billing/Billing.csproj", "<Project />");
        Write("tests/Shop.Tests/Shop.Tests.csproj", "<Project />");
        Write("src/Shop/Orders/OrderService.cs", """
            namespace Shop.Orders;

            /// <summary>Places orders and <see cref="Refund"/> them.</summary>
            public class OrderService(IClock clock) : IOrderService
            {
                private readonly int _attempts = 3;

                /// <summary>Sends the parcel again after a failure.</summary>
                [Obsolete("legacy")]
                public void Redeliver(int id, string carrier)
                {
                    var delay = Backoff(id); // jitter
                    Log("courier unreachable");
                }

                public string Status { get; set; } = "";
                public event EventHandler? Shipped;
                public OrderService() : this(null!) { }
            }

            public interface IOrderService { void Redeliver(int id, [NotNull] string carrier); }
            public enum ParcelState { Waiting, Lost }
            public delegate void ParcelMoved(ParcelState state);
            public readonly record struct Weight(int Grams);
            """);
        Write("src/Billing/Invoice.cs", """
            namespace Shop.Billing;
            public sealed class InvoicePrinter { public void Print(string carrier) { var order = carrier; } }
            """);
        Write("tests/Shop.Tests/OrderServiceTests.cs", """
            namespace Shop.Tests;
            public class OrderServiceTests { public void Redeliver() { } }
            """);
    }

    [Fact]
    public async Task Finds_declarations_by_name_comment_text_and_body()
    {
        Shop();
        Assert.Equal("Redeliver", (await Names("redelivering"))[0]);
        Assert.Equal("Redeliver", (await Names("parcel failure"))[0]);
        Assert.Equal(["Redeliver"], await Names("courier"));
        Assert.Equal(["Redeliver"], await Names("jitter"));
        Assert.Equal(["Redeliver"], await Names("BACKOFF"));
        Assert.Equal(["Redeliver"], await Names("legacy"));
        Assert.Equal("ParcelState", (await Names("lost"))[0]);
        Assert.Equal("Weight", (await Names("grams"))[0]);
    }

    [Fact]
    public async Task A_hit_carries_location_signature_reason_and_source()
    {
        Shop();
        var result = await Search("redeliver jitter zxqw", "src/Shop", "method");
        var hit = result.Hits[0];
        Assert.Equal(("src/Shop/Orders/OrderService.cs", 9, 14), (hit.Path, hit.StartLine, hit.EndLine));
        Assert.Equal("Shop.Orders.OrderService", hit.Container);
        Assert.Equal("public void Redeliver(int id, string carrier)", hit.Signature);
        Assert.Equal("name: redeliver; text: jitter", hit.Reason);
        Assert.Equal(6, hit.Source!.Lines.Count);
        Assert.Equal("    [Obsolete(\"legacy\")]", hit.Source.Lines[0]);
        Assert.False(hit.Source.Cut);
        Assert.Null(hit.Usage);
        Assert.Equal(["zxqw"], result.UnknownTerms);
        Assert.Equal("void Redeliver(int id, string carrier)", result.Hits[1].Signature); // without the parameter's attribute
    }

    [Fact]
    public async Task The_name_beats_the_body_and_covering_the_query_beats_one_word()
    {
        Write("a/A.cs", "class Cleaner { void Run() { Retry(); Retry(); Retry(); Retry(); } }");
        Write("a/B.cs", "class Zeta { void RetryUpload() { } void RetryOther() { } void UploadOther() { } }");
        Assert.Equal(["RetryUpload", "RetryOther", "Run"], await Names("retry"));
        Assert.Equal("RetryUpload", (await Names("upload retry"))[0]);
        Assert.Equal("RetryOther", (await Names("RetryOther"))[0]);
    }

    [Fact]
    public async Task An_identifier_finds_its_exact_name_first_whatever_its_casing()
    {
        Write("a/A.cs", "class OrderServiceFactoryOptions { } class OrderService { } class Order { } class RequestTimeOutPolicy { } class Timeouts { }");
        Assert.Equal("OrderService", (await Names("OrderService"))[0]);
        Assert.Equal("OrderService", (await Names("orderservice"))[0]);
        Assert.Contains("RequestTimeOutPolicy", await Names("timeout"));
        Assert.Contains("Timeouts", await Names("TimeOut"));
    }

    [Fact]
    public async Task A_type_does_not_match_what_only_its_members_contain()
    {
        Write("a/A.cs", "class Holder { void Deep() { Quantum(); } }");
        Assert.Equal(["Deep"], await Names("quantum"));
    }

    [Fact]
    public async Task Test_code_ranks_below_product_code_unless_it_is_asked_for()
    {
        Shop();
        Assert.Equal("src/Shop/Orders/OrderService.cs", (await Search("OrderService")).Hits[0].Path);
        Assert.StartsWith("tests/", (await Search("redeliver")).Hits[^1].Path);
        Assert.Equal("OrderServiceTests", (await Names("order service tests"))[0]);
    }

    [Fact]
    public async Task An_abbreviation_falls_back_to_words_that_start_with_it()
    {
        Write("a/A.cs", "class Authentication { } class Other { }");
        var r = await Search("auth");
        Assert.Equal("Authentication", Assert.Single(r.Hits).Name);
        Assert.Equal("name: auth*", r.Hits[0].Reason);
        Assert.Empty(r.UnknownTerms);
    }

    [Fact]
    public async Task A_folder_or_namespace_matches_its_types_only()
    {
        Write("src/Persistence/A.cs", "class Store { void Put() { } }");
        Assert.Equal(["Store"], await Names("persistence"));
    }

    [Theory]
    [InlineData("type", "IOrderService,OrderService,ParcelMoved,ParcelState,Weight")]
    [InlineData("interface", "IOrderService")]
    [InlineData("enum", "ParcelState")]
    [InlineData("delegate", "ParcelMoved")]
    [InlineData("record", "Weight")]
    [InlineData("method", "Redeliver,Redeliver")]
    [InlineData("constructor", "OrderService")]
    [InlineData("property", "Status")]
    [InlineData("field", "_attempts")]
    [InlineData("event", "Shipped")]
    public async Task Kind_filters_the_hits(string kind, string expected)
    {
        Shop();
        var names = await Names("order service parcel weight grams redeliver status attempts shipped", "src/Shop", kind);
        Assert.Equal(expected.Split(','), names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Path_filters_by_directory_file_and_project_and_must_exist()
    {
        Shop();
        foreach (var path in new[] { "src/Billing", "src/Billing/Billing.csproj", "src/Billing/Invoice.cs" })
            Assert.Equal(["src/Billing/Invoice.cs"], (await Search("carrier", path)).Hits.Select(h => h.Path).Distinct());
        Assert.Equal(2, (await Search("carrier", ".")).Hits.Select(h => h.Path).Distinct().Count());
        foreach (var (path, code) in new[] { ("src/Bill", "path.not_found"), ("../x", "path.outside_root") })
            Assert.Equal(code, (await _search.SearchAsync(new CodeSearchRequest("carrier", path, null, 15), default)).Error?.Code);

        var elsewhere = await Search("courier", "src/Billing");
        Assert.Empty(elsewhere.Hits);
        Assert.Equal((1, 1), (elsewhere.OutsideMatches, elsewhere.FilesInScope));
        Assert.Equal([new CodeSearchProject("Shop", 1)], elsewhere.Projects);
    }

    [Fact]
    public async Task What_does_not_fit_is_counted_by_project()
    {
        Shop();
        var r = await Search("carrier order", max: 1);
        Assert.Single(r.Hits);
        Assert.True(r.TotalMatches > r.FullMatches);
        Assert.Equal(3, r.FullMatches); // both Redeliver of Shop and Print
        Assert.Equal([new CodeSearchProject("Shop", 2), new CodeSearchProject("Billing", 1)], r.Projects);
    }

    [Fact]
    public async Task Only_the_best_three_hits_carry_source_and_long_ones_are_cut()
    {
        Write("a/A.cs", $"class Holder\n{{\n    void Import()\n    {{\n{string.Concat(Enumerable.Repeat("        Step();\n", 60))}    }}\n    void ImportB() {{ }}\n    void ImportC() {{ }}\n    void ImportD() {{ }}\n}}\n");
        var hits = (await Search("import")).Hits;
        Assert.Equal([true, true, true, false], hits.Select(h => h.Source is not null));
        Assert.Equal((3, 65), (hits[0].StartLine, hits[0].EndLine));
        Assert.Equal(40, hits[0].Source!.Lines.Count);
        Assert.True(hits[0].Source!.Cut);
    }

    [Fact]
    public async Task Top_level_statements_and_broken_code_are_indexed_generated_code_is_not()
    {
        Write("a/Program.cs", "using System;\nvar host = Bootstrap();\nhost.Run();\n");
        Write("a/Broken.cs", "class Broken { void Salvage( { Bootstrap(); }");
        Write("a/Form.Designer.cs", "class Form { void Bootstrap() { } }");
        Write("a/obj/Gen.cs", "class Gen { void Bootstrap() { } }");
        var hits = (await Search("bootstrap")).Hits;
        Assert.Contains(hits, h => h is { Name: "Program", StartLine: 2, EndLine: 3 });
        Assert.Equal(["a/Broken.cs", "a/Program.cs"], hits.Select(h => h.Path).Distinct().Order());
        Assert.Contains("Broken", await Names("broken"));
    }

    [Fact]
    public async Task Only_changed_files_are_parsed_again_and_deleted_ones_disappear()
    {
        var a = Write("a/A.cs", "class Alpha { }");
        Write("a/B.cs", "class Beta { }");
        Assert.Equal(["Alpha"], await Names("alpha"));
        Assert.Equal(2, _search.Index.ParsedFiles);
        await Names("beta");
        Assert.Equal(2, _search.Index.ParsedFiles);

        Write("a/A.cs", "class Gammas { }");
        Assert.Equal(["Gammas"], await Names("gammas"));
        Assert.Equal(3, _search.Index.ParsedFiles);
        var gone = await Search("alpha");
        Assert.Empty(gone.Hits);
        Assert.Equal(["alpha"], gone.UnknownTerms);

        File.Delete(a);
        Write("c/C.cs", "class Delta { }");
        Assert.Empty(await Names("gammas"));
        Assert.Equal(["Delta"], await Names("delta"));
        Assert.Equal(4, _search.Index.ParsedFiles);
    }

    [Fact]
    public async Task A_rewrite_with_the_same_size_and_timestamp_is_seen_while_the_file_is_fresh()
    {
        var a = Write("a/A.cs", "class Alpha { }", aged: false);
        var stamp = File.GetLastWriteTimeUtc(a);
        Assert.Equal(["Alpha"], await Names("alpha"));
        File.WriteAllText(a, "class Omega { }");
        File.SetLastWriteTimeUtc(a, stamp);
        Assert.Equal(["Omega"], await Names("omega"));
    }

    [Fact]
    public async Task A_cancelled_refresh_leaves_a_usable_index_and_concurrent_searches_agree()
    {
        for (var i = 0; i < 40; i++) Write($"a/F{i:D2}.cs", $"class Widget{i} {{ void Spin() {{ }} }}");
        await Search("spin");
        for (var i = 0; i < 40; i++) Write($"a/F{i:D2}.cs", $"class Widget{i} {{ void SpinFaster() {{ }} }}");
        using var cts = new CancellationTokenSource();
        _files.Yielding = f => { if (f.EndsWith("F20.cs", StringComparison.Ordinal)) cts.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _search.SearchAsync(new CodeSearchRequest("spin", null, null, 50), cts.Token));
        _files.Yielding = null;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Search("faster", max: 50)));
        Assert.All(results, r => Assert.Equal(40, r.TotalMatches));
        Assert.Equal(80, _search.Index.ParsedFiles);
    }

    [Fact]
    public async Task An_empty_workspace_gives_an_empty_result()
    {
        var r = await Search("anything");
        Assert.Equal((0, 0), (r.Hits.Count, r.FilesInScope));
        Assert.Equal(["anything"], r.UnknownTerms);
    }
}

/// <summary>What a loaded solution adds, and that search never causes or waits for a load.</summary>
public sealed class CodeSearchUsageTests : IDisposable
{
    private readonly SampleSolution _sln = new();
    private readonly RoslynWorkspaceService _ws;
    private readonly RoslynCodeSearch _search;

    public CodeSearchUsageTests()
    {
        var root = new TestRoot(_sln.Root);
        _ws = new RoslynWorkspaceService(root, NullLogger<RoslynWorkspaceService>.Instance);
        _search = new RoslynCodeSearch(new SourceFiles(_sln.Root), root, _ws, NullLogger<RoslynCodeSearch>.Instance) { UsageBudget = TimeSpan.FromSeconds(60) };
    }

    public void Dispose() { _ws.Dispose(); _sln.Dispose(); }

    private sealed class SourceFiles(string dir) : IWorkspaceFiles
    {
        public IEnumerable<string> Enumerate(CancellationToken ct) => Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'));
    }

    private async Task<CodeSearchHit> First(string query, string? kind = null)
    {
        var r = await _search.SearchAsync(new CodeSearchRequest(query, null, kind, 15), default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        return r.Value.Hits[0];
    }

    [Fact]
    public async Task Usages_come_only_from_a_solution_that_is_loaded_and_free()
    {
        Assert.Null((await First("IShape", "interface")).Usage);
        Assert.Equal(0, _ws.LoadCount);

        await using (await _ws.AcquireAsync(WorkspaceScope.WholeSolution, default))
            Assert.Null((await First("IShape", "interface")).Usage); // somebody else holds the lease: no waiting

        var shape = (await First("IShape", "interface")).Usage!;
        Assert.Equal(["Lib/Shapes.cs:8: ShapeBase", "Lib/Shapes.cs:14: Circle"], shape.Implementations.Select(s => $"{s.Path}:{s.Line}: {s.Text}"));
        Assert.Equal(2, shape.ReferenceCount);
        Assert.Contains(new CodeSearchSite("App/Program.cs", 9, "IShape s = new Circle(2);"), shape.References);

        // An edit on disk is taken in before the answer; one that needs a reload means no usages, not a load.
        var program = _sln.Path_("App/Program.cs");
        File.WriteAllText(program, "\n" + File.ReadAllText(program));
        _ws.Invalidate();
        Assert.Contains((await First("IShape", "interface")).Usage!.References, s => s is { Path: "App/Program.cs", Line: 10 });
        File.AppendAllText(_sln.Path_("App/App.csproj"), "\n<!-- changed -->\n");
        _ws.Invalidate();
        Assert.Null((await First("IShape", "interface")).Usage);
        Assert.Equal(1, _ws.LoadCount);
    }

    [Fact]
    public async Task Running_out_of_time_only_loses_the_usages()
    {
        await using (await _ws.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        _search.UsageBudget = TimeSpan.Zero;
        var hit = await First("Circle", "class");
        Assert.Null(hit.Usage);
        Assert.NotNull(hit.Source);
        await using (await _ws.AcquireAsync(WorkspaceScope.WholeSolution, default).WaitAsync(TimeSpan.FromSeconds(30))) { } // the lease was given back
    }
}

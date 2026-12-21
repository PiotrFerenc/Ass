using Ass.Application.Abstractions;
using Ass.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ass.Infrastructure.Persistence.Tests;

/// <summary>The files of the coverage tools under .ass/coverage: run directories, the stored result, and source fingerprints.</summary>
public sealed class CoverageStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ass-cov-" + Guid.NewGuid().ToString("N"));
    private readonly CoverageStore _store;

    public CoverageStoreTests()
    {
        Directory.CreateDirectory(_root);
        _store = new CoverageStore(new PhysicalRoot(_root));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Abs(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private void Write(string relative, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Abs(relative))!);
        File.WriteAllText(Abs(relative), text);
    }

    [Fact]
    public void It_is_registered_with_the_persistence_infrastructure()
    {
        var services = new ServiceCollection();
        services.AddPersistenceInfrastructure();
        Assert.Contains(services, d => d.ServiceType == typeof(ICoverageStore) && d.ImplementationType == typeof(CoverageStore) && d.Lifetime == ServiceLifetime.Singleton);
    }

    [Fact]
    public async Task Nothing_stored_is_null_and_reading_creates_nothing()
    {
        Assert.Null((await _store.LoadAsync(default)).Value);
        Assert.False(Directory.Exists(Abs(".ass")));
    }

    [Fact]
    public async Task The_stored_result_round_trips_is_replaced_whole_and_survives_a_new_store()
    {
        Assert.True((await _store.SaveAsync("first, a much longer text", default)).IsSuccess);
        Assert.True((await _store.SaveAsync("{\"second\":1}", default)).IsSuccess);

        Assert.Equal("{\"second\":1}", (await new CoverageStore(new PhysicalRoot(_root)).LoadAsync(default)).Value);   // what the next session sees
        Assert.Equal("{\"second\":1}", File.ReadAllText(Abs(".ass/coverage/coverage.json")));
        // One result file and the self-ignore; no temp file left behind.
        Assert.Equal([".gitignore", "coverage.json"], Directory.EnumerateFileSystemEntries(Abs(".ass/coverage")).Select(Path.GetFileName).Order());
        Assert.Contains("*", File.ReadAllLines(Abs(".ass/coverage/.gitignore")));
    }

    [Fact]
    public void A_run_directory_is_fresh_lists_only_cobertura_files_and_is_deleted_with_everything_in_it()
    {
        var run = _store.BeginRun().Value;
        Assert.StartsWith(".ass/coverage/run-", run.RelativePath);
        Assert.True(Directory.Exists(Abs(run.RelativePath)));
        Assert.Empty(_store.RawReports(run));
        Assert.NotEqual(run.RelativePath, _store.BeginRun().Value.RelativePath);

        Write(run.RelativePath + "/b-guid/coverage.cobertura.xml", "<coverage/>");
        Write(run.RelativePath + "/a-guid/user_host.cobertura.xml", "<coverage></coverage>");
        Write(run.RelativePath + "/a-guid/coverage.json", "{}");
        Write(run.RelativePath + "/a-guid/results.trx", "<x/>");

        var reports = _store.RawReports(run);
        Assert.Equal(["a-guid/user_host.cobertura.xml", "b-guid/coverage.cobertura.xml"], reports.Select(r => r.Name));
        Assert.Equal([21L, 11L], reports.Select(r => r.Length));
        using (var reader = new StreamReader(reports[1].Open())) Assert.Equal("<coverage/>", reader.ReadToEnd());

        _store.EndRun(run);
        Assert.False(Directory.Exists(Abs(run.RelativePath)));
        _store.EndRun(run);   // again: nothing to do, no exception
        Assert.Empty(_store.RawReports(run));
    }

    [Theory]
    [InlineData(".ass/coverage")]
    [InlineData(".ass/coverage/run-")]
    [InlineData(".ass/coverage/run-../../src")]
    [InlineData(".ass/coverage/run-a/../..")]
    [InlineData("src")]
    [InlineData("/")]
    public void Only_a_run_directory_can_be_ended(string path)
    {
        Write("src/Keep.cs", "class Keep;");
        Write(".ass/coverage/coverage.json", "{}");
        _store.EndRun(new CoverageRunDirectory(path));
        Assert.Empty(_store.RawReports(new CoverageRunDirectory(path)));
        Assert.True(File.Exists(Abs("src/Keep.cs")));
        Assert.True(File.Exists(Abs(".ass/coverage/coverage.json")));
    }

    [Fact]
    public async Task Ending_a_run_keeps_the_stored_result()
    {
        await _store.SaveAsync("kept", default);
        var run = _store.BeginRun().Value;
        _store.EndRun(run);
        Assert.Equal("kept", (await _store.LoadAsync(default)).Value);
    }

    [Fact]
    public void Old_leftover_run_directories_are_swept_by_the_next_run()
    {
        var old = _store.BeginRun().Value;
        var recent = _store.BeginRun().Value;
        Directory.SetLastWriteTimeUtc(Abs(old.RelativePath), DateTime.UtcNow.AddDays(-1));
        _store.BeginRun();
        Assert.False(Directory.Exists(Abs(old.RelativePath)));
        Assert.True(Directory.Exists(Abs(recent.RelativePath)));   // may belong to a run in another session
    }

    [Fact]
    public void A_fingerprint_follows_the_content_not_the_clock()
    {
        Write("src/A.cs", "class A { }");
        var measuredAt = DateTimeOffset.UtcNow.AddMinutes(10);   // well after the write: the modification time can be trusted
        var stamp = _store.Stamp("src/A.cs")!;
        Assert.Equal(11, stamp.Length);
        Assert.Equal(64, stamp.Hash.Length);
        Assert.Equal(SourceState.Unchanged, _store.Check("src/A.cs", stamp, measuredAt));

        // Rewritten with the same text (a checkout, a formatter that changed nothing): another time, still the measured content.
        File.SetLastWriteTimeUtc(Abs("src/A.cs"), DateTime.UtcNow.AddHours(1));
        Assert.Equal(SourceState.Unchanged, _store.Check("src/A.cs", stamp, measuredAt));

        // Same length, other text.
        var time = File.GetLastWriteTimeUtc(Abs("src/A.cs"));
        File.WriteAllText(Abs("src/A.cs"), "class B { }");
        Assert.Equal(SourceState.Changed, _store.Check("src/A.cs", stamp, measuredAt));

        // Same length AND the modification time put back: only caught when the time is not trusted blindly near the measurement.
        var racy = _store.Stamp("src/A.cs")!;
        File.WriteAllText(Abs("src/A.cs"), "class C { }");
        File.SetLastWriteTimeUtc(Abs("src/A.cs"), new DateTime(racy.ModifiedTicks, DateTimeKind.Utc));
        Assert.Equal(SourceState.Changed, _store.Check("src/A.cs", racy, new DateTimeOffset(new DateTime(racy.ModifiedTicks, DateTimeKind.Utc)).AddSeconds(1)));
        _ = time;

        File.WriteAllText(Abs("src/A.cs"), "class A { } // longer");
        Assert.Equal(SourceState.Changed, _store.Check("src/A.cs", stamp, measuredAt));
        File.Delete(Abs("src/A.cs"));
        Assert.Equal(SourceState.Missing, _store.Check("src/A.cs", stamp, measuredAt));
    }

    [Theory]
    [InlineData("src/Missing.cs")]
    [InlineData("../outside.cs")]
    [InlineData("")]
    [InlineData("src")]
    public void What_is_not_a_file_inside_the_workspace_has_no_fingerprint(string path)
    {
        Write("src/A.cs", "x");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_root)!, "outside.cs"), "x");
        try
        {
            Assert.Null(_store.Stamp(path));
            Assert.Equal(SourceState.Missing, _store.Check(path, new SourceStamp(1, 1, "h"), DateTimeOffset.UtcNow));
        }
        finally { File.Delete(Path.Combine(Path.GetDirectoryName(_root)!, "outside.cs")); }
    }

    [Fact]
    public async Task A_coverage_directory_that_links_out_of_the_workspace_is_not_used()
    {
        if (OperatingSystem.IsWindows()) return;   // creating symlinks needs a privilege there
        var outside = _root + "-outside";
        Directory.CreateDirectory(outside);
        try
        {
            Directory.CreateDirectory(Abs(".ass"));
            Directory.CreateSymbolicLink(Abs(".ass/coverage"), outside);
            File.WriteAllText(Path.Combine(outside, "coverage.json"), "planted");

            Assert.Null((await _store.LoadAsync(default)).Value);
            Assert.Equal("coverage.store_unavailable", (await _store.SaveAsync("x", default)).Error!.Code);
            Assert.Equal("coverage.store_unavailable", _store.BeginRun().Error!.Code);
            Assert.Equal("planted", File.ReadAllText(Path.Combine(outside, "coverage.json")));
        }
        finally { Directory.Delete(outside, true); }
    }
}

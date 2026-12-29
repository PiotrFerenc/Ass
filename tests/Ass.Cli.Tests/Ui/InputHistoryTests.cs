using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

public sealed class InputHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ass-history-").FullName;
    private string PathOf(string name = "history.txt") => Path.Combine(_dir, name);

    public void Dispose() => Directory.Delete(_dir, true);

    private static InputHistory Loaded(string path, int max = 500)
    {
        var h = new InputHistory(max);
        h.Load(path);
        return h;
    }

    [Fact]
    public void Entries_round_trip_with_line_breaks_and_literal_backslashes()
    {
        string[] entries = [@"print(""a\nb"")", "a\nb", @"C:\new\\share\", "x\\\ny", "tab\there", "#ass-history-2"];
        var h = new InputHistory();
        foreach (var e in entries) h.Add(e);
        h.Save(PathOf());
        Assert.Equal(entries, Loaded(PathOf()).Items);
    }

    [Fact]
    public void An_old_file_is_read_as_before_and_converted_by_the_first_save()
    {
        File.WriteAllLines(PathOf(), ["one\\ntwo", @"C:\dir"]);
        var h = Loaded(PathOf());
        Assert.Equal(["one\ntwo", @"C:\dir"], h.Items);
        h.Add(@"new\n");
        h.Save(PathOf());
        Assert.Equal(["one\ntwo", @"C:\dir", @"new\n"], Loaded(PathOf()).Items);
    }

    [Fact]
    public void Two_instances_keep_each_others_entries()
    {
        var a = Loaded(PathOf());
        var b = Loaded(PathOf());
        a.Add("a1"); a.Save(PathOf());
        b.Add("b1"); b.Save(PathOf());
        a.Add("a2"); a.Save(PathOf());
        a.Save(PathOf());                                    // nothing new: nothing is written twice
        Assert.Equal(["a1", "b1", "a2"], Loaded(PathOf()).Items);
    }

    [Fact]
    public async Task Instances_saving_at_the_same_time_lose_nothing()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            var h = Loaded(PathOf());
            for (var n = 0; n < 20; n++)
            {
                h.Add($"{i}-{n}");
                try { h.Save(PathOf()); } catch (IOException) { }   // the lock was busy too long: the next call writes both
            }
            for (var tries = 0; tries < 20; tries++) try { h.Save(PathOf()); break; } catch (IOException) { }
        })));
        Assert.Equal(80, Loaded(PathOf()).Items.Distinct().Count());
    }

    [Fact]
    public void An_entry_cut_short_by_a_crash_does_not_swallow_the_next()
    {
        var h = new InputHistory();
        h.Add("one"); h.Save(PathOf());
        File.AppendAllText(PathOf(), "hal");
        h.Add("two"); h.Save(PathOf());
        Assert.Equal(["one", "hal", "two"], Loaded(PathOf()).Items);
    }

    [Fact]
    public void The_file_is_trimmed_and_a_huge_entry_stays_in_memory()
    {
        var h = new InputHistory(10);
        for (var i = 0; i < 300; i++) { h.Add($"e{i}"); h.Save(PathOf()); }
        Assert.InRange(File.ReadAllLines(PathOf()).Length, 10, 111);
        Assert.Equal("e299", Loaded(PathOf(), 10).Items[^1]);

        var huge = new string('x', InputHistory.MaxStoredLength + 1);
        h.Add(huge); h.Save(PathOf());
        Assert.Equal(huge, h.Items[^1]);
        Assert.Equal("e299", Loaded(PathOf(), 10).Items[^1]);
    }

    [Fact]
    public void A_linked_history_file_stays_a_link_and_keeps_its_mode()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(PathOf("real.txt"), "old\n");
        File.SetUnixFileMode(PathOf("real.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.CreateSymbolicLink(PathOf(), PathOf("real.txt"));
        var h = Loaded(PathOf());
        h.Add("new"); h.Save(PathOf());
        Assert.NotNull(new FileInfo(PathOf()).LinkTarget);
        Assert.Equal(["old", "new"], Loaded(PathOf("real.txt")).Items);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PathOf("real.txt")));
    }
}

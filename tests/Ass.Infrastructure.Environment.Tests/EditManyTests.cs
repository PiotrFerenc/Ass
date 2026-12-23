using System.Text;
using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class EditManyTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Edits_several_files_and_applies_edits_of_one_file_in_order()
    {
        using var d = new TestDir();
        d.Write("a.txt", "one\ntwo\n");
        File.WriteAllBytes(d.InRoot("b.txt"), [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("x\r\ny\r\nx\r\n")]);
        FileEdit[] edits = [new("a.txt", "one", "1"), new("b.txt", "x", "z", ReplaceAll: true), new("./a.txt", "1\ntwo", "1\n2")];

        var preview = await d.Fs().PreviewEditManyAsync(edits, Ct);
        Assert.Equal("one\ntwo\n", File.ReadAllText(d.InRoot("a.txt")));
        var r = await d.Fs().EditManyAsync(edits, Ct);

        Assert.Equal(preview.Value, r.Value);
        Assert.Equal([("a.txt", 2, 2), ("b.txt", 2, 2)], r.Value.Select(f => (f.Path, f.Added, f.Removed)));
        Assert.Equal("1\n2\n", File.ReadAllText(d.InRoot("a.txt")));
        Assert.Equal([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("z\r\ny\r\nz\r\n")], File.ReadAllBytes(d.InRoot("b.txt")));   // BOM and line ends kept
    }

    [Fact]
    public async Task Nothing_is_written_when_one_edit_does_not_apply_and_every_problem_is_named()
    {
        using var d = new TestDir();
        d.Write("a.txt", "one one\n");
        d.Write("b.txt", "two\n");
        FileEdit[] edits = [new("b.txt", "two", "2"), new("a.txt", "one", "1"), new("a.txt", "nope", "x"), new("missing.txt", "a", "b"), new("../o.txt", "a", "b"), new(".git/config", "a", "b")];
        var r = await d.Fs().EditManyAsync(edits, Ct);
        Assert.Equal("edit.batch_refused", r.Error?.Code);
        Assert.Equal(r.Error, (await d.Fs().PreviewEditManyAsync(edits, Ct)).Error);
        Assert.StartsWith("Nothing was changed; 5 of 6 edits do not apply:\n  edit 2: [edit.ambiguous]", r.Error!.Message);
        foreach (var part in new[] { "edit 3: [edit.not_found]", "edit 4: [file.not_found]", "edit 5: [path.outside_root]", "edit 6: [path.protected]" }) Assert.Contains(part, r.Error.Message);
        Assert.Equal("two\n", File.ReadAllText(d.InRoot("b.txt")));
    }

    [Fact]
    public async Task A_failed_write_does_not_keep_the_others_and_names_what_failed_and_what_changed()
    {
        if (OperatingSystem.IsWindows() || System.Environment.UserName == "root") return;   // needs directory permissions that are enforced
        using var d = new TestDir();
        d.Write("a.txt", "old");
        d.Write("locked/b.txt", "old");
        d.Write("c.txt", "old");
        File.SetUnixFileMode(d.InRoot("locked"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var r = await d.Fs().EditManyAsync([new("a.txt", "old", "new"), new("locked/b.txt", "old", "new"), new("c.txt", "old", "new")], Ct);
            Assert.Equal("file.write_failed", r.Error?.Code);
            Assert.StartsWith("1 of 3 changes failed:\n  'locked/b.txt': ", r.Error!.Message);
            Assert.EndsWith("\nAlready changed: a.txt, c.txt.", r.Error.Message);
            Assert.Equal("newnew", File.ReadAllText(d.InRoot("a.txt")) + File.ReadAllText(d.InRoot("c.txt")));
        }
        finally { File.SetUnixFileMode(d.InRoot("locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }
}

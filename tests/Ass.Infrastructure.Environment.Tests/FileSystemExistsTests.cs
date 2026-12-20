using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class FileSystemExistsTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Exists_tells_files_directories_and_missing_paths_apart()
    {
        using var d = new TestDir();
        d.Write("src/a.txt", "x");
        var fs = d.Fs();
        Assert.Equal(PathKind.File, (await fs.ExistsAsync("src/a.txt", Ct)).Value);
        Assert.Equal(PathKind.Directory, (await fs.ExistsAsync("src", Ct)).Value);
        Assert.Equal(PathKind.Directory, (await fs.ExistsAsync("src/", Ct)).Value);
        Assert.Equal(PathKind.Missing, (await fs.ExistsAsync("src/nope.txt", Ct)).Value);
        Assert.Equal(PathKind.Missing, (await fs.ExistsAsync("gone/deeper/nope.txt", Ct)).Value);
        Assert.Equal(PathKind.File, (await fs.ExistsAsync(d.InRoot("src/a.txt"), Ct)).Value);
    }

    [Fact]
    public async Task Exists_does_not_read_the_file()
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("b.bin"), [1, 2, 0, 3]);    // ReadAsync rejects this as binary
        Assert.Equal(PathKind.File, (await d.Fs().ExistsAsync("b.bin", Ct)).Value);
    }

    [Fact]
    public async Task Exists_rejects_paths_outside_the_workspace_and_invalid_paths()
    {
        using var d = new TestDir();
        File.WriteAllText(Path.Combine(d.Outside, "x"), "secret");
        Assert.Equal("path.outside_root", (await d.Fs().ExistsAsync("../outside/x", Ct)).Error?.Code);
        Assert.Equal("path.outside_root", (await d.Fs().ExistsAsync(Path.Combine(d.Outside, "x"), Ct)).Error?.Code);
        Assert.Equal("path.invalid", (await d.Fs().ExistsAsync(" ", Ct)).Error?.Code);
    }
}

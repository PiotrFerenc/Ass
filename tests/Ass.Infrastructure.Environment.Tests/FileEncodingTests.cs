using System.Text;
using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

/// <summary>Files that are not UTF-8 are read, searched and edited with their letters, and are written back in their own encoding.</summary>
public class FileEncodingTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Pangram = "Zażółć gęślą jaźń\r\nPCHNĄĆ W TĘ ŁÓDŹ JEŻA LUB OŚM SKRZYŃ FIG\r\n";

    private static Encoding Named(string name) => name switch
    {
        "utf-16" => new UnicodeEncoding(false, true), "utf-16BE" => new UnicodeEncoding(true, true),
        _ => CodePagesEncodingProvider.Instance.GetEncoding(name)!,
    };

    private static byte[] Bytes(string text, string encoding) => [.. Named(encoding).Preamble, .. Named(encoding).GetBytes(text)];

    [Theory]
    [InlineData("windows-1250")]
    [InlineData("iso-8859-2")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public async Task Every_file_tool_reads_the_letters_and_writes_the_same_encoding(string encoding)
    {
        using var d = new TestDir();
        var file = d.InRoot("pl.txt");
        File.WriteAllBytes(file, Bytes(Pangram, encoding));
        var fs = d.Fs();

        var read = (await fs.ReadAsync("pl.txt", null, null, Ct)).Value;
        Assert.Equal((Pangram.Replace("\r\n", "\n").TrimEnd('\n'), encoding), (read.Text, read.Encoding));
        Assert.Equal("Zażółć gęślą jaźń", Assert.Single((await fs.GrepAsync(new GrepOptions("gęślą"), Ct)).Value.Matches).Text);

        Assert.Contains("+Zażółć żółtą jaźń", (await fs.PreviewEditAsync("pl.txt", "gęślą", "żółtą", false, Ct)).Value.UnifiedDiff);
        Assert.True((await fs.EditAsync("pl.txt", "gęślą", "żółtą", false, Ct)).IsSuccess);
        Assert.Equal(Bytes(Pangram.Replace("gęślą", "żółtą"), encoding), File.ReadAllBytes(file));
        Assert.True((await fs.EditManyAsync([new("pl.txt", "żółtą", "gęślą")], Ct)).IsSuccess);
        Assert.Equal(Bytes(Pangram, encoding), File.ReadAllBytes(file));
        Assert.True((await fs.WriteAsync("pl.txt", "Świeża\nłódź\n", Ct)).IsSuccess);
        Assert.Equal(Bytes("Świeża\r\nłódź\r\n", encoding), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task A_character_the_encoding_lacks_is_refused_and_named_and_nothing_is_written()
    {
        using var d = new TestDir();
        var bytes = Bytes("żółw\nkoń\n", "windows-1250");
        File.WriteAllBytes(d.InRoot("pl.txt"), bytes);
        d.Write("other.txt", "one");
        var fs = d.Fs();

        var edit = (await fs.EditAsync("pl.txt", "koń", "a → b", false, Ct)).Error!;
        Assert.Equal("file.not_encodable", edit.Code);
        Assert.StartsWith("'pl.txt' is encoded as windows-1250, which has no '→' (U+2192).", edit.Message);
        Assert.Equal(edit, (await fs.PreviewEditAsync("pl.txt", "koń", "a → b", false, Ct)).Error);   // before the user is asked
        Assert.Contains("'😀' (U+1F600)", (await fs.PreviewWriteAsync("pl.txt", "😀", Ct)).Error?.Message);
        Assert.Equal("file.not_encodable", (await fs.WriteAsync("pl.txt", "😀", Ct)).Error?.Code);

        var many = (await fs.EditManyAsync([new("other.txt", "one", "1"), new("pl.txt", "żółw", "Ω"), new("pl.txt", "koń", "kot")], Ct)).Error!;
        Assert.Contains("1 of 3 edits do not apply:\n  edit 2: [file.not_encodable]", many.Message);
        Assert.Equal(bytes, File.ReadAllBytes(d.InRoot("pl.txt")));
        Assert.Equal("one", File.ReadAllText(d.InRoot("other.txt")));
    }

    [Fact]
    public async Task A_wrongly_guessed_code_page_still_leaves_the_untouched_bytes_alone()
    {
        using var d = new TestDir();
        byte[] all = [.. Enumerable.Range(0x80, 0x80).Select(i => (byte)i)];   // every 8-bit character, whatever it means
        byte[] Around(string word) => [.. all, .. Encoding.ASCII.GetBytes($"\n{word}\n"), .. all];
        File.WriteAllBytes(d.InRoot("any.txt"), Around("old"));
        Assert.True((await d.Fs().EditAsync("any.txt", "old", "new", false, Ct)).IsSuccess);
        Assert.Equal(Around("new"), File.ReadAllBytes(d.InRoot("any.txt")));
    }

    [Theory]
    [InlineData("windows-1250", "5 ± 1 §")]            // a sign that is a letter in the other code page, but does not stand next to one
    [InlineData("windows-1250", "ąąą ĄĄ")]
    [InlineData("iso-8859-2", "dąb i świt")]
    public async Task The_code_pages_are_told_apart(string encoding, string text)
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("a.txt"), Bytes(text, encoding));
        var read = (await d.Fs().ReadAsync("a.txt", null, null, Ct)).Value;
        Assert.Equal((text, encoding), (read.Text, read.Encoding));
    }

    [Fact]
    public async Task Utf8_is_not_mentioned_and_broken_utf16_is_binary()
    {
        using var d = new TestDir();
        d.Write("a.txt", "żółw");
        Assert.Null((await d.Fs().ReadAsync("a.txt", null, null, Ct)).Value.Encoding);
        File.WriteAllBytes(d.InRoot("odd.txt"), [0xFF, 0xFE, (byte)'a']);
        File.WriteAllBytes(d.InRoot("utf32.txt"), [0xFF, 0xFE, 0, 0, (byte)'a', 0, 0, 0]);
        foreach (var f in new[] { "odd.txt", "utf32.txt" }) Assert.Equal("file.binary", (await d.Fs().ReadAsync(f, null, null, Ct)).Error?.Code);
    }

    [Fact]
    public async Task A_project_file_in_another_encoding_is_refused_instead_of_losing_letters()
    {
        using var d = new TestDir();
        var bytes = Bytes("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Company>Żółw</Company></PropertyGroup></Project>", "windows-1250");
        File.WriteAllBytes(d.InRoot("a.csproj"), bytes);
        var r = await new ProjectService(d.Workspace()).PreviewEditAsync([new(["a.csproj"], [new("set_property", "Nullable", "enable")])], Ct);
        Assert.Equal("project.unsupported_encoding", r.Error?.Code);
    }
}

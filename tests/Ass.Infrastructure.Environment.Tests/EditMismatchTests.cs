using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

/// <summary>An edit whose old text is not in the file says why and shows the lines that were probably meant; it never changes the file.</summary>
public class EditMismatchTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<string> Refused(string content, string oldText)
    {
        using var d = new TestDir();
        d.Write("a.cs", content);
        var r = await d.Fs().EditAsync("a.cs", oldText, "replacement", false, Ct);
        Assert.Equal("edit.not_found", r.Error?.Code);
        Assert.Equal(r.Error, (await d.Fs().PreviewEditAsync("a.cs", oldText, "replacement", false, Ct)).Error);
        Assert.Equal(content, File.ReadAllText(d.InRoot("a.cs")));
        Assert.StartsWith("oldText was not found in 'a.cs'", r.Error!.Message);
        return r.Error.Message;
    }

    [Theory]
    [InlineData("class A\n{\n\tint first;\n\tint second;\n}\n", "    int first;\n    int second;", "lines 3-4", "\n3\t\tint first;\n4\t\tint second;")]   // tabs, not spaces
    [InlineData("int first;  \nint second;\n", "int first;\nint second;", "lines 1-2", "\n1\tint first;  \n2\tint second;")]                            // spaces at a line end
    [InlineData("int first;\n    \nint second;\n", "int first;\n\nint second;", "lines 1-3", "\n2\t    \n")]                                            // a blank line with spaces
    [InlineData("int first;\nint second;", "int second;\n", "line 2", "\n2\tint second;")]                                                            // no final line break
    [InlineData("\tvar x = Compute(1);\n", "    var x = Compute(", "line 1", "\n1\t\tvar x = Compute(1);")]                                            // part of a line
    [InlineData("int first;  \r\nint second;\r\n", "int first;\nint second;", "lines 1-2", "\n1\tint first;  \n2\tint second;")]                        // CRLF file
    public async Task A_whitespace_difference_is_named_and_the_real_lines_are_shown(string content, string oldText, string where, string shown)
    {
        var message = await Refused(content, oldText);
        Assert.Contains($"The closest place, {where}, differs only in whitespace", message);
        Assert.Contains(shown, message);
    }

    [Fact]
    public async Task The_shown_lines_can_be_used_for_the_next_attempt()
    {
        using var d = new TestDir();
        d.Write("a.cs", "class A\n{\n\tint first; \n\n\tint second;\n}\n");
        var error = (await d.Fs().EditAsync("a.cs", "int first;\n\nint second;", "int both;", false, Ct)).Error!;
        var copied = string.Join('\n', error.Message.Split('\n').Skip(1).Select(l => l[(l.IndexOf('\t') + 1)..]));
        Assert.True((await d.Fs().EditAsync("a.cs", copied, "\tint both;", false, Ct)).IsSuccess);
        Assert.Equal("class A\n{\n\tint both;\n}\n", File.ReadAllText(d.InRoot("a.cs")));
    }

    [Fact]
    public async Task Line_numbers_copied_from_read_file_are_named() =>
        Assert.Contains("contains the line numbers that read_file shows", await Refused("int first;\nint second;\n", "1\tint first;\n2\tint second;"));

    [Fact]
    public async Task Changed_content_points_at_the_first_different_line()
    {
        var message = await Refused("int first;\nint second = 2;\nint third;\n", "int first;\nint second = 1;\nint third;");
        Assert.Contains("lines 1-3, differs first at line 2.", message);
        Assert.Contains("\n2\tint second = 2;\n", message);
    }

    [Theory]
    [InlineData("int first;\n", "string other;")]
    [InlineData("{\n}\n", "{\n\n}")]   // braces alone do not identify a place
    [InlineData("", "string other;")]
    public async Task Nothing_similar_asks_to_read_the_file_again(string content, string oldText) =>
        Assert.EndsWith("nor anything similar. Read the file again before the next attempt.", await Refused(content, oldText));

    [Fact]
    public async Task A_long_block_is_shown_around_the_difference_and_long_lines_are_cut()
    {
        var file = Enumerable.Range(1, 60).Select(i => $"int value{i};").ToArray();
        var old = string.Join('\n', file);
        file[39] = "int changed; // " + new string('x', 5000);
        var message = await Refused(string.Join('\n', file), old);
        Assert.Contains("differs first at line 40", message);
        Assert.Contains("\n40\tint changed;", message);
        Assert.Contains("[line cut]", message);
        Assert.EndsWith("[only lines 36-43 shown]", message);
        Assert.True(message.Length < 1000);
    }

    [Fact]
    public async Task A_batch_names_text_that_an_earlier_edit_changed()
    {
        using var d = new TestDir();
        d.Write("a.cs", "int first;\n");
        var r = await d.Fs().EditManyAsync([new("a.cs", "int first;", "int one;"), new("a.cs", "int first;", "int two;")], Ct);
        Assert.Equal("edit.batch_refused", r.Error?.Code);
        Assert.Contains("edit 2: [edit.not_found] oldText was not found in 'a.cs': an earlier edit of this call changed that text", r.Error!.Message);
        Assert.Equal("int first;\n", File.ReadAllText(d.InRoot("a.cs")));
    }

    [Fact]
    public async Task A_batch_with_many_refusals_stays_bounded_and_still_names_each()
    {
        using var d = new TestDir();
        d.Write("a.cs", string.Concat(Enumerable.Range(1, 20).Select(i => $"\tint value{i}; // {new string('x', 1000)}\n\tint next{i};\n")));
        var edits = Enumerable.Range(1, 20).Select(i => new FileEdit("a.cs", $"  int value{i};\n  int next{i};", "x")).ToList();
        var message = (await d.Fs().EditManyAsync(edits, Ct)).Error!.Message;
        Assert.Contains("\n2\t\tint next1;", message);
        for (var i = 1; i <= 20; i++) Assert.Contains($"\n  edit {i}: [edit.not_found]", message);
        Assert.True(message.Length < 12_000, message.Length.ToString());
    }
}

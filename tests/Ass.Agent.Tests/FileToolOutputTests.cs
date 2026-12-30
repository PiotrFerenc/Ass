using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Models;

namespace Ass.Agent.Tests;

public class FileToolOutputTests
{
    private const string Header = "a (10 lines total; line numbers are 1-based and not part of the file)\n";

    [Theory]
    [InlineData("", true, 5, "5\t\n[showing lines 5-5 of 10; continue with offset_line=6]")]           // a page of one blank line
    [InlineData("x\n", true, 5, "5\tx\n6\t\n[showing lines 5-6 of 10; continue with offset_line=7]")]  // a page that ends with a blank line
    [InlineData("x\n", false, 9, "9\tx\n10\t")]                                                        // the file ends with a blank line
    [InlineData("", false, 11, "[offset_line=11 is past the end of the file]")]
    public void Read_shows_blank_lines_and_says_when_there_is_nothing(string text, bool truncated, int offset, string expected) =>
        Assert.Equal(Header + expected, ToolOutput.File(new FileContent("a", text, 10, truncated), offset));

    [Fact]
    public void Another_encoding_is_named_and_utf8_is_not()
    {
        var file = new FileContent("a", "x", 1, false, "windows-1250");
        Assert.StartsWith("a (1 lines total; encoding windows-1250; line numbers", ToolOutput.File(file, null));
        Assert.StartsWith("=== a (1 lines total; encoding windows-1250) ===", ToolOutput.Files([new FileRange("a")], [Ass.Domain.Common.Result<FileContent>.Ok(file)]));
        Assert.DoesNotContain("encoding", ToolOutput.File(file with { Encoding = null }, null));
    }

    [Fact]
    public void An_empty_file_is_called_empty() => Assert.EndsWith("\n[the file is empty]", ToolOutput.File(new FileContent("a", "", 0, false), null));

    [Fact]
    public void Glob_says_how_many_files_there_are_when_not_all_fit()
    {
        static GlobMatch[] Files(int n, int width) => Enumerable.Range(0, n).Select(i => new GlobMatch($"f{i}".PadRight(width, 'x'))).ToArray();
        Assert.Equal("No files matched.", ToolOutput.Glob([]));
        Assert.DoesNotContain("shown", ToolOutput.Glob(Files(500, 5)));
        Assert.EndsWith("\n[500 of 1500 files shown; use a narrower pattern to see the others]", ToolOutput.Glob(Files(1500, 5)));
        var wide = ToolOutput.Glob(Files(400, 100));
        Assert.True(wide.Length <= ToolOutput.MaxChars);
        Assert.EndsWith(" of 400 files shown; use a narrower pattern to see the others]", wide);
    }

    [Fact]
    public void Grep_keeps_the_indentation()
    {
        var match = new GrepMatch("a.cs", 3, "\t    int x;  ");
        Assert.Equal("a.cs:3: \t    int x;", ToolOutput.Grep(new GrepResult([match], [new GrepFile("a.cs", 1, ".")], null)));
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("edit_file")]
    public async Task The_approval_of_a_large_change_shows_all_of_it(string tool)
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "a.txt"), "old");
        var text = string.Concat(Enumerable.Range(0, 3000).Select(i => $"line {i}\n")) + "THE END";
        var arguments = new Dictionary<string, object?> { ["path"] = "a.txt", ["content"] = text, ["old_text"] = "old", ["new_text"] = text };
        var diff = await ((IApprovalPreviewProvider)host.Services.GetService(typeof(IApprovalPreviewProvider))!).GetDiffAsync(tool, arguments, default);
        Assert.True(diff!.Length > ToolOutput.MaxChars);
        Assert.Contains("THE END", diff);
        Assert.DoesNotContain("truncated", diff);
    }
}

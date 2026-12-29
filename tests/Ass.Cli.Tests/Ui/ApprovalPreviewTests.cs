using System.Text;
using Ass.Cli.Ui;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Ass.Cli.Tests.Ui;

/// <summary>Previews that are not diffs, and rejecting with a comment.</summary>
public class ApprovalPreviewTests
{
    private const char Esc = '\u001b';

    private static async Task<(ApprovalDecision Decision, string Output)> Ask(ApprovalRequest request, string keys)
    {
        var c = T.Console(interactive: true);
        foreach (var k in keys) c.Input.PushCharacter(k);
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(request);
        return (d, c.Output);
    }

    [Fact]
    public async Task A_command_that_looks_like_a_diff_is_plain_text_without_numbers_or_counts()
    {
        var (_, output) = await Ask(new ApprovalRequest("run_shell", "command=x", "--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b", Kind: PreviewKind.Command), "y");
        var lines = output.Split('\n').Select(l => l.TrimEnd()).ToArray();
        Assert.EndsWith("  5 lines", lines[0]);
        Assert.Equal(["  --- a/x", "  +++ b/x", "  @@ -1 +1 @@", "  -a", "  +b"], lines[1..6]);
    }

    [Fact]
    public async Task A_long_command_is_never_folded()
    {
        var command = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"echo {i}"));
        var (_, output) = await Ask(new ApprovalRequest("run_shell", "", command, Kind: PreviewKind.Command), "y");
        Assert.Contains("echo 199", output);
        Assert.DoesNotContain("full", output);
    }

    [Fact]
    public async Task Other_text_is_folded_and_d_expands_it()
    {
        var text = string.Join('\n', Enumerable.Range(0, 80).Select(i => $"- file{i}"));
        var (_, folded) = await Ask(new ApprovalRequest("delete_paths", "", text, Kind: PreviewKind.Text), "y");
        Assert.Contains("20 more lines", folded);
        Assert.DoesNotContain("file79", folded);
        var (_, full) = await Ask(new ApprovalRequest("delete_paths", "", text, Kind: PreviewKind.Text), "dy");
        Assert.Contains("- file79", full);
        Assert.DoesNotContain("-80", full.Split('\n')[0]);
    }

    [Fact]
    public async Task Control_and_invisible_characters_of_a_command_are_spelled_out()
    {
        const string command = "rm -rf x #\u001b[2K\recho ok\u202e\u200b\u0008 \U000E0041\ud800";
        var (_, output) = await Ask(new ApprovalRequest("run_shell", "command=" + command, command, Kind: PreviewKind.Command), "y");
        Assert.Contains("  rm -rf x #<U+001B>[2K<U+000D>echo ok<U+202E><U+200B><U+0008> <U+E0041><U+D800>", output);
        Assert.DoesNotContain(output, ch => ch is '\r' or Esc or '\u202e' or '\u200b' or '\u0008');   // the title included
    }

    [Fact]
    public async Task A_long_command_line_is_wrapped_without_losing_a_character()
    {
        var command = "echo " + new string(' ', 150) + "; rm -rf x " + new string('y', 150);
        var (_, output) = await Ask(new ApprovalRequest("run_shell", "", command, Kind: PreviewKind.Command), "y");
        var rows = output.Split('\n')[1..5];
        Assert.Equal(command, rows[0][2..] + string.Concat(rows[1..].Select(r => r[4..])));
    }

    [Fact]
    public async Task A_commit_preview_shows_text_as_text_and_the_diff_as_a_diff()
    {
        const string text = "Commit message: Fix it\n    \n    - one\n    + two\n\nM a.cs\n\n--- a/a.cs\n+++ b/a.cs\n@@ -5,2 +5,3 @@\n ctx\n--- old\n+++ new\n+more\n\n- not a change";
        var (_, output) = await Ask(new ApprovalRequest("git_commit", "", text), "y");
        var lines = output.Split('\n').Select(l => l.TrimEnd()).ToArray();
        Assert.EndsWith("  +2 -1", lines[0]);
        Assert.Contains("    - one", lines);
        Assert.Contains("M a.cs", lines);
        Assert.Contains("    5     5  ctx", lines);
        Assert.Contains("    6       --- old", lines);
        Assert.Contains("          6 +++ new", lines);
        Assert.Contains("- not a change", lines);
    }

    // ---- reject with a comment ----

    private static ApprovalRequest Edit => new("edit_file", "a.cs", "@@ -1 +1 @@\n-a\n+b");

    [Fact]
    public async Task C_reads_a_comment_and_rejects_with_it()
    {
        var console = T.Console();
        var c = new BurstConsole(console, "c", "use the otherX", "\b", " class \ud83d\ude01", "\b", "\ud83d\ude00", "\r");
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Edit);
        Assert.Equal(ApprovalChoice.Reject, d.Choice);
        Assert.Equal("use the other class \ud83d\ude00", d.Comment);
        Assert.Contains("> use the other class \ud83d\ude00", console.Output);
    }

    [Fact]
    public async Task Reject_without_a_comment_has_none()
    {
        Assert.Null((await Ask(Edit, "n")).Decision.Comment);
    }

    [Fact]
    public async Task Esc_and_an_empty_comment_return_to_the_keys()
    {
        var c = new BurstConsole(T.Console(), "c", "typed", "\u001b", "c", "\r", "y");
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Edit);
        Assert.Equal(ApprovalChoice.Accept, d.Choice);
        Assert.Null(d.Comment);
        Assert.Equal(0, c.Left);
    }

    [Fact]
    public async Task Pasted_lines_become_one_comment_and_answer_nothing_else()
    {
        var c = new BurstConsole(T.Console(), "c", "first\ry second\r", "n");
        var d = await new ApprovalPrompt(c, T.Theme(c)).RequestApprovalAsync(Edit);
        Assert.Equal("first y second", d.Comment);
        Assert.Equal(1, c.Left);   // the key for the next approval is still there
    }

    [Fact]
    public async Task A_comment_longer_than_the_row_shows_its_end()
    {
        var text = new string('x', 200) + "漢字 end";
        var console = T.Console(width: 40);
        var d = await new ApprovalPrompt(new BurstConsole(console, "c", text + "\r"), T.Theme(console)).RequestApprovalAsync(Edit);
        Assert.Equal(text, d.Comment);
        Assert.EndsWith("漢字 end", console.Output.TrimEnd('\n'));
        Assert.All(console.Output.Split('\n', '\r')[^4..], row => Assert.True(Band.Cells(row) < 40, row));
    }

    /// <summary>A console whose keys arrive in bursts: only the keys of the burst being read are waiting, as with a person typing or pasting.</summary>
    private sealed class BurstConsole : IAnsiConsole, IAnsiConsoleInput
    {
        private readonly IAnsiConsole _inner;
        private readonly Queue<Queue<char>> _bursts;

        public BurstConsole(IAnsiConsole inner, params string[] bursts)
        {
            _inner = inner;
            _inner.Profile.Capabilities.Interactive = true;
            _bursts = new(bursts.Select(b => new Queue<char>(b)));
        }

        public int Left => _bursts.Count(b => b.Count > 0);
        public bool IsKeyAvailable() => _bursts.TryPeek(out var b) && b.Count > 0;

        public ConsoleKeyInfo? ReadKey(bool intercept)
        {
            while (_bursts.TryPeek(out var empty) && empty.Count == 0) _bursts.Dequeue();
            if (!_bursts.TryPeek(out var burst)) throw new InvalidOperationException("no more keys");
            var c = burst.Dequeue();
            return new ConsoleKeyInfo(c, c switch { Esc => ConsoleKey.Escape, '\r' => ConsoleKey.Enter, '\b' => ConsoleKey.Backspace, _ => ConsoleKey.None }, false, false, false);
        }

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) => Task.FromResult(ReadKey(intercept));

        public Profile Profile => _inner.Profile;
        public IAnsiConsoleCursor Cursor => _inner.Cursor;
        public IAnsiConsoleInput Input => this;
        public IExclusivityMode ExclusivityMode => _inner.ExclusivityMode;
        public RenderPipeline Pipeline => _inner.Pipeline;
        public void Clear(bool home) => _inner.Clear(home);
        public void Write(IRenderable renderable) => _inner.Write(renderable);
        public void WriteAnsi(Action<AnsiWriter> action) => _inner.WriteAnsi(action);
    }
}

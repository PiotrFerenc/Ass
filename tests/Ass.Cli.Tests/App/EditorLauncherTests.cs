using Ass.Cli.Adapters;

namespace Ass.Cli.Tests.App;

/// <summary>
/// The launcher reads $VISUAL/$EDITOR of the process, so these tests set them for the duration of one test and put them back.
/// They run one after another (one class), and nothing else in the suite reads the two variables.
/// </summary>
public class EditorLauncherTests
{
    private static async Task<bool> OpenAsync(string? visual, string? editor, string path)
    {
        var (oldVisual, oldEditor) = (Environment.GetEnvironmentVariable("VISUAL"), Environment.GetEnvironmentVariable("EDITOR"));
        try
        {
            Environment.SetEnvironmentVariable("VISUAL", visual);
            Environment.SetEnvironmentVariable("EDITOR", editor);
            return await new EnvironmentEditorLauncher().OpenAsync(path, default);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VISUAL", oldVisual);
            Environment.SetEnvironmentVariable("EDITOR", oldEditor);
        }
    }

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "ass-cli-tests-" + Guid.NewGuid().ToString("N") + ".md");

    private static string Missing => "ass-no-such-editor-" + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "   ")]
    [InlineData("\"\"", null)]   // only an empty quoted word: still no program to start
    public async Task No_configured_editor_means_nothing_is_opened(string? visual, string? editor)
    {
        Assert.False(await OpenAsync(visual, editor, TempFile()));
    }

    [Fact]
    public async Task Editor_that_cannot_be_started_is_reported_as_unavailable()
    {
        Assert.False(await OpenAsync(null, Missing + " --wait", TempFile()));
    }

    [Fact]
    public async Task Editor_runs_with_its_arguments_and_the_file_and_is_waited_for()
    {
        if (OperatingSystem.IsWindows()) return;   // the stand-in editor below is a POSIX shell
        var file = TempFile();
        try
        {
            // $EDITOR may carry arguments and quotes; the file is appended as the last argument ($0 of the script).
            Assert.True(await OpenAsync(null, "sh -c 'printf edited > \"$0\"'", file));
            Assert.Equal("edited", File.ReadAllText(file));   // already written when the call returns: the editor was waited for
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Visual_takes_precedence_over_editor()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = TempFile();
        try
        {
            Assert.True(await OpenAsync("sh -c 'printf visual > \"$0\"'", "sh -c 'printf editor > \"$0\"'", file));
            Assert.Equal("visual", File.ReadAllText(file));
            Assert.False(await OpenAsync(Missing, "sh -c 'printf editor > \"$0\"'", file));   // no fallback to $EDITOR when $VISUAL fails
            Assert.Equal("visual", File.ReadAllText(file));
        }
        finally { File.Delete(file); }
    }
}

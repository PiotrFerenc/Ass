using Ass.Cli.Hosting;
using Ass.Cli.Tests.Ui;
using Spectre.Console;

namespace Ass.Cli.Tests.App;

/// <summary>The part of the entry point that runs before the host is built: arguments, usage and exit codes.</summary>
public class ProgramTests
{
    private static readonly SemaphoreSlim ConsoleSwap = new(1, 1);

    /// <summary>The entry point writes to the process-wide console; it is replaced for the call and put back.</summary>
    private static async Task<(int Exit, string Output)> RunAsync(params string[] args)
    {
        await ConsoleSwap.WaitAsync();
        var original = AnsiConsole.Console;
        var console = T.Console(width: 300);
        try
        {
            AnsiConsole.Console = console;
            return (await CliProgram.RunAsync(args), console.Output);
        }
        finally
        {
            AnsiConsole.Console = original;
            ConsoleSwap.Release();
        }
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Help_prints_usage_and_succeeds(string flag)
    {
        var (exit, output) = await RunAsync(flag);
        Assert.Equal(0, exit);
        Assert.Contains("Usage: ass [path]", output);
        Assert.Contains("default: current directory", output);
    }

    [Theory]
    [InlineData(64, "--version")]         // no such option
    [InlineData(64, "a", "b")]            // more than one path
    [InlineData(64, "-x", "dir")]
    [InlineData(0, "dir", "--help")]      // asking for help is never an error
    public async Task Unsupported_arguments_print_usage_and_fail_unless_help_was_asked_for(int expected, params string[] args)
    {
        var (exit, output) = await RunAsync(args);
        Assert.Contains("Usage: ass [path]", output);
        Assert.Equal(expected, exit);
    }

    [Fact]
    public async Task Path_that_is_not_a_directory_is_reported_with_its_full_path()
    {
        var missing = Path.Combine(Path.GetTempPath(), "ass-cli-tests-missing-" + Guid.NewGuid().ToString("N"));

        var (exit, output) = await RunAsync(missing);

        Assert.Equal(66, exit);
        Assert.Contains($"Directory not found: {missing}", output);
    }

    [Fact]
    public async Task Path_of_a_file_is_not_accepted_as_a_workspace()
    {
        var file = Path.Combine(Path.GetTempPath(), "ass-cli-tests-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "x");
        try
        {
            var (exit, output) = await RunAsync(file);
            Assert.Equal(66, exit);
            Assert.Contains("Directory not found", output);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Detached_lifetime_neither_waits_for_nor_reacts_to_signals()
    {
        var lifetime = new DetachedHostLifetime();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.True(lifetime.WaitForStartAsync(cancelled.Token).IsCompletedSuccessfully);
        Assert.True(lifetime.StopAsync(cancelled.Token).IsCompletedSuccessfully);
    }

    // ---- AppPaths ----

    [Fact]
    public void Data_directory_follows_the_platform_override_from_the_environment()
    {
        var custom = Path.Combine(Path.GetTempPath(), "custom-data");
        var paths = AppPaths.Resolve(".", k => k is "XDG_DATA_HOME" or "LOCALAPPDATA" ? custom : null);

        Assert.Equal(Path.GetFullPath("."), paths.WorkspaceRoot);
        if (!OperatingSystem.IsMacOS()) Assert.Equal(Path.Combine(custom, "ass"), paths.UserDataDirectory);   // macOS has no override
        Assert.Equal(Path.Combine(paths.UserDataDirectory, "logs"), paths.LogDirectory);
        Assert.Equal(Path.Combine(paths.UserDataDirectory, "history.txt"), paths.HistoryFile);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Data_directory_falls_back_to_the_user_profile_when_the_override_is_missing_or_blank(string? value)
    {
        var paths = AppPaths.Resolve(Path.GetTempPath(), _ => value);

        Assert.Equal("ass", Path.GetFileName(paths.UserDataDirectory));
        Assert.True(Path.IsPathRooted(paths.UserDataDirectory) || Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Length == 0);
        if (OperatingSystem.IsLinux())
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "ass"), paths.UserDataDirectory);
    }

    [Fact]
    public void Settings_file_sits_beside_the_program_unless_a_program_directory_is_given()
    {
        var data = Path.Combine(Path.GetTempPath(), "d");
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), new AppPaths("w", data).AppSettingsFile);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), new AppPaths("w", data, " ").AppSettingsFile);
        Assert.Equal(Path.Combine("prog", "appsettings.json"), new AppPaths("w", data, "prog").AppSettingsFile);
    }
}

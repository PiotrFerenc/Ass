using Ass.Application.Models;
using Ass.Cli.Hosting;
using Ass.Cli.Startup;
using Ass.Cli.Tests.Ui;
using Ass.Domain.Common;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.App;

public class StartupTests
{
    private static readonly AssSettings Ready = new() { Model = "m", ApiKey = "sk-test-secret-123456" };

    private static (StartupCoordinator sut, TestConsole console, FakeGit git, FakeSettings settings, FakeWorkspace ws, SecretRegistry secrets) Make(AssSettings s, bool interactive)
    {
        var console = T.Console(interactive);
        var git = new FakeGit();
        var settings = new FakeSettings(s);
        var ws = new FakeWorkspace();
        var secrets = new SecretRegistry();
        var providers = new[] { new FakeProvider("openai") };
        var paths = new AppPaths("/work/proj", "/data/ass", "/opt/ass");
        return (new StartupCoordinator(console, T.Theme(console), settings, git, ws, providers, paths, secrets), console, git, settings, ws, secrets);
    }

    [Fact]
    public async Task First_run_shows_guidance_and_fails()
    {
        var (sut, console, git, _, ws, _) = Make(new AssSettings(), interactive: true);
        var r = await sut.RunAsync(default);
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("/opt/ass/appsettings.json", console.Output);
        Assert.DoesNotContain("appsettings.user", console.Output);
        Assert.DoesNotContain("override file", console.Output);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(console.Output, "/opt/ass/appsettings.json"));
        Assert.Contains("OPENAI_API_KEY", console.Output);
        Assert.Contains("ASS_Ass__Headers__", console.Output);
        Assert.DoesNotContain("anthropic", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ASS_Ass__Model", console.Output);
        Assert.DoesNotContain(".ass/settings.json", console.Output);
        Assert.Equal(0, ws.Prefetches);
        Assert.Equal(0, git.InitCalls);
    }

    [Theory]
    [InlineData(null, null, null, "model")]
    [InlineData("openai", null, "k", "model")]
    [InlineData("nope", "m", "k", "known provider")]
    [InlineData("anthropic", "m", "k", "known provider")]
    public async Task Missing_pieces_are_reported(string? provider, string? model, string? key, string expected)
    {
        var (sut, console, _, _, _, _) = Make(new AssSettings { Provider = provider, Model = model, ApiKey = key }, false);
        var r = await sut.RunAsync(default);
        Assert.Equal(2, r.ExitCode);
        Assert.Contains(expected, console.Output);
    }

    [Fact]
    public async Task Only_model_is_required_provider_endpoint_and_key_are_optional()
    {
        var (sut, _, git, _, _, _) = Make(new AssSettings { Model = "m" }, false);
        git.IsRepo = true;
        Assert.Equal(0, (await sut.RunAsync(default)).ExitCode);
    }

    [Fact]
    public async Task Header_values_are_registered_as_secrets()
    {
        var (sut, _, git, _, _, secrets) = Make(new AssSettings { Model = "m", Headers = { ["X-Tenant"] = "tenant-secret-42" } }, false);
        git.IsRepo = true;
        await sut.RunAsync(default);
        Assert.Equal("a ***", secrets.Scrub("a tenant-secret-42"));
    }

    [Fact]
    public async Task Existing_repo_prefetches_and_registers_secret()
    {
        var (sut, console, git, _, ws, secrets) = Make(Ready, true);
        git.IsRepo = true;
        var r = await sut.RunAsync(default);
        Assert.True(r.ShouldRun);
        Assert.True(r.CheckpointsAvailable);
        Assert.Equal(1, ws.Prefetches);
        Assert.Equal("***", secrets.Scrub("sk-test-secret-123456"));
        Assert.DoesNotContain("git repository", console.Output);
    }

    [Fact]
    public async Task Git_init_yes_creates_repo_and_lists_excluded_secrets()
    {
        var (sut, console, git, settings, _, _) = Make(Ready, true);
        git.InitResult = Result<GitInitResult>.Ok(new GitInitResult(false, "abcdef1234567", [".env", "secrets.json"]));
        console.Input.PushTextWithEnter("y");
        var r = await sut.RunAsync(default);
        Assert.Equal(1, git.InitCalls);
        Assert.True(r.CheckpointsAvailable);
        Assert.Empty(settings.Saved);
        Assert.Contains(".env", console.Output);
        Assert.Contains("secrets.json", console.Output);
        Assert.Contains("NOT", console.Output);
        Assert.Contains("/undo", console.Output);
    }

    [Fact]
    public async Task Git_init_no_persists_flag_and_warns()
    {
        var (sut, console, git, settings, ws, _) = Make(Ready, true);
        console.Input.PushTextWithEnter("n");
        var r = await sut.RunAsync(default);
        Assert.Equal(0, git.InitCalls);
        Assert.False(r.CheckpointsAvailable);
        Assert.Equal(["/work/proj"], settings.DeclinedRoots);
        Assert.Empty(settings.Saved);
        Assert.Contains("/undo will not work", console.Output);
        Assert.Equal(1, ws.Prefetches);
    }

    [Fact]
    public async Task Declined_before_does_not_ask_again()
    {
        var (sut, console, git, settings, _, _) = Make(Ready with { OfferGitInit = false }, true);
        var r = await sut.RunAsync(default);
        Assert.Equal(0, git.InitCalls);
        Assert.Empty(settings.Saved);
        Assert.DoesNotContain("Create a git repository", console.Output);
        Assert.Contains("/undo will not work", console.Output);
        Assert.False(r.CheckpointsAvailable);
    }

    [Fact]
    public async Task Non_interactive_neither_inits_nor_persists()
    {
        var (sut, console, git, settings, _, _) = Make(Ready, false);
        await sut.RunAsync(default);
        Assert.Equal(0, git.InitCalls);
        Assert.Empty(settings.Saved);
        Assert.Empty(settings.DeclinedRoots);
        Assert.Contains("/undo will not work", console.Output);
    }

    [Fact]
    public async Task Init_failure_warns_without_checkpoints()
    {
        var (sut, console, git, _, _, _) = Make(Ready, true);
        git.InitResult = Result<GitInitResult>.Fail("git.failed", "boom");
        console.Input.PushTextWithEnter("y");
        var r = await sut.RunAsync(default);
        Assert.False(r.CheckpointsAvailable);
        Assert.Contains("boom", console.Output);
    }
}

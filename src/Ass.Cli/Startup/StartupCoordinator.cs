using Ass.Agent.Providers;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Cli.Hosting;
using Ass.Cli.Ui;
using Ass.Infrastructure.Roslyn.Workspace;
using Spectre.Console;

namespace Ass.Cli.Startup;

public sealed record StartupResult(int ExitCode, AssSettings? Settings, bool CheckpointsAvailable)
{
    public bool ShouldRun => ExitCode == 0;
}

/// <summary>Startup flow (CFG, SEC-4, AR-3d): validates configuration, handles git, prefetches the workspace.</summary>
public sealed class StartupCoordinator(
    IAnsiConsole console,
    Theme theme,
    ISettingsProvider settings,
    IGitService git,
    IWorkspaceService workspace,
    IEnumerable<IChatClientProvider> providers,
    AppPaths paths,
    SecretRegistry secrets)
{
    public async Task<StartupResult> RunAsync(CancellationToken ct)
    {
        var s = await settings.LoadAsync(ct).ConfigureAwait(false);
        secrets.Register(s.ApiKey);
        foreach (var value in s.Headers.Values) secrets.Register(value); // header values are secrets (SEC-5)

        var problems = FirstRunGuidance.Check(s, providers);
        if (problems.Count > 0)
        {
            FirstRunGuidance.Render(console, theme, paths, problems, providers);
            return new StartupResult(2, s, false);
        }

        // Start loading the solution before the git check, which may wait for the user's answer about "git init".
        workspace.Prefetch(WorkspaceScope.WholeSolution);
        var checkpoints = await EnsureGitAsync(s, ct).ConfigureAwait(false);
        return new StartupResult(0, s, checkpoints);
    }

    /// <summary>Returns true when checkpoints (/undo) are available.</summary>
    private async Task<bool> EnsureGitAsync(AssSettings s, CancellationToken ct)
    {
        if (await git.IsRepositoryAsync(ct).ConfigureAwait(false)) return true;

        if (!s.OfferGitInit)
        {
            NoUndoWarning();
            return false;
        }

        if (!console.Profile.Capabilities.Interactive)
        {
            // Cannot ask: do not init anything and do not remember a decision the user never made.
            NoUndoWarning();
            return false;
        }

        var create = await console.ConfirmAsync("Create a git repository for checkpoints/undo?", defaultValue: true, ct).ConfigureAwait(false);
        if (!create)
        {
            await settings.RememberGitInitDeclinedAsync(paths.WorkspaceRoot, ct).ConfigureAwait(false);
            NoUndoWarning();
            return false;
        }

        var init = await git.InitAsync(ct).ConfigureAwait(false);
        if (init.IsFailure)
        {
            Write($"{theme.Cross} git init failed: {init.Error!.Message}", theme.Error);
            NoUndoWarning();
            return false;
        }

        Write($"{theme.Check} Git repository created" + (init.Value.BaselineCommit is { } c ? $" (baseline commit {Short(c)})." : "."), theme.Success);
        if (init.Value.ExcludedSecretFiles.Count > 0)
        {
            Write($"{theme.Bullet} These files look like secrets and were NOT added to the baseline commit:", theme.Warning);
            foreach (var f in init.Value.ExcludedSecretFiles) Write($"    - {f}", theme.Plain);
            Write("  /undo does NOT cover these files: changes to them cannot be restored.", theme.Warning);
        }
        return true;
    }

    private void NoUndoWarning() =>
        Write($"{theme.Bullet} No git repository: checkpoints are disabled and /undo will not work.", theme.Warning);

    private void Write(string text, Style style)
    {
        console.Write(new Text(text, style));
        console.WriteLine();
    }

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;
}

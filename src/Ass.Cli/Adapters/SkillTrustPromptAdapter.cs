using Ass.Agent.Skills;
using Ass.Cli.Ui;
using Spectre.Console;

namespace Ass.Cli.Adapters;

/// <summary>Asks whether skills from the project directory may be loaded (FR-H2b). Non-interactive consoles decline.</summary>
public sealed class SkillTrustPromptAdapter(IAnsiConsole console, Theme theme, ConsoleGate gate) : ISkillTrustPrompt
{
    public async ValueTask<bool> ConfirmAsync(SkillTrustRequest request, CancellationToken ct)
    {
        using var _ = await gate.EnterPromptAsync(ct).ConfigureAwait(false);
        console.Write(new Text($"{theme.Bullet} This project contains agent skills ({request.Directory}):", theme.Warning));
        console.WriteLine();
        foreach (var name in request.SkillNames)
        {
            console.Write(new Text($"    - {name}", theme.Plain));
            console.WriteLine();
        }
        console.Write(new Text("  Skills from a repository are untrusted input and can steer the agent.", theme.Dim));
        console.WriteLine();
        if (!console.Profile.Capabilities.Interactive)
        {
            console.Write(new Text("  Non-interactive console: project skills not loaded.", theme.Dim));
            console.WriteLine();
            return false;
        }
        return await console.ConfirmAsync("Trust and load these skills?", defaultValue: false, ct).ConfigureAwait(false);
    }
}

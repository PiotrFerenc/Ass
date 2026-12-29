using Spectre.Console;

namespace Ass.Cli.Adapters;

/// <summary>
/// Calls the user back to the terminal: the bell, which every terminal turns into whatever the user configured, and a desktop
/// notification (OSC 9) in terminals known to have it; others could print the sequence or, like ConEmu, take it for something else.
/// The texts are fixed: a notification may show up on a locked or shared screen, so nothing of the conversation goes into it.
/// </summary>
public sealed class TerminalNotifier(TextWriter output, bool interactive, Func<string, string?> env)
{
    /// <summary>A turn that ran at least this long without the user doing anything is worth a notification: they are likely looking elsewhere.</summary>
    public static readonly TimeSpan LongTurn = TimeSpan.FromSeconds(10);

    private readonly bool _desktop = SupportsOsc9(env);

    public static TerminalNotifier Create(IAnsiConsole console) =>
        new(Console.Out, !Console.IsOutputRedirected && console.Profile.Capabilities is { Ansi: true, Interactive: true }, Environment.GetEnvironmentVariable);

    /// <summary>Ass:Notifications.</summary>
    public bool Enabled { get; set; } = true;

    public void ApprovalNeeded() => Notify("Ass is waiting for your approval");
    public void TurnEnded() => Notify("Ass has finished the turn");

    private void Notify(string text)
    {
        if (!interactive || !Enabled) return;
        output.Write(_desktop ? $"\a\u001b]9;{text}\u001b\\" : "\a");
        output.Flush();
    }

    /// <summary>iTerm2, WezTerm, Ghostty and kitty. Not inside tmux or screen, which swallow the sequence but pass the variables of the outer terminal on.</summary>
    private static bool SupportsOsc9(Func<string, string?> env)
    {
        bool Has(string name) => !string.IsNullOrEmpty(env(name));
        if (Has("TMUX") || Has("STY")) return false;
        return env("TERM_PROGRAM") is "iTerm.app" or "WezTerm" or "ghostty" || Has("KITTY_WINDOW_ID");
    }
}

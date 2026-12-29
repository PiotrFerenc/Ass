using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.Ui;

internal static class T
{
    public static TestConsole Console(bool interactive = false, int width = 100)
    {
        var c = new TestConsole();
        c.Profile.Width = width;
        if (interactive) c.Interactive();
        return c;
    }

    public static Ass.Cli.Ui.Theme Theme(IAnsiConsole c) => new(useColor: false, unicode: false);
}

/// <summary>A session with settable state for tests of what is shown about it.</summary>
internal sealed class SessionFake : ISessionControl
{
    public AgentMode Mode { get; set; } = AgentMode.Plan;
    public string Model { get; set; } = "m";
    public IReadOnlyList<TodoItem> Todos { get; set; } = [];
    public Task SetModeAsync(AgentMode mode, CancellationToken ct) { Mode = mode; return Task.CompletedTask; }
    public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
    public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult("");
    public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(true);
}

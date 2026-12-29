using Spectre.Console;
using Spectre.Console.Rendering;

namespace Ass.Cli.Ui;

/// <summary>
/// The console with its key input taken from an <see cref="IKeySource"/>. Prompts, the line editor and <c>TypeAhead</c> then share one
/// reader: a read that one of them gave up is answered to the next, instead of two reads competing for the same key.
/// </summary>
public sealed class KeySourceConsole(IAnsiConsole inner, IKeySource keys) : IAnsiConsole
{
    public Profile Profile => inner.Profile;
    public IAnsiConsoleCursor Cursor => inner.Cursor;
    public IAnsiConsoleInput Input { get; } = new KeyInput(keys);
    public IExclusivityMode ExclusivityMode => inner.ExclusivityMode;
    public RenderPipeline Pipeline => inner.Pipeline;
    public void Clear(bool home) => inner.Clear(home);
    public void Write(IRenderable renderable) => inner.Write(renderable);
    public void WriteAnsi(Action<AnsiWriter> action) => inner.WriteAnsi(action);

    private sealed class KeyInput(IKeySource keys) : IAnsiConsoleInput
    {
        public bool IsKeyAvailable() => keys.KeyAvailable;
        public ConsoleKeyInfo? ReadKey(bool intercept) => keys.ReadKey();

        /// <summary>Null when cancelled, like Spectre's own input: the prompts take that for "no".</summary>
        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) => Task.Run<ConsoleKeyInfo?>(() =>
        {
            try { return keys.ReadKey(cancellationToken); }
            catch (OperationCanceledException) { return null; }
        }, CancellationToken.None);
    }
}

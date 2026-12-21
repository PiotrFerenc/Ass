using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;

namespace Ass.Cli.Adapters;

/// <summary>Source of user input lines. Returns null on EOF.</summary>
public interface ILineReader
{
    Task<string?> ReadAsync(string prompt, CancellationToken ct);
    void SaveHistory();
    /// <summary>Callback for Shift+Tab (plan/execute toggle). Readers without key-level input ignore it.</summary>
    Action? OnToggleMode { get => null; set { } }
}

/// <summary>
/// <see cref="LineEditor"/> on the real console with persistent history. The blocking read runs on a worker thread so that a
/// double Ctrl+C can still end the application while the editor waits for keys. A cancelled read never leaves a second reader
/// behind: the editor stops, and the one console read that cannot be interrupted is handed to the next <see cref="ReadAsync"/>.
/// The same key source tells the editor whether more keys are waiting, so a paste is drawn once instead of once per character.
/// </summary>
public sealed class ConsoleLineReader : ILineReader
{
    private readonly LineEditor? _editor;
    private readonly InputHistory _history = new();
    private readonly string? _historyFile;
    private readonly TextWriter _out;
    private readonly Func<string?> _readLine;
    private Task<string?>? _pendingLine;   // redirected input: a ReadLine left behind by a cancelled read

    public ConsoleLineReader(string? historyFile, SlashCommandRegistry? registry = null)
        : this(historyFile, registry, Console.IsInputRedirected ? null : new HandoffKeySource(), Console.Out, () => Console.In.ReadLine(), ConsoleWidth)
    {
    }

    /// <param name="keys">Key source for the line editor; null reads whole lines with <paramref name="readLine"/> (redirected input).</param>
    internal ConsoleLineReader(string? historyFile, SlashCommandRegistry? registry, IKeySource? keys, TextWriter output, Func<string?> readLine, Func<int>? width = null)
    {
        _historyFile = historyFile;
        _out = output;
        _readLine = readLine;
        try { if (historyFile is not null) _history.Load(historyFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (keys is not null) _editor = new LineEditor(keys, output, _history, width) { Completer = registry is null ? null : registry.Complete };
    }

    private static int ConsoleWidth()
    {
        try { return Console.IsOutputRedirected ? 0 : Console.WindowWidth; }
        catch (IOException) { return 0; }
    }

    public Action? OnToggleMode
    {
        get => _editor?.OnToggleMode;
        set { if (_editor is not null) _editor.OnToggleMode = value; }
    }

    public async Task<string?> ReadAsync(string prompt, CancellationToken ct)
    {
        if (_editor is { } editor)
        {
            // The editor gives up as soon as the token is cancelled, so this task always ends before the next read starts.
            return await Task.Run(() =>
            {
                try { return editor.ReadLine(prompt, ct); }
                catch (OperationCanceledException) { return null; }
            }, CancellationToken.None).ConfigureAwait(false);
        }

        _out.Write(prompt);
        _out.Flush();
        // A blocked ReadLine cannot be interrupted either: after a cancellation it is kept and its line goes to the next read.
        var read = _pendingLine ??= Task.Run(_readLine, CancellationToken.None);
        var cancelled = new TaskCompletionSource();
        using var reg = ct.Register(() => cancelled.TrySetResult());
        if (await Task.WhenAny(read, cancelled.Task).ConfigureAwait(false) != read) return null;
        _pendingLine = null;
        var line = await read.ConfigureAwait(false);
        if (line is not null) _history.Add(line);
        return line;
    }
    public void SaveHistory()
    {
        if (_historyFile is null) return;
        try { _history.Save(_historyFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

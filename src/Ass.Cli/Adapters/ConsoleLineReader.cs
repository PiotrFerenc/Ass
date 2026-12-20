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
/// <see cref="LineEditor"/> on the real console with persistent history. The blocking key read runs on a worker thread so
/// that a double Ctrl+C can still end the application while the editor waits for keys.
/// </summary>
public sealed class ConsoleLineReader : ILineReader
{
    private readonly LineEditor? _editor;
    private readonly InputHistory _history = new();
    private readonly string? _historyFile;

    public ConsoleLineReader(string? historyFile, SlashCommandRegistry? registry = null)
    {
        _historyFile = historyFile;
        try { if (historyFile is not null) _history.Load(historyFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (!Console.IsInputRedirected) _editor = new LineEditor(new ConsoleKeySource(), Console.Out, _history) { Completer = registry is null ? null : registry.Complete };
    }

    public Action? OnToggleMode
    {
        get => _editor?.OnToggleMode;
        set { if (_editor is not null) _editor.OnToggleMode = value; }
    }

    public async Task<string?> ReadAsync(string prompt, CancellationToken ct)
    {
        var read = Task.Run(() =>
        {
            if (_editor is not null) return _editor.ReadLine(prompt);
            Console.Out.Write(prompt);
            Console.Out.Flush();
            var line = Console.In.ReadLine();
            if (line is not null) _history.Add(line);
            return line;
        }, CancellationToken.None);
        var cancelled = new TaskCompletionSource();
        using var reg = ct.Register(() => cancelled.TrySetResult());
        if (await Task.WhenAny(read, cancelled.Task).ConfigureAwait(false) == read) return await read.ConfigureAwait(false);
        return null;
    }

    public void SaveHistory()
    {
        if (_historyFile is null) return;
        try { _history.Save(_historyFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

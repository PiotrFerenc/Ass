using System.Runtime.InteropServices;
using Ass.Application.Abstractions;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;

namespace Ass.Cli.Adapters;

/// <summary>Source of user input lines. Returns null on EOF.</summary>
public interface ILineReader
{
    Task<string?> ReadAsync(string prompt, CancellationToken ct);
    void SaveHistory();
    /// <summary>Text the next read starts with, as if it had been typed; used once. Readers without key-level input ignore it.</summary>
    string? InitialText { get => null; set { } }
    /// <summary>Adds an entry that did not come from a read to the history.</summary>
    void Remember(string entry) { }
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
    private readonly PathCompletion? _paths;
    private readonly string? _historyFile;
    private readonly TextWriter _out;
    private readonly Func<string?> _readLine;
    private readonly PosixSignalRegistration[] _signals = [];   // kept, or the handlers would be collected
    private Task<string?>? _pendingLine;   // redirected input: a ReadLine left behind by a cancelled read

    /// <param name="files">Offered for "@path" completion; null switches it off.</param>
    /// <param name="keys">The key source shared with the prompts; null creates one.</param>
    /// <param name="ansi">The terminal understands ANSI sequences, so it can be asked to mark pasted text.</param>
    public ConsoleLineReader(string? historyFile, SlashCommandRegistry? registry = null, IWorkspaceFiles? files = null, bool ansi = false, IKeySource? keys = null)
        : this(historyFile, registry, Console.IsInputRedirected ? null : keys ?? new HandoffKeySource(), Console.Out, () => Console.In.ReadLine(),
            () => ConsoleSize(() => Console.WindowWidth), () => ConsoleSize(() => Console.WindowHeight),
            files is null ? null : new PathCompletion(files.Enumerate), ansi && !Console.IsOutputRedirected)
    {
        // Ctrl+C ends a read by cancellation; this is for a process that ends while one is waiting. A signal does not raise ProcessExit;
        // the handlers leave it to its default action.
        if (_editor is not { BracketedPaste: true } editor) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => editor.EndPasteMode();
        _signals = [.. new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP }.Select(s => PosixSignalRegistration.Create(s, _ => editor.EndPasteMode()))];
    }

    /// <param name="keys">Key source for the line editor; null reads whole lines with <paramref name="readLine"/> (redirected input).</param>
    internal ConsoleLineReader(string? historyFile, SlashCommandRegistry? registry, IKeySource? keys, TextWriter output, Func<string?> readLine, Func<int>? width = null,
        Func<int>? height = null, PathCompletion? paths = null, bool bracketedPaste = false)
    {
        _historyFile = historyFile;
        _out = output;
        _readLine = readLine;
        try { if (historyFile is not null) _history.Load(historyFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (keys is null) return;
        _paths = paths;
        _editor = new LineEditor(keys, output, _history, width, height)
        {
            Completer = registry is null ? null : registry.Complete,
            PathCompleter = paths is null ? null : paths.Complete,
            BracketedPaste = bracketedPaste,
        };
    }

    private static int ConsoleSize(Func<int> size)
    {
        try { return Console.IsOutputRedirected ? 0 : size(); }
        catch (IOException) { return 0; }
    }

    public Action? OnToggleMode
    {
        get => _editor?.OnToggleMode;
        set { if (_editor is not null) _editor.OnToggleMode = value; }
    }

    public string? InitialText
    {
        get => _editor?.InitialText;
        set { if (_editor is not null) _editor.InitialText = value; }
    }

    public void Remember(string entry)
    {
        _history.Add(entry);
        SaveHistory();
    }

    public async Task<string?> ReadAsync(string prompt, CancellationToken ct)
    {
        if (_editor is { } editor)
        {
            _ = _paths?.Refresh();   // so that the list is there by the time "@" is typed
            // The editor gives up as soon as the token is cancelled, so this task always ends before the next read starts.
            var entry = await Task.Run(() =>
            {
                try { return editor.ReadLine(prompt, ct); }
                catch (OperationCanceledException) { return null; }
            }, CancellationToken.None).ConfigureAwait(false);
            SaveHistory();
            return entry;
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
        SaveHistory();
        return line;
    }

    /// <summary>Writes the entries not saved yet; called after every entry, so that a crash loses none.</summary>
    public void SaveHistory()
    {
        if (_historyFile is null) return;
        try { _history.Save(_historyFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

using System.Diagnostics;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// Commands that keep running between tool calls (a web API under test, a watcher). They end with <see cref="StopAsync"/> or, all of them,
/// when Ass exits normally. Only their newest output is kept.
/// </summary>
internal sealed class BackgroundShell(IWorkspaceRoot root) : IBackgroundShell, IDisposable
{
    internal const int MaxRunning = 5;
    internal const int MaxFinished = 20;
    internal const int MaxBufferChars = 256 * 1024;
    private static readonly TimeSpan TerminateGrace = TimeSpan.FromSeconds(2);

    private readonly object _lock = new();
    private readonly List<Entry> _entries = [];
    private int _number;
    private bool _disposed;

    public Result<BackgroundProcess> Start(string command, string? workingDirectory)
    {
        var cwd = root.RootPath;
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var resolved = root.Resolve(workingDirectory);
            if (resolved.IsFailure) return Result<BackgroundProcess>.Fail(resolved.Error!);
            if (!Directory.Exists(resolved.Value)) return Result<BackgroundProcess>.Fail("shell.invalid_cwd", $"Working directory '{workingDirectory}' does not exist.");
            cwd = resolved.Value;
        }
        lock (_lock)
        {
            if (_disposed) return Result<BackgroundProcess>.Fail("process.closed", "Ass is shutting down.");
            if (_entries.Count(e => e.Running) >= MaxRunning)
                return Result<BackgroundProcess>.Fail("process.too_many", $"{MaxRunning} background processes are already running; stop one first.");
            var process = new Process { StartInfo = ShellProcess.StartInfo(command, cwd) };
            try { process.Start(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                process.Dispose();
                return Result<BackgroundProcess>.Fail("shell.start_failed", ex.Message);
            }
            try { process.StandardInput.Close(); } catch (IOException) { }
            var entry = new Entry($"p{++_number}", command, process);
            _entries.Add(entry);
            foreach (var old in _entries.Where(e => !e.Running).SkipLast(MaxFinished).ToList()) { _entries.Remove(old); old.Dispose(); }
            return entry.Describe();
        }
    }

    public IReadOnlyList<BackgroundProcess> List() { lock (_lock) return _entries.Select(e => e.Describe()).ToList(); }

    public async Task<Result<BackgroundOutput>> ReadAsync(string id, TimeSpan wait, string? until, CancellationToken ct)
    {
        if (Find(id) is not { } entry) return Unknown(id);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var changed = entry.Changed;   // taken before looking, so output that arrives in between is not missed
            var done = !entry.Running || (string.IsNullOrEmpty(until) ? entry.HasNew : entry.NewContains(until));
            var left = wait - clock.Elapsed;
            if (done || left <= TimeSpan.Zero) return entry.Take(until);
            try { await changed.WaitAsync(left, ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    public async Task<Result<BackgroundOutput>> StopAsync(string id, CancellationToken ct)
    {
        if (Find(id) is not { } entry) return Unknown(id);
        await entry.StopAsync(TerminateGrace).ConfigureAwait(false);
        return entry.Take(null);
    }

    private Entry? Find(string id) { lock (_lock) return _entries.Find(e => string.Equals(e.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase)); }

    private Result<BackgroundOutput> Unknown(string id)
    {
        var known = List();
        return Result<BackgroundOutput>.Fail("process.not_found", $"No background process '{id}'. " +
            (known.Count == 0 ? "None was started." : "Known: " + string.Join(", ", known.Select(p => p.Id)) + "."));
    }

    public void Dispose()
    {
        List<Entry> entries;
        lock (_lock) { _disposed = true; entries = [.. _entries]; _entries.Clear(); }
        Task.WhenAll(entries.Select(e => e.StopAsync(TerminateGrace))).GetAwaiter().GetResult();
        foreach (var e in entries) e.Dispose();
    }

    private sealed class Entry : IDisposable
    {
        private readonly object _gate = new();
        private readonly Process _process;
        private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
        private readonly StringBuilder _new = new();   // output nobody has read yet
        private readonly Task _finished;
        private long _skipped;
        private int? _exitCode;
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Entry(string id, string command, Process process)
        {
            Id = id; Command = command; _process = process;
            _finished = Task.Run(FollowAsync);
        }

        public string Id { get; }
        private string Command { get; }
        public bool Running { get { lock (_gate) return _exitCode is null; } }
        public bool HasNew { get { lock (_gate) return _new.Length > 0; } }
        public Task Changed { get { lock (_gate) return _changed.Task; } }
        public bool NewContains(string text) { lock (_gate) return _new.ToString().Contains(text, StringComparison.OrdinalIgnoreCase); }
        public BackgroundProcess Describe() { lock (_gate) return new BackgroundProcess(Id, Command, _exitCode is null, _exitCode, _started); }

        private async Task FollowAsync()
        {
            var pumps = Task.WhenAll(ShellProcess.PumpAsync(_process.StandardOutput, Append), ShellProcess.PumpAsync(_process.StandardError, Append));
            await _process.WaitForExitAsync().ConfigureAwait(false);
            var code = _process.ExitCode;
            ShellProcess.KillTree(_process);   // nothing it started outlives it
            try { await pumps.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (TimeoutException) { }
            lock (_gate) { _exitCode = code; Signal(); }
        }

        private void Append(ReadOnlyMemory<char> chars)
        {
            lock (_gate)
            {
                _new.Append(chars);
                if (_new.Length > MaxBufferChars)
                {
                    var cut = _new.Length - MaxBufferChars;
                    _new.Remove(0, cut);
                    _skipped += cut;
                }
                Signal();
            }
        }

        private void Signal()
        {
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Result<BackgroundOutput> Take(string? until)
        {
            lock (_gate)
            {
                var text = _new.ToString();
                var output = new BackgroundOutput(Describe(), text, _skipped, string.IsNullOrEmpty(until) ? null : text.Contains(until, StringComparison.OrdinalIgnoreCase));
                _new.Clear();
                _skipped = 0;
                return output;
            }
        }

        public async Task StopAsync(TimeSpan grace)
        {
            if (!Running) return;
            ShellProcess.Terminate(_process);
            try { await _finished.WaitAsync(OperatingSystem.IsLinux() ? grace : TimeSpan.Zero).ConfigureAwait(false); return; }
            catch (TimeoutException) { }
            ShellProcess.KillTree(_process);
            try { await _finished.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (TimeoutException) { }
        }

        public void Dispose() => _process.Dispose();
    }
}

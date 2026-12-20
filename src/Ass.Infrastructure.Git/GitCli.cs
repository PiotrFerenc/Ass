using System.Diagnostics;
using System.Text;

namespace Ass.Infrastructure.Git;

internal sealed record GitOutput(int ExitCode, string Stdout, string Stderr)
{
    public bool Ok => ExitCode == 0;
    public string Error => string.IsNullOrWhiteSpace(Stderr) ? Stdout.Trim() : Stderr.Trim();
}

/// <summary>Thin git process runner. Arguments are always passed via ArgumentList, never through a shell.</summary>
internal sealed class GitCli(GitOptions options)
{
    public static readonly string[] AssIdentity = ["-c", "user.name=Ass", "-c", "user.email=ass@localhost", "-c", "commit.gpgsign=false"];

    public string WorkingDirectory => Path.GetFullPath(options.WorkingDirectory);

    public async Task<GitOutput> RunAsync(IEnumerable<string> args, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null, string? stdin = null)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Always redirected and closed: git must never wait on (or read from) the console the UI owns.
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        psi.ArgumentList.Add("--literal-pathspecs");
        string? command = null;
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
            command ??= a.StartsWith('-') || a.Contains('=') ? null : a;
        }

        foreach (var k in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_COMMON_DIR" })
            psi.Environment.Remove(k);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_PAGER"] = "cat";
        psi.Environment["LC_ALL"] = "C";
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;

        Process process;
        try { process = Process.Start(psi) ?? throw new InvalidOperationException("git did not start"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new GitOutput(127, "", $"Cannot start git: {ex.Message}");
        }
        using (process)
        {
            void Kill() { try { process.Kill(true); } catch { /* already exited */ } }
            using var reg = ct.Register(Kill);

            var timeout = options.CommandTimeout;
            var timedOut = false;
            using var timer = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan
                ? new Timer(_ => { timedOut = true; Kill(); }, null, timeout, Timeout.InfiniteTimeSpan)
                : null;

            var stdout = new BoundedReader(process.StandardOutput, Math.Max(1, options.MaxOutputChars), onOverflow: Kill);
            // Error text is only ever shown as a message: keep its head and drain the rest.
            var stderr = new BoundedReader(process.StandardError, Math.Min(MaxStderrChars, Math.Max(1, options.MaxOutputChars)), onOverflow: null);
            var outTask = stdout.RunAsync();
            var errTask = stderr.RunAsync();
            try
            {
                if (stdin is not null) await process.StandardInput.WriteAsync(stdin);
                process.StandardInput.Close();
            }
            catch (IOException) { /* git exited early; exit code tells the story */ }

            await process.WaitForExitAsync(CancellationToken.None);
            // A detached grandchild (hook, credential helper) can keep the pipes open after git itself is gone: do not wait for it forever.
            await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(PipeDrainGrace, CancellationToken.None));
            ct.ThrowIfCancellationRequested();
            var name = command ?? "command";
            if (timedOut)
                return new GitOutput(TimeoutExitCode, stdout.Text, $"git {name} timed out after {timeout.TotalSeconds:0} s and was killed.");
            if (stdout.Overflowed)
                return new GitOutput(OutputLimitExitCode, "", $"git {name} produced more than {options.MaxOutputChars} characters of output and was stopped.");
            return new GitOutput(process.ExitCode, stdout.Text, stderr.Text);
        }
    }

    internal const int TimeoutExitCode = 124;
    internal const int OutputLimitExitCode = 125;
    private const int MaxStderrChars = 256 * 1024;
    private static readonly TimeSpan PipeDrainGrace = TimeSpan.FromSeconds(5);

    /// <summary>Reads a pipe to its end but keeps at most <c>limit</c> characters; the rest is drained (or the process is stopped via onOverflow).</summary>
    private sealed class BoundedReader(StreamReader reader, int limit, Action? onOverflow)
    {
        private readonly StringBuilder _text = new();
        private readonly object _lock = new();
        private bool _overflowed;

        public bool Overflowed { get { lock (_lock) return _overflowed; } }
        public string Text { get { lock (_lock) return _text.ToString(); } }

        public async Task RunAsync()
        {
            var buffer = new char[16 * 1024];
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
                {
                    bool first;
                    lock (_lock)
                    {
                        var room = limit - _text.Length;
                        if (n <= room) { _text.Append(buffer, 0, n); continue; }
                        if (room > 0) _text.Append(buffer, 0, room);
                        first = !_overflowed;
                        _overflowed = true;
                    }
                    if (first) onOverflow?.Invoke();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* pipe closed under us */ }
        }
    }

    public Task<GitOutput> RunAsync(CancellationToken ct, params string[] args) => RunAsync(args, ct);

    private string? _gitDir;
    private string? _excludePath;

    /// <summary>Absolute git directory, or null outside a repository. Cached: it cannot change while the directory exists.</summary>
    public async Task<string?> AbsoluteGitDirAsync(CancellationToken ct)
    {
        var cached = _gitDir;
        if (cached is not null && Directory.Exists(cached)) return cached;
        _gitDir = null;
        _excludePath = null;
        var r = await RunAsync(ct, "rev-parse", "--absolute-git-dir");
        return r.Ok ? _gitDir = r.Stdout.Trim() : null;
    }

    /// <summary>Absolute path of the repository-local exclude file (info/exclude), or null outside a repository. Cached like the git directory.</summary>
    public async Task<string?> InfoExcludePathAsync(CancellationToken ct)
    {
        var gitDir = _gitDir;
        var cached = _excludePath;
        if (cached is not null && gitDir is not null && Directory.Exists(gitDir)) return cached;
        var p = await RunAsync(ct, "rev-parse", "--git-path", "info/exclude");
        if (!p.Ok) return null;
        var path = Path.GetFullPath(p.Stdout.Trim(), WorkingDirectory);
        if (await AbsoluteGitDirAsync(ct) is null) return path;
        return _excludePath = path;
    }

    /// <summary>Forgets the cached locations (after "git init" the working directory may belong to a different repository).</summary>
    public void ResetCaches() { _gitDir = null; _excludePath = null; }

    public async Task<bool> HasHeadAsync(CancellationToken ct) =>
        (await RunAsync(ct, "rev-parse", "--verify", "-q", "HEAD")).Ok;

    /// <summary>Validates a user path and returns it repo-relative with forward slashes, or null when it escapes the root.</summary>
    public string? NormalizeRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
        var root = WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && full != root) return null;
        var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
        if (rel == ".." || rel.StartsWith("../", StringComparison.Ordinal)) return null;
        if (rel == ".git" || rel.StartsWith(".git/", StringComparison.Ordinal)) return null;
        return rel;
    }
}

/// <summary>Serialises all git operations of this repository (shared by both services).</summary>
internal sealed class GitGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Releaser(_gate);
    }
    private sealed class Releaser(SemaphoreSlim s) : IDisposable { public void Dispose() => s.Release(); }
}

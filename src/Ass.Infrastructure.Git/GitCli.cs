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
            RedirectStandardInput = stdin is not null,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (stdin is not null) psi.StandardInputEncoding = new UTF8Encoding(false);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        psi.ArgumentList.Add("--literal-pathspecs");
        foreach (var a in args) psi.ArgumentList.Add(a);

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
            using var reg = ct.Register(() => { try { process.Kill(true); } catch { /* already exited */ } });
            var outTask = process.StandardOutput.ReadToEndAsync();
            var errTask = process.StandardError.ReadToEndAsync();
            if (stdin is not null)
            {
                try { await process.StandardInput.WriteAsync(stdin); process.StandardInput.Close(); }
                catch (IOException) { /* git exited early; exit code tells the story */ }
            }
            await process.WaitForExitAsync(CancellationToken.None);
            var so = await outTask;
            var se = await errTask;
            ct.ThrowIfCancellationRequested();
            return new GitOutput(process.ExitCode, so, se);
        }
    }

    public Task<GitOutput> RunAsync(CancellationToken ct, params string[] args) => RunAsync(args, ct);

    public async Task<string?> AbsoluteGitDirAsync(CancellationToken ct)
    {
        var r = await RunAsync(ct, "rev-parse", "--absolute-git-dir");
        return r.Ok ? r.Stdout.Trim() : null;
    }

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

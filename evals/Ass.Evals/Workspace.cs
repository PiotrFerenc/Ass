using System.Diagnostics;
using System.Text;

namespace Ass.Evals;

public static class Fixture
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".ass" };

    /// <summary>Copies the fixture to <paramref name="destination"/>, skipping build output.</summary>
    public static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            if (Skipped.Contains(Path.GetFileName(dir))) continue;
            Copy(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
    }

    /// <summary>Copies everything, build output included: used to stamp out a run's workspace from the restored per-task template.</summary>
    public static void CopyAll(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source)) CopyAll(dir, Path.Combine(destination, Path.GetFileName(dir)));
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
    }

    /// <summary>Paths git must not see in a <c>gitInit</c> workspace: build output and what the agent and the harness keep there.</summary>
    internal static readonly string[] GitExcludes = ["bin/", "obj/", ".ass/", AgentEvalRunner.UserDataDirectoryName + "/"];

    /// <summary>
    /// Turns <paramref name="workspace"/> into a git repository (branch <c>main</c>) with one commit of everything in it. Identity, dates
    /// and the few settings that matter are set in that repository only; the user's and the system's git configuration are neither read
    /// (so signing, hooks templates or a different default branch cannot change the outcome) nor written. Build output and the agent's own
    /// directories are excluded through <c>.git/info/exclude</c> rather than a <c>.gitignore</c>, which would be a file the fixture does
    /// not have. Throws when git is missing or a step fails: a task that asks for a repository cannot run without one.
    /// </summary>
    public static async Task GitInitAsync(string workspace, CancellationToken ct = default)
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_AUTHOR_DATE"] = "2000-01-01T00:00:00+00:00",
            ["GIT_COMMITTER_DATE"] = "2000-01-01T00:00:00+00:00",
        };
        async Task Git(params string[] args)
        {
            var (code, output) = await ProcessRunner.RunAsync("git", args, workspace, TimeSpan.FromMinutes(1), env, ct).ConfigureAwait(false);
            if (code != 0) throw new InvalidOperationException($"gitInit: 'git {string.Join(' ', args)}' exited with {code}: {output.Trim()}");
        }
        await Git("init", "--quiet", "--initial-branch=main").ConfigureAwait(false);
        File.AppendAllLines(Path.Combine(workspace, ".git", "info", "exclude"), GitExcludes);
        await Git("config", "user.name", "Ass Eval").ConfigureAwait(false);
        await Git("config", "user.email", "eval@example.invalid").ConfigureAwait(false);
        await Git("config", "commit.gpgsign", "false").ConfigureAwait(false);
        await Git("config", "core.autocrlf", "false").ConfigureAwait(false);
        await Git("add", "--all").ConfigureAwait(false);
        await Git("commit", "--quiet", "--allow-empty", "--message", "Initial commit").ConfigureAwait(false);
    }

    /// <summary>
    /// Restores the solution (or, without one, the projects) at the top of <paramref name="workspace"/> so that <c>obj/project.assets.json</c>
    /// exists before anything loads the projects. Returns the exit code, or null when there is nothing to restore.
    /// </summary>
    public static async Task<int?> RestoreAsync(string workspace, TimeSpan timeout, CancellationToken ct = default)
    {
        var target = FindRestoreTarget(workspace);
        if (target is null) return null;
        var r = await SuccessChecker.RunAsync([$"dotnet restore \"{target}\" --nologo"], workspace, timeout, ct).ConfigureAwait(false);
        return r[0].ExitCode;
    }

    /// <summary>File name of the first solution at the top of the workspace, else of the first project there, else null.</summary>
    public static string? FindRestoreTarget(string workspace)
    {
        foreach (var pattern in (string[])["*.slnx", "*.sln", "*.csproj"])
        {
            var file = Directory.EnumerateFiles(workspace, pattern).Order(StringComparer.Ordinal).FirstOrDefault();
            if (file is not null) return Path.GetFileName(file);
        }
        return null;
    }

    public static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ass-eval-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(path);
        return path;
    }
}

/// <summary>Runs a program without a shell and returns its exit code with the combined output (-1 when it timed out or could not start).</summary>
public static class ProcessRunner
{
    public static async Task<(int ExitCode, string Output)> RunAsync(string fileName, IReadOnlyList<string> arguments, string workDir, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo { FileName = fileName, WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        foreach (var (k, v) in environment ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        Process? p;
        try { p = Process.Start(psi); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException) { return (-1, ex.Message); }
        if (p is null) return (-1, "cannot start " + fileName);
        using (p)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var output = new ProcessOutput(p);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-1, "timed out");
            }
            return (p.ExitCode, await output.CompleteAsync().ConfigureAwait(false));
        }
    }
}

/// <summary>
/// Reads both output streams of a process while it runs. They close only when every process that inherited them is gone, and a program can
/// leave one behind (dotnet: MSBuild nodes and the compiler server, which stay for 15 minutes and more), so once the process itself has
/// ended the rest is waited for only briefly.
/// </summary>
internal sealed class ProcessOutput
{
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(3);
    private readonly StringBuilder _stdout = new(), _stderr = new();
    private readonly Task _reading;

    public ProcessOutput(Process process) =>
        _reading = Task.WhenAll(ReadAsync(process.StandardOutput, _stdout), ReadAsync(process.StandardError, _stderr));

    /// <summary>Standard output followed by standard error, as far as they have arrived. Call it after the process has ended.</summary>
    public async Task<string> CompleteAsync()
    {
        try { await _reading.WaitAsync(DrainGrace).ConfigureAwait(false); } catch (TimeoutException) { }
        lock (_stdout) lock (_stderr) return _stdout.ToString() + _stderr;
    }

    private static async Task ReadAsync(StreamReader reader, StringBuilder text)
    {
        var buffer = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                lock (text) text.Append(buffer, 0, n);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }   // the process was disposed under a late reader
    }
}

public static class SuccessChecker
{
    /// <summary>Runs every command (all of them, even after a failure) through the platform shell in <paramref name="workDir"/>.</summary>
    public static async Task<IReadOnlyList<CheckResult>> RunAsync(IEnumerable<string> commands, string workDir, TimeSpan timeoutPerCommand, CancellationToken ct = default)
    {
        var results = new List<CheckResult>();
        foreach (var c in commands) results.Add(new CheckResult(c, await RunOneAsync(c, workDir, timeoutPerCommand, ct).ConfigureAwait(false)));
        return results;
    }

    private static async Task<int> RunOneAsync(string command, string workDir, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd" : "sh",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
        psi.ArgumentList.Add(command);
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";   // no build nodes left behind for a workspace that is about to be deleted
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Cannot start shell.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var output = new ProcessOutput(p);
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return -1;
        }
        await output.CompleteAsync().ConfigureAwait(false);
        return p.ExitCode;
    }
}

/// <summary>Moves the lessons directory out of the way for a run and restores it afterwards.</summary>
public sealed class LessonsSwitch : IDisposable
{
    private readonly string? _original;
    private readonly string? _parked;

    private LessonsSwitch(string? original, string? parked) { _original = original; _parked = parked; }

    public static string? FindLessonsDirectory(string startDirectory)
    {
        for (var d = new DirectoryInfo(startDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, ".ass", "lessons");
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>With <paramref name="enabled"/> false the directory is renamed to a sibling for the lifetime of the object.</summary>
    public static LessonsSwitch Apply(string? lessonsDirectory, bool enabled)
    {
        if (enabled || lessonsDirectory is null || !Directory.Exists(lessonsDirectory)) return new LessonsSwitch(null, null);
        var parked = lessonsDirectory + ".disabled-" + Guid.NewGuid().ToString("N")[..8];
        Directory.Move(lessonsDirectory, parked);
        return new LessonsSwitch(lessonsDirectory, parked);
    }

    /// <summary>Makes lessons visible to the agent inside the workspace (when enabled).</summary>
    public static void CopyInto(string? lessonsDirectory, string workspace)
    {
        if (lessonsDirectory is null || !Directory.Exists(lessonsDirectory)) return;
        Fixture.Copy(lessonsDirectory, Path.Combine(workspace, ".ass", "lessons"));
    }

    public void Dispose()
    {
        if (_original is null || _parked is null || !Directory.Exists(_parked) || Directory.Exists(_original)) return;
        Directory.Move(_parked, _original);
    }
}

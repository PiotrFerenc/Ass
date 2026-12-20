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
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Cannot start shell.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var drain = Task.WhenAll(p.StandardOutput.ReadToEndAsync(CancellationToken.None), p.StandardError.ReadToEndAsync(CancellationToken.None));
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return -1;
        }
        await drain.ConfigureAwait(false);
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

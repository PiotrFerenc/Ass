using Ass.Application.Abstractions;
using Ass.Application.Models;

namespace Ass.Evals;

/// <summary>Workspaces of tasks made from this repository's history (<see cref="CommitSource"/>).</summary>
public static class CommitWorkspace
{
    /// <summary>The files of the parent commit, without any history. Their dates are "now": older than build output they would not be compiled again.</summary>
    public static Task ExtractParentAsync(string repository, string commit, string destination, CancellationToken ct) => ExtractAsync(repository, commit + "^", null, destination, ct);

    private static async Task ExtractAsync(string repository, string revision, string? path, string destination, CancellationToken ct)
    {
        var root = (await GitAsync(repository, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false)).Trim();
        var tar = Path.Combine(Path.GetTempPath(), "ass-eval-" + Guid.NewGuid().ToString("N")[..12] + ".tar");
        try
        {
            // From the top of the repository: elsewhere git archive only packs the current directory.
            await GitAsync(root, ["archive", "--format=tar", "--output=" + tar, revision, .. path is null ? Array.Empty<string>() : [path]], ct).ConfigureAwait(false);
            await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(tar, destination, overwriteFiles: true, ct).ConfigureAwait(false);
        }
        finally { File.Delete(tar); }
        var now = DateTime.UtcNow;
        foreach (var file in new DirectoryInfo(destination).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (!file.FullName.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj")) file.LastWriteTimeUtc = now;
    }

    public static async Task<IReadOnlyDictionary<string, string>> ReadFilesAsync(string repository, CommitSource source, CancellationToken ct)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in source.HiddenFiles) files[f] = await GitAsync(repository, ["show", $"{source.Commit}:{f}"], ct).ConfigureAwait(false);
        return files;
    }

    /// <summary>Puts the hidden files in; disposing brings back what the agent had there.</summary>
    public static IDisposable Reveal(IReadOnlyDictionary<string, string> files, string workspace)
    {
        var before = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var (relative, text) in files)
        {
            var path = Path.Combine(workspace, relative);
            before[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        return new Restore(before);
    }

    private sealed class Restore(Dictionary<string, byte[]?> before) : IDisposable
    {
        public void Dispose()
        {
            foreach (var (path, bytes) in before)
                if (bytes is null) File.Delete(path); else File.WriteAllBytes(path, bytes);
        }
    }

    /// <summary>
    /// Proves without a model that every task made from a commit can tell a solution from none: its success commands must fail on the parent
    /// commit and pass with the sources of the real commit. (A test filter that matches nothing exits with 0, for example.)
    /// </summary>
    public static async Task<bool> ValidateAsync(IEnumerable<EvalTask> tasks, TextWriter output, CancellationToken ct)
    {
        var fine = true;
        // Tasks that differ only in how the agent is run share the proof.
        foreach (var same in tasks.Where(t => t.Source is not null).GroupBy(t => t.Source!.Commit + "\n" + string.Join('\n', t.Source.HiddenFiles.Concat(t.SuccessCommands))))
        {
            var task = same.First();
            var repository = task.TaskDirectory ?? Directory.GetCurrentDirectory();
            var workspace = Fixture.CreateTempDirectory();
            try
            {
                await ExtractParentAsync(repository, task.Source!.Commit, workspace, ct).ConfigureAwait(false);
                using var _ = Reveal(await ReadFilesAsync(repository, task.Source, ct).ConfigureAwait(false), workspace);
                async Task<bool> Passes() => (await SuccessChecker.RunAsync(task.SuccessCommands, workspace, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false)).All(c => c.ExitCode == 0);
                var parent = await Passes().ConfigureAwait(false);
                await ExtractAsync(repository, task.Source.Commit, "src", workspace, ct).ConfigureAwait(false);
                var commit = await Passes().ConfigureAwait(false);
                fine &= !parent && commit;
                output.WriteLine($"{(!parent && commit ? "OK  " : "BAD ")} {string.Join(", ", same.Select(t => t.Name))}: parent {(parent ? "passes" : "fails")}, commit {(commit ? "passes" : "fails")}");
            }
            finally { try { Directory.Delete(workspace, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
        return fine;
    }

    private static async Task<string> GitAsync(string directory, IReadOnlyList<string> args, CancellationToken ct)
    {
        var (code, text) = await ProcessRunner.RunAsync("git", args, directory, TimeSpan.FromMinutes(1), ct: ct).ConfigureAwait(false);
        return code == 0 ? text : throw new InvalidOperationException($"'git {string.Join(' ', args)}' exited with {code}: {text.Trim()} (tasks made from commits need the full history of this repository)");
    }
}

/// <summary>The configured settings with a smaller context window.</summary>
public sealed class WindowSettingsProvider(ISettingsProvider inner, int window) : ISettingsProvider
{
    public async Task<AssSettings> LoadAsync(CancellationToken ct)
    {
        var s = await inner.LoadAsync(ct).ConfigureAwait(false);
        return s with { MaxContextWindowTokens = window, MaxOutputTokens = Math.Min(s.MaxOutputTokens, window / 4) };
    }

    public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => inner.RememberGitInitDeclinedAsync(rootPath, ct);
    public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => inner.SaveSettingAsync(key, value, ct);
}

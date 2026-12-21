using System.Security.Cryptography;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Persistence;

/// <summary>
/// The coverage tools' files in <c>&lt;workspace&gt;/.ass/coverage/</c>: <c>coverage.json</c> (the stored result of the last measurement)
/// and, while a run is in progress, <c>run-&lt;id&gt;/</c> with the collector's raw output. The directory ignores itself (its own
/// .gitignore holds "*") and is also listed in .git/info/exclude by the git infrastructure, so nothing in it is committed or
/// checkpointed; the agent's file tools cannot write there because all of .ass is protected. Every path is confined to the workspace:
/// a symlinked .ass or .ass/coverage that leaves it is not used.
/// </summary>
internal sealed class CoverageStore(IWorkspaceRoot root) : ICoverageStore
{
    internal const string RelativeDirectory = ".ass/coverage";
    internal const string FileName = "coverage.json";
    private const string RunPrefix = "run-";
    private const int MaxRawReports = 500;
    private const long MaxStoredBytes = 512L * 1024 * 1024;
    /// <summary>A file written this shortly before the measurement can change again without its modification time moving.</summary>
    private static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    public string RootPath => root.RootPath;

    public Result<CoverageRunDirectory> BeginRun()
    {
        var dir = Directory_(create: true);
        if (dir is null) return Result<CoverageRunDirectory>.Fail("coverage.store_unavailable", $"The directory {RelativeDirectory} cannot be created or used inside the workspace.");
        try
        {
            // Leftovers of runs that were killed before they could clean up.
            foreach (var old in Directory.EnumerateDirectories(dir, RunPrefix + "*"))
                if (Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-6)) TryDeleteDirectory(old);
            var name = RunPrefix + Guid.NewGuid().ToString("N")[..12];
            Directory.CreateDirectory(Path.Combine(dir, name));
            return new CoverageRunDirectory(RelativeDirectory + "/" + name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<CoverageRunDirectory>.Fail("coverage.store_unavailable", ex.Message);
        }
    }

    public IReadOnlyList<CoverageRawReport> RawReports(CoverageRunDirectory run)
    {
        if (RunPath(run) is not { } dir || !Directory.Exists(dir)) return [];
        try
        {
            return Directory.EnumerateFiles(dir, "*.cobertura.xml", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, AttributesToSkip = FileAttributes.ReparsePoint })
                .Order(StringComparer.Ordinal).Take(MaxRawReports)
                .Select(path => new CoverageRawReport(Path.GetRelativePath(dir, path).Replace('\\', '/'), new FileInfo(path).Length,
                    () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan)))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    public void EndRun(CoverageRunDirectory run)
    {
        if (RunPath(run) is { } dir) TryDeleteDirectory(dir);
    }

    public async Task<Result<string?>> LoadAsync(CancellationToken ct)
    {
        var dir = Directory_(create: false);
        if (dir is null) return Result<string?>.Ok(null);
        var path = Path.Combine(dir, FileName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return Result<string?>.Ok(null);
            if (info.Length > MaxStoredBytes) return Result<string?>.Fail("coverage.store_invalid", "The stored coverage result is too large to be ours. Call coverage_run to measure again.");
            return Result<string?>.Ok(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<string?>.Fail("coverage.store_unavailable", ex.Message);
        }
    }

    public async Task<Result> SaveAsync(string content, CancellationToken ct)
    {
        var dir = Directory_(create: true);
        if (dir is null) return Result.Fail("coverage.store_unavailable", $"The directory {RelativeDirectory} cannot be created or used inside the workspace.");
        var path = Path.Combine(dir, FileName);
        var tmp = Path.Combine(dir, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return Result.Fail("coverage.store_unavailable", "The stored coverage result is a symbolic link; it is not written through.");
            await File.WriteAllTextAsync(tmp, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            return Result.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result.Fail("coverage.store_unavailable", ex.Message);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    public SourceStamp? Stamp(string relativePath)
    {
        if (Source(relativePath) is not { } info) return null;
        try
        {
            var hash = Hash(info.FullName);
            info.Refresh();
            return new SourceStamp(info.Length, info.LastWriteTimeUtc.Ticks, hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public SourceState Check(string relativePath, SourceStamp stamp, DateTimeOffset measuredAt)
    {
        if (Source(relativePath) is not { } info) return SourceState.Missing;
        try
        {
            if (info.Length != stamp.Length) return SourceState.Changed;
            // Same size and time, and the time lies safely before the measurement: untouched, no need to read the file.
            // Anything else (a checkout or a formatter rewrites files without changing them) is decided by the content.
            var ticks = info.LastWriteTimeUtc.Ticks;
            if (ticks == stamp.ModifiedTicks && ticks < (measuredAt.UtcDateTime - RacyWindow).Ticks) return SourceState.Unchanged;
            return string.Equals(Hash(info.FullName), stamp.Hash, StringComparison.Ordinal) ? SourceState.Unchanged : SourceState.Changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return SourceState.Changed; }
    }

    private FileInfo? Source(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        try
        {
            var resolved = root.Resolve(relativePath);   // symlinks and '..' resolved: must stay inside the workspace
            if (resolved.IsFailure) return null;
            var info = new FileInfo(resolved.Value);
            return info.Exists ? info : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Only a direct child "run-..." of the coverage directory is ever opened or deleted, whatever the caller passes.</summary>
    private string? RunPath(CoverageRunDirectory run)
    {
        var prefix = RelativeDirectory + "/" + RunPrefix;
        if (!run.RelativePath.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var name = run.RelativePath[(RelativeDirectory.Length + 1)..];
        if (name.Length == RunPrefix.Length || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return null;
        return Directory_(create: false) is { } dir ? Path.Combine(dir, name) : null;
    }

    /// <summary>The coverage directory when it resolves inside the workspace; optionally created, self-ignoring.</summary>
    private string? Directory_(bool create)
    {
        var abs = Path.Combine(root.RootPath, ".ass", "coverage");
        try
        {
            if (!Directory.Exists(abs))
            {
                if (!create) return null;
                Directory.CreateDirectory(abs);
            }
            if (root.Resolve(".ass").IsFailure) return null;
            var r = root.Resolve(RelativeDirectory);
            if (r.IsFailure) return null;
            if (create)
            {
                var ignore = Path.Combine(r.Value, ".gitignore");
                if (!File.Exists(ignore)) File.WriteAllText(ignore, "# Coverage measurements of the agent: per machine, never committed.\n*\n");
            }
            return r.Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort: the next run removes leftovers */ }
    }
}

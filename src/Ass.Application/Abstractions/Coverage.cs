using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>
/// Identity of a source file at the moment its coverage was measured: length and content hash decide; the modification time only
/// saves hashing a file that was obviously not touched.
/// </summary>
public sealed record SourceStamp(long Length, long ModifiedTicks, string Hash);

/// <summary>What became of a measured source file since the measurement.</summary>
public enum SourceState { Unchanged, Changed, Missing }

/// <summary>The directory one coverage run lets the collector write into. <paramref name="RelativePath"/> is workspace-relative with forward slashes (it goes on the command line).</summary>
public sealed record CoverageRunDirectory(string RelativePath);

/// <summary>One Cobertura file left by the collector. <paramref name="Open"/> gives a fresh read stream; the caller disposes it.</summary>
public sealed record CoverageRawReport(string Name, long Length, Func<Stream> Open);

/// <summary>
/// The files of the coverage tools under <c>&lt;workspace&gt;/.ass/coverage/</c>: the collector's raw output of a run in progress and the
/// one stored result of the last measurement (a file, so it survives turns and sessions; nothing here is committed or checkpointed).
/// The format of the stored result belongs to the application layer; this port only moves text and looks at source files.
/// </summary>
public interface ICoverageStore
{
    /// <summary>Absolute path of the workspace root: what the paths of measured source files are relative to.</summary>
    string RootPath { get; }

    /// <summary>Creates a fresh, empty directory for the collector's output of one run.</summary>
    Result<CoverageRunDirectory> BeginRun();
    /// <summary>The Cobertura files (<c>*.cobertura.xml</c>) below the run directory, in a stable order, capped.</summary>
    IReadOnlyList<CoverageRawReport> RawReports(CoverageRunDirectory run);
    /// <summary>Deletes the run directory with everything in it. Never throws: called on success, failure and cancellation alike.</summary>
    void EndRun(CoverageRunDirectory run);

    /// <summary>The stored result as text, or null when nothing was measured yet.</summary>
    Task<Result<string?>> LoadAsync(CancellationToken ct);
    /// <summary>Replaces the stored result atomically.</summary>
    Task<Result> SaveAsync(string content, CancellationToken ct);

    /// <summary>Fingerprint of a workspace source file as it is now; null when it does not exist inside the workspace or cannot be read.</summary>
    SourceStamp? Stamp(string relativePath);
    /// <summary>Compares a workspace source file with the fingerprint taken when it was measured at <paramref name="measuredAt"/>.</summary>
    SourceState Check(string relativePath, SourceStamp stamp, DateTimeOffset measuredAt);
}

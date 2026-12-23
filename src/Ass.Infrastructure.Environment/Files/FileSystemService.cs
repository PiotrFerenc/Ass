using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

internal sealed class FileSystemService : IFileSystem
{
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int DefaultMaxLines = 2000;
    private const int MaxGlobResults = 1000;
    private const int MaxLineChars = 2000;
    private const long MaxCachedDiffChars = 4_000_000;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly UTF8Encoding Utf8Strict = new(false, true);

    /// <summary>Upper bound on files scanned at once by grep. 1 scans sequentially; the results are identical either way.</summary>
    internal static int GrepParallelism { get; set; } = Math.Min(System.Environment.ProcessorCount, 8);

    private readonly WorkspaceRoot _root;

    /// <summary>The last diff computed, so that applying an edit right after previewing it does not compute the same diff again.</summary>
    private sealed record CachedDiff(string Rel, string Old, string New, FileDiff Diff);
    private CachedDiff? _lastDiff;

    public FileSystemService(WorkspaceRoot root) => _root = root;

    private sealed record TextFile(string Text, bool Bom, bool Crlf, bool EndsWithNewline);

    // ---- helpers -------------------------------------------------------------------------

    private static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        var n = Math.Min(bytes.Length, 8000);
        return bytes[..n].Contains((byte)0);
    }

    private static Result<TextFile> Decode(byte[] bytes, string displayPath)
    {
        if (LooksBinary(bytes)) return Result<TextFile>.Fail("file.binary", $"'{displayPath}' looks like a binary file.");
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string text;
        try { text = Utf8Strict.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)); }
        catch (DecoderFallbackException) { return Result<TextFile>.Fail("file.binary", $"'{displayPath}' is not valid UTF-8."); }
        var lf = text.AsSpan().Count('\n');
        var crlfCount = lf == 0 ? 0 : text.AsSpan().Count("\r\n");
        var crlf = lf > 0 && crlfCount > lf / 2;
        return new TextFile(crlfCount == 0 ? text : text.Replace("\r\n", "\n"), bom, crlf, text.EndsWith('\n'));
    }

    private async Task<Result<(string Abs, TextFile File)>> LoadAsync(string abs, string display, CancellationToken ct)
    {
        if (Directory.Exists(abs)) return Result<(string, TextFile)>.Fail("file.is_directory", $"'{display}' is a directory.");
        if (!File.Exists(abs)) return Result<(string, TextFile)>.Fail("file.not_found", $"'{display}' does not exist.");
        var info = new FileInfo(abs);
        if (info.Length > MaxFileBytes) return Result<(string, TextFile)>.Fail("file.too_large", $"'{display}' exceeds {MaxFileBytes / 1024 / 1024} MB.");
        var bytes = await File.ReadAllBytesAsync(abs, ct);
        var decoded = Decode(bytes, display);
        return decoded.IsFailure ? Result<(string, TextFile)>.Fail(decoded.Error!) : (abs, decoded.Value);
    }

    private static string Encode(string normalisedText, bool crlf) => crlf ? normalisedText.Replace("\n", "\r\n") : normalisedText;

    // ---- read ----------------------------------------------------------------------------

    public async Task<Result<FileContent>> ReadAsync(string path, int? offsetLine, int? maxLines, CancellationToken ct)
    {
        var r = _root.Resolve(path);
        if (r.IsFailure) return Result<FileContent>.Fail(r.Error!);
        var rel = _root.ToRelative(r.Value);
        var loaded = await LoadAsync(r.Value, rel, ct);
        if (loaded.IsFailure) return Result<FileContent>.Fail(loaded.Error!);

        var start = Math.Max(1, offsetLine ?? 1) - 1;
        var take = Math.Max(1, maxLines ?? DefaultMaxLines);

        // One pass: count every line, copy only the requested window. A final line feed does not start another line.
        var rest = loaded.Value.File.Text.AsSpan();
        var sb = new StringBuilder();
        var count = 0;
        var taken = 0;
        while (rest.Length > 0)
        {
            var nl = rest.IndexOf('\n');
            var line = nl < 0 ? rest : rest[..nl];
            if (count >= start && taken < take)
            {
                if (taken++ > 0) sb.Append('\n');
                if (line.Length > MaxLineChars) sb.Append(line[..MaxLineChars]).Append("...");
                else sb.Append(line);
            }
            count++;
            if (nl < 0) break;
            rest = rest[(nl + 1)..];
        }
        var truncated = start + take < count;
        return new FileContent(rel, sb.ToString(), count, truncated);
    }

    public Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct)
    {
        var r = _root.Resolve(path);
        if (r.IsFailure) return Task.FromResult(Result<PathKind>.Fail(r.Error!));
        var kind = Directory.Exists(r.Value) ? PathKind.Directory : File.Exists(r.Value) ? PathKind.File : PathKind.Missing;
        return Task.FromResult(Result<PathKind>.Ok(kind));
    }

    // ---- write ---------------------------------------------------------------------------

    private async Task<Result<(string Abs, string Rel, string? Old, TextFile? Existing, string Final)>> PrepareWriteAsync(string path, string newText, CancellationToken ct)
    {
        var r = _root.ResolveForWrite(path);
        if (r.IsFailure) return Result<(string, string, string?, TextFile?, string)>.Fail(r.Error!);
        var rel = _root.ToRelative(r.Value);
        if (Directory.Exists(r.Value)) return Result<(string, string, string?, TextFile?, string)>.Fail("file.is_directory", $"'{rel}' is a directory.");
        TextFile? existing = null;
        if (File.Exists(r.Value))
        {
            var loaded = await LoadAsync(r.Value, rel, ct);
            if (loaded.IsFailure) return Result<(string, string, string?, TextFile?, string)>.Fail(loaded.Error!);
            existing = loaded.Value.File;
        }
        var normalised = newText.Replace("\r\n", "\n");
        var final = Encode(normalised, existing?.Crlf ?? false);
        return (r.Value, rel, existing?.Text, existing, final);
    }

    public async Task<Result<FileDiff>> PreviewWriteAsync(string path, string newText, CancellationToken ct)
    {
        var p = await PrepareWriteAsync(path, newText, ct);
        if (p.IsFailure) return Result<FileDiff>.Fail(p.Error!);
        var (_, rel, old, _, _) = p.Value;
        var (diff, add, rem) = UnifiedDiff.Create(rel, old, newText.Replace("\r\n", "\n"));
        return new FileDiff(rel, diff, add, rem);
    }

    public async Task<Result> WriteAsync(string path, string text, CancellationToken ct)
    {
        var p = await PrepareWriteAsync(path, text, ct);
        if (p.IsFailure) return Result.Fail(p.Error!);
        var (abs, _, _, existing, final) = p.Value;
        return await WriteAtomicAsync(abs, final, existing?.Bom ?? false, ct);
    }

    private static async Task<Result> WriteAtomicAsync(string abs, string text, bool bom, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(abs)!;
        string? temp = null;
        try
        {
            Directory.CreateDirectory(dir);
            temp = Path.Combine(dir, $".ass-{Guid.NewGuid():N}.tmp");
            var payload = Utf8NoBom.GetBytes(text);
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (bom) await fs.WriteAsync(new byte[] { 0xEF, 0xBB, 0xBF }, ct);
                await fs.WriteAsync(payload, ct);
                await fs.FlushAsync(ct);
            }
            if (!OperatingSystem.IsWindows() && File.Exists(abs)) File.SetUnixFileMode(temp, File.GetUnixFileMode(abs));
            File.Move(temp, abs, overwrite: true);
            temp = null;
            return Result.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result.Fail("file.write_failed", ex.Message);
        }
        finally
        {
            if (temp is not null) { try { File.Delete(temp); } catch (IOException) { } }
        }
    }

    // ---- edit ----------------------------------------------------------------------------

    private async Task<Result<(string Abs, string Rel, string Old, string New, TextFile File)>> ComputeEditAsync(
        string path, string oldText, string newText, bool replaceAll, CancellationToken ct)
    {
        var r = _root.ResolveForWrite(path);
        if (r.IsFailure) return Result<(string, string, string, string, TextFile)>.Fail(r.Error!);
        var rel = _root.ToRelative(r.Value);
        var loaded = await LoadAsync(r.Value, rel, ct);
        if (loaded.IsFailure) return Result<(string, string, string, string, TextFile)>.Fail(loaded.Error!);
        var file = loaded.Value.File;
        var updated = Replace(rel, file.Text, oldText, newText, replaceAll);
        if (updated.IsFailure) return Result<(string, string, string, string, TextFile)>.Fail(updated.Error!);
        return (r.Value, rel, file.Text, updated.Value, file);
    }

    /// <summary>The text (with '\n' line ends) after one edit, or why the edit does not apply.</summary>
    private static Result<string> Replace(string rel, string text, string oldText, string newText, bool replaceAll)
    {
        if (string.IsNullOrEmpty(oldText)) return Result<string>.Fail("edit.invalid", "oldText must not be empty.");
        if (oldText == newText) return Result<string>.Fail("edit.invalid", "oldText and newText are identical.");
        var needle = oldText.Replace("\r\n", "\n");
        var replacement = newText.Replace("\r\n", "\n");
        var count = 0;
        for (var idx = text.IndexOf(needle, StringComparison.Ordinal); idx >= 0; idx = text.IndexOf(needle, idx + needle.Length, StringComparison.Ordinal)) count++;
        if (count == 0) return Result<string>.Fail("edit.not_found", $"oldText was not found in '{rel}'.");
        if (count > 1 && !replaceAll)
            return Result<string>.Fail("edit.ambiguous", $"oldText occurs {count} times in '{rel}'; add context to make it unique or set replaceAll.");

        return replaceAll ? text.Replace(needle, replacement, StringComparison.Ordinal) : ReplaceFirst(text, needle, replacement);
    }

    private static string ReplaceFirst(string text, string needle, string replacement)
    {
        var i = text.IndexOf(needle, StringComparison.Ordinal);
        return text[..i] + replacement + text[(i + needle.Length)..];
    }

    public async Task<Result<FileDiff>> PreviewEditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct)
    {
        var e = await ComputeEditAsync(path, oldText, newText, replaceAll, ct);
        if (e.IsFailure) return Result<FileDiff>.Fail(e.Error!);
        var (_, rel, old, updated, _) = e.Value;
        return DiffOf(rel, old, updated);
    }

    private FileDiff DiffOf(string rel, string old, string updated)
    {
        var last = _lastDiff;
        if (last is not null && last.Rel == rel && last.Old == old && last.New == updated) return last.Diff;
        var (diff, add, rem) = UnifiedDiff.Create(rel, old, updated);
        var result = new FileDiff(rel, diff, add, rem);
        _lastDiff = (long)old.Length + updated.Length <= MaxCachedDiffChars ? new CachedDiff(rel, old, updated, result) : null;
        return result;
    }

    public async Task<Result<FileDiff>> EditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct)
    {
        var e = await ComputeEditAsync(path, oldText, newText, replaceAll, ct);
        if (e.IsFailure) return Result<FileDiff>.Fail(e.Error!);
        var (abs, rel, old, updated, file) = e.Value;
        var w = await WriteAtomicAsync(abs, Encode(updated, file.Crlf), file.Bom, ct);
        if (w.IsFailure) return Result<FileDiff>.Fail(w.Error!);
        var result = DiffOf(rel, old, updated);
        _lastDiff = null; // the file has changed: the same edit cannot be previewed again
        return result;
    }

    private const int MaxRefusals = 20;

    private sealed class PendingEdit(string abs, string rel, TextFile file)
    {
        public string Abs => abs;
        public string Rel => rel;
        public TextFile File => file;
        public string Text { get; set; } = file.Text;
    }

    /// <summary>
    /// Applies all edits in memory, one entry per file in the order of first use. Files are read side by side, the edits of one file are applied
    /// in order. The error names every edit that does not apply.
    /// </summary>
    private async Task<Result<PendingEdit[]>> ComputeEditsAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct)
    {
        var errors = new Error?[edits.Count];
        var files = new List<(string Abs, List<int> Edits)>();
        for (var i = 0; i < edits.Count; i++)
        {
            var r = _root.ResolveForWrite(edits[i].Path);
            if (r.IsFailure) { errors[i] = r.Error; continue; }
            var known = files.FindIndex(f => _root.IsSame(f.Abs, r.Value));   // two spellings of a path are one file
            if (known < 0) files.Add((r.Value, [i])); else files[known].Edits.Add(i);
        }
        var pending = await Bounded.ComputeAsync(files, Bounded.Files, async (file, token) =>
        {
            var rel = _root.ToRelative(file.Abs);
            var loaded = await LoadAsync(file.Abs, rel, token);
            if (loaded.IsFailure)
            {
                foreach (var i in file.Edits) errors[i] = loaded.Error;
                return null;
            }
            var edited = new PendingEdit(file.Abs, rel, loaded.Value.File);
            foreach (var i in file.Edits)
            {
                var updated = Replace(rel, edited.Text, edits[i].OldText, edits[i].NewText, edits[i].ReplaceAll);
                if (updated.IsFailure) errors[i] = updated.Error; else edited.Text = updated.Value;
            }
            return edited;
        }, ct);

        var refusals = errors.Select((e, i) => e is null ? null : $"\n  edit {i + 1}: [{e.Code}] {e.Message}").OfType<string>().ToList();
        if (refusals.Count == 0) return pending.Select(p => p!).ToArray();
        var more = refusals.Count > MaxRefusals ? $"\n  ... and {refusals.Count - MaxRefusals} more" : "";
        return Result<PendingEdit[]>.Fail("edit.batch_refused",
            $"Nothing was changed; {refusals.Count} of {edits.Count} edits do not apply:{string.Concat(refusals.Take(MaxRefusals))}{more}");
    }

    private static async Task<IReadOnlyList<FileDiff>> DiffsAsync(PendingEdit[] files, CancellationToken ct) => await Bounded.ComputeAsync(files, Bounded.Files, (f, _) =>
    {
        var (diff, added, removed) = UnifiedDiff.Create(f.Rel, f.File.Text, f.Text);
        return Task.FromResult(new FileDiff(f.Rel, diff, added, removed));
    }, ct);

    public async Task<Result<IReadOnlyList<FileDiff>>> PreviewEditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct)
    {
        var files = await ComputeEditsAsync(edits, ct);
        return files.IsFailure ? Result<IReadOnlyList<FileDiff>>.Fail(files.Error!) : Result<IReadOnlyList<FileDiff>>.Ok(await DiffsAsync(files.Value, ct));
    }

    public async Task<Result<IReadOnlyList<FileDiff>>> EditManyAsync(IReadOnlyList<FileEdit> edits, CancellationToken ct)
    {
        var computed = await ComputeEditsAsync(edits, ct);
        if (computed.IsFailure) return Result<IReadOnlyList<FileDiff>>.Fail(computed.Error!);
        var files = computed.Value;
        var diffs = await DiffsAsync(files, ct);
        ct.ThrowIfCancellationRequested();
        var errors = await Bounded.ChangeAsync(files, "file.write_failed", async f =>
        {
            var w = await WriteAtomicAsync(f.Abs, Encode(f.Text, f.File.Crlf), f.File.Bom, CancellationToken.None);
            return w.IsFailure ? w.Error : null;
        });
        if (Bounded.Failure(errors, files.Select(f => f.Rel).ToList()) is { } failure) return Result<IReadOnlyList<FileDiff>>.Fail(failure);
        _lastDiff = null;
        return Result<IReadOnlyList<FileDiff>>.Ok(diffs);
    }

    // ---- glob / grep ---------------------------------------------------------------------

    private static string NormalizeFileGlob(string pattern)
    {
        pattern = pattern.Replace('\\', '/').TrimStart('/');
        if (pattern.StartsWith("./")) pattern = pattern[2..];
        if (!pattern.Contains('/')) pattern = "**/" + pattern; // bare names match at any depth
        return pattern;
    }

    private static bool GlobIgnoresCase => OperatingSystem.IsWindows();

    /// <summary>Compiles a file glob and returns the literal directories it starts with, so the walk can be limited to that subtree.</summary>
    private static (Regex Regex, IReadOnlyList<string> Prefix) CompileFileGlob(string pattern)
    {
        pattern = NormalizeFileGlob(pattern);
        return (GlobPattern.Compile(pattern, ignoreCase: GlobIgnoresCase), GlobPattern.LiteralDirectoryPrefix(pattern));
    }

    public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("glob.invalid", "Pattern is empty."));
        if (pattern.Contains("..")) return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("path.outside_root", "Glob patterns must not contain '..'."));
        Regex rx;
        IReadOnlyList<string> prefix;
        try { (rx, prefix) = CompileFileGlob(pattern); }
        catch (ArgumentException ex) { return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("glob.invalid", ex.Message)); }

        return Task.Run(() =>
        {
            var list = new List<GlobMatch>();
            foreach (var rel in WorkspaceWalker.EnumerateFiles(_root.RootPath, ct, directoryPrefix: prefix, prefixIgnoreCase: GlobIgnoresCase))
            {
                if (rx.IsMatch(rel)) { list.Add(new GlobMatch(rel)); if (list.Count >= MaxGlobResults) break; }
            }
            return Result<IReadOnlyList<GlobMatch>>.Ok(list);
        }, ct);
    }

    public Task<Result<IReadOnlyList<GrepMatch>>> GrepAsync(GrepOptions options, CancellationToken ct)
    {
        Regex rx;
        try
        {
            rx = new Regex(options.Pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant | (options.IgnoreCase ? RegexOptions.IgnoreCase : 0), TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex) { return Task.FromResult(Result<IReadOnlyList<GrepMatch>>.Fail("grep.invalid_pattern", ex.Message)); }

        Regex? fileFilter = null;
        IReadOnlyList<string>? prefix = null;
        if (!string.IsNullOrWhiteSpace(options.Glob))
        {
            if (options.Glob.Contains("..")) return Task.FromResult(Result<IReadOnlyList<GrepMatch>>.Fail("path.outside_root", "Glob must not contain '..'."));
            try { (fileFilter, prefix) = CompileFileGlob(options.Glob); }
            catch (ArgumentException ex) { return Task.FromResult(Result<IReadOnlyList<GrepMatch>>.Fail("glob.invalid", ex.Message)); }
        }
        var max = Math.Clamp(options.MaxResults, 1, 5000);
        var parallelism = Math.Max(1, GrepParallelism);

        return Task.Run(() =>
        {
            var files = WorkspaceWalker.EnumerateFiles(_root.RootPath, ct, directoryPrefix: prefix, prefixIgnoreCase: GlobIgnoresCase)
                .Where(rel => fileFilter is null || fileFilter.IsMatch(rel));
            // Files are scanned concurrently but merged strictly in walk order, so matches, the result cap and the point at which a timeout is
            // reported are the same as for a sequential scan.
            var scans = parallelism == 1
                ? files.Select(rel => ScanFile(rel, rx, max, ct))
                : files.AsParallel().AsOrdered().WithDegreeOfParallelism(parallelism).WithCancellation(ct).Select(rel => ScanFile(rel, rx, max, ct));

            var results = new List<GrepMatch>();
            try
            {
                foreach (var scan in scans)
                {
                    if (scan.Matches is not null)
                    {
                        foreach (var m in scan.Matches)
                        {
                            results.Add(m);
                            if (results.Count >= max) return Result<IReadOnlyList<GrepMatch>>.Ok(results);
                        }
                    }
                    if (scan.TimedOut) return Result<IReadOnlyList<GrepMatch>>.Fail("grep.timeout", "Regex evaluation timed out.");
                }
            }
            catch (AggregateException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            return Result<IReadOnlyList<GrepMatch>>.Ok(results);
        }, ct);
    }

    /// <summary>Matches of one file in line order (at most <paramref name="max"/>), and whether the regex timed out after them.</summary>
    private (List<GrepMatch>? Matches, bool TimedOut) ScanFile(string rel, Regex rx, int max, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TextFileReader.TryRead(Path.Combine(_root.RootPath, rel), MaxFileBytes, out var chars, out var length)) return (null, false);
        try
        {
            List<GrepMatch>? matches = null;
            var rest = chars.AsSpan(0, length);
            var lineNo = 0;
            while (true)
            {
                // Like Split('\n'): text after the last line feed is a line too, even when empty.
                var nl = rest.IndexOf('\n');
                var line = (nl < 0 ? rest : rest[..nl]).TrimEnd('\r');
                lineNo++;
                bool hit;
                try { hit = rx.IsMatch(line); }
                catch (RegexMatchTimeoutException) { return (matches, true); }
                if (hit)
                {
                    (matches ??= []).Add(new GrepMatch(rel, lineNo, line.Length > MaxLineChars ? string.Concat(line[..MaxLineChars], "...") : line.ToString()));
                    if (matches.Count >= max) break;
                }
                if (nl < 0) break;
                rest = rest[(nl + 1)..];
            }
            return (matches, false);
        }
        finally { ArrayPool<char>.Shared.Return(chars); }
    }
}

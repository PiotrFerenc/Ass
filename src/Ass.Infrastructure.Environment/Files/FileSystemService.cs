using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

internal sealed partial class FileSystemService : IFileSystem
{
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int DefaultMaxLines = 2000;
    private const int MaxLineChars = 2000;
    private const long MaxCachedDiffChars = 4_000_000;

    private readonly WorkspaceRoot _root;

    /// <summary>The last diff computed, so that applying an edit right after previewing it does not compute the same diff again.</summary>
    private sealed record CachedDiff(string Rel, string Old, string New, FileDiff Diff);
    private CachedDiff? _lastDiff;

    public FileSystemService(WorkspaceRoot root) => _root = root;

    private sealed record TextFile(string Text, Encoding Encoding, string? EncodingName, bool Crlf);

    // ---- helpers -------------------------------------------------------------------------

    private static Result<TextFile> Decode(byte[] bytes, string displayPath)
    {
        if (TextEncoding.Decode(bytes) is not { } decoded) return Result<TextFile>.Fail("file.binary", $"'{displayPath}' looks like a binary file or has an unknown encoding.");
        var text = decoded.Text;
        var lf = text.AsSpan().Count('\n');
        var crlfCount = lf == 0 ? 0 : text.AsSpan().Count("\r\n");
        var crlf = lf > 0 && crlfCount > lf / 2;
        return new TextFile(crlfCount == 0 ? text : text.Replace("\r\n", "\n"), decoded.Encoding, decoded.Name, crlf);
    }

    private async Task<Result<(string Abs, TextFile File)>> LoadAsync(string abs, string display, CancellationToken ct)
    {
        if (Directory.Exists(abs)) return Result<(string, TextFile)>.Fail("file.is_directory", $"'{display}' is a directory.");
        if (!File.Exists(abs)) return Result<(string, TextFile)>.Fail("file.not_found", $"'{display}' does not exist.");
        byte[] bytes;
        try
        {
            var info = new FileInfo(abs);
            if (info.Length > MaxFileBytes) return Result<(string, TextFile)>.Fail("file.too_large", $"'{display}' exceeds {MaxFileBytes / 1024 / 1024} MB.");
            if (TextFileReader.IsSpecial(info)) return Result<(string, TextFile)>.Fail("file.not_regular", $"'{display}' is a pipe, socket or device, not a regular file.");
            bytes = info.Length == 0 ? [] : await File.ReadAllBytesAsync(abs, ct);
        }
        catch (UnauthorizedAccessException) { return Result<(string, TextFile)>.Fail("file.read_failed", $"No permission to read '{display}'."); }
        catch (IOException ex) { return Result<(string, TextFile)>.Fail("file.read_failed", $"Cannot read '{display}': {ex.Message}"); }
        var decoded = Decode(bytes, display);
        return decoded.IsFailure ? Result<(string, TextFile)>.Fail(decoded.Error!) : (abs, decoded.Value);
    }

    /// <summary>The bytes to write: the encoding, byte order mark and line ends of the existing file; UTF-8 and '\n' for a new one.</summary>
    private static Result<byte[]> Encode(string rel, string normalisedText, TextFile? existing) =>
        TextEncoding.Encode(rel, existing is { Crlf: true } ? normalisedText.Replace("\n", "\r\n") : normalisedText, existing?.Encoding ?? NewFileEncoding);

    private static readonly UTF8Encoding NewFileEncoding = new(false);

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
                if (line.Length > MaxLineChars) sb.Append(line[..MaxLineChars]).Append($"... [line cut: {line.Length - MaxLineChars} more characters]");
                else sb.Append(line);
            }
            count++;
            if (nl < 0) break;
            rest = rest[(nl + 1)..];
        }
        var truncated = start + take < count;
        return new FileContent(rel, sb.ToString(), count, truncated, loaded.Value.File.EncodingName);
    }

    public Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct)
    {
        var r = _root.Resolve(path);
        if (r.IsFailure) return Task.FromResult(Result<PathKind>.Fail(r.Error!));
        var kind = Directory.Exists(r.Value) ? PathKind.Directory : File.Exists(r.Value) ? PathKind.File : PathKind.Missing;
        return Task.FromResult(Result<PathKind>.Ok(kind));
    }

    // ---- write ---------------------------------------------------------------------------

    private async Task<Result<(string Abs, string Rel, string? Old, byte[] Final)>> PrepareWriteAsync(string path, string newText, CancellationToken ct)
    {
        var r = _root.ResolveForWrite(path);
        if (r.IsFailure) return Result<(string, string, string?, byte[])>.Fail(r.Error!);
        var rel = _root.ToRelative(r.Value);
        if (Directory.Exists(r.Value)) return Result<(string, string, string?, byte[])>.Fail("file.is_directory", $"'{rel}' is a directory.");
        TextFile? existing = null;
        if (File.Exists(r.Value))
        {
            var loaded = await LoadAsync(r.Value, rel, ct);
            if (loaded.IsFailure) return Result<(string, string, string?, byte[])>.Fail(loaded.Error!);
            existing = loaded.Value.File;
        }
        var final = Encode(rel, newText.Replace("\r\n", "\n"), existing);
        return final.IsFailure ? Result<(string, string, string?, byte[])>.Fail(final.Error!) : (r.Value, rel, existing?.Text, final.Value);
    }

    public async Task<Result<FileDiff>> PreviewWriteAsync(string path, string newText, CancellationToken ct)
    {
        var p = await PrepareWriteAsync(path, newText, ct);
        if (p.IsFailure) return Result<FileDiff>.Fail(p.Error!);
        var (_, rel, old, _) = p.Value;
        var (diff, add, rem) = UnifiedDiff.Create(rel, old, newText.Replace("\r\n", "\n"));
        return new FileDiff(rel, diff, add, rem);
    }

    public async Task<Result> WriteAsync(string path, string text, CancellationToken ct)
    {
        var p = await PrepareWriteAsync(path, text, ct);
        if (p.IsFailure) return Result.Fail(p.Error!);
        var (abs, _, _, final) = p.Value;
        return await WriteAtomicAsync(abs, final, ct);
    }

    private static async Task<Result> WriteAtomicAsync(string abs, byte[] payload, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(abs)!;
        string? temp = null;
        try
        {
            Directory.CreateDirectory(dir);
            temp = Path.Combine(dir, $".ass-{Guid.NewGuid():N}.tmp");
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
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

    private async Task<Result<(string Abs, string Rel, string Old, string New, byte[] Final)>> ComputeEditAsync(
        string path, string oldText, string newText, bool replaceAll, CancellationToken ct)
    {
        var r = _root.ResolveForWrite(path);
        if (r.IsFailure) return Result<(string, string, string, string, byte[])>.Fail(r.Error!);
        var rel = _root.ToRelative(r.Value);
        var loaded = await LoadAsync(r.Value, rel, ct);
        if (loaded.IsFailure) return Result<(string, string, string, string, byte[])>.Fail(loaded.Error!);
        var file = loaded.Value.File;
        var updated = Replace(rel, file.Text, oldText, newText, replaceAll, before: file.Text);
        if (updated.IsFailure) return Result<(string, string, string, string, byte[])>.Fail(updated.Error!);
        var final = Encode(rel, updated.Value, file);
        return final.IsFailure ? Result<(string, string, string, string, byte[])>.Fail(final.Error!) : (r.Value, rel, file.Text, updated.Value, final.Value);
    }

    /// <summary>The text (with '\n' line ends) after one edit, or why the edit does not apply. <paramref name="before"/> is the text before all edits of the call.</summary>
    private static Result<string> Replace(string rel, string text, string oldText, string newText, bool replaceAll, string before)
    {
        if (string.IsNullOrEmpty(oldText)) return Result<string>.Fail("edit.invalid", "oldText must not be empty.");
        if (oldText == newText) return Result<string>.Fail("edit.invalid", "oldText and newText are identical.");
        var needle = oldText.Replace("\r\n", "\n");
        var replacement = newText.Replace("\r\n", "\n");
        var count = 0;
        for (var idx = text.IndexOf(needle, StringComparison.Ordinal); idx >= 0; idx = text.IndexOf(needle, idx + needle.Length, StringComparison.Ordinal)) count++;
        if (count == 0) return Result<string>.Fail("edit.not_found", EditMismatch.Describe(rel, text, needle, before));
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
        var (abs, rel, old, updated, final) = e.Value;
        var w = await WriteAtomicAsync(abs, final, ct);
        if (w.IsFailure) return Result<FileDiff>.Fail(w.Error!);
        var result = DiffOf(rel, old, updated);
        _lastDiff = null; // the file has changed: the same edit cannot be previewed again
        return result;
    }

    private const int MaxRefusals = 20;
    private const int MaxRefusalDetailChars = 5_000;

    private sealed class PendingEdit(string abs, string rel, TextFile file)
    {
        public string Abs => abs;
        public string Rel => rel;
        public TextFile File => file;
        public string Text { get; set; } = file.Text;
        public byte[] Final { get; set; } = [];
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
                var updated = Replace(rel, edited.Text, edits[i].OldText, edits[i].NewText, edits[i].ReplaceAll, before: edited.File.Text);
                if (updated.IsFailure) { errors[i] = updated.Error; continue; }
                // Encoded after every edit, so that the error names the one that brings in a character the encoding lacks.
                var final = Encode(rel, updated.Value, edited.File);
                if (final.IsFailure) errors[i] = final.Error; else (edited.Text, edited.Final) = (updated.Value, final.Value);
            }
            return edited;
        }, ct);

        // The first refusals show the lines of the file, the rest only say what is wrong.
        var details = 0;
        string Message(string message) => !message.Contains('\n') || (details += message.Length) <= MaxRefusalDetailChars ? message : message[..message.IndexOf('\n')];
        var refusals = errors.Select((e, i) => e is null ? null : $"\n  edit {i + 1}: [{e.Code}] {Message(e.Message)}").OfType<string>().ToList();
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
            var w = await WriteAtomicAsync(f.Abs, f.Final, CancellationToken.None);
            return w.IsFailure ? w.Error : null;
        });
        if (Bounded.Failure(errors, files.Select(f => f.Rel).ToList()) is { } failure) return Result<IReadOnlyList<FileDiff>>.Fail(failure);
        _lastDiff = null;
        return Result<IReadOnlyList<FileDiff>>.Ok(diffs);
    }

    // ---- glob ----------------------------------------------------------------------------

    /// <summary>
    /// Brings one pattern (without brace lists) into the form the regex is made of: relative to the root, a directory standing for everything in it.
    /// </summary>
    private string NormalizeFileGlob(string pattern)
    {
        pattern = WithoutRoot(pattern).TrimStart('/');
        while (pattern.StartsWith("./")) pattern = pattern[2..].TrimStart('/');
        if (pattern is "" or ".") return "**";
        if (pattern.EndsWith('/')) return pattern + "**";
        if (GlobPattern.IsLiteral(pattern) && Directory.Exists(Path.Combine(_root.RootPath, pattern))) return pattern + "/**";
        if (!pattern.Contains('/')) pattern = "**/" + pattern; // bare names match at any depth
        return pattern;
    }

    /// <summary>An absolute path inside the workspace as a path below its root; everything else unchanged.</summary>
    private string WithoutRoot(string pattern)
    {
        var root = _root.RootPath.Replace('\\', '/').TrimEnd('/');
        return pattern.StartsWith(root, GlobIgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && (pattern.Length == root.Length || pattern[root.Length] == '/') ? pattern[root.Length..] : pattern;
    }

    private static bool GlobIgnoresCase => OperatingSystem.IsWindows();

    /// <summary>Compiles a file glob and returns the literal directories it starts with, so the walk can be limited to that subtree.</summary>
    private Result<(Regex Regex, IReadOnlyList<string> Prefix)> CompileFileGlob(string glob)
    {
        try
        {
            // The root goes first: its own name may contain braces.
            var patterns = GlobPattern.ExpandBraces(WithoutRoot(glob.Replace('\\', '/')));
            if (patterns.Any(p => p.Split('/').Contains(".."))) return Result<(Regex, IReadOnlyList<string>)>.Fail("path.outside_root", "Glob patterns must not contain '..' as a directory.");
            patterns = patterns.Select(NormalizeFileGlob).ToList();
            // Only the directories that all alternatives share limit the walk.
            var prefix = patterns.Select(GlobPattern.LiteralDirectoryPrefix)
                .Aggregate((a, b) => a.Zip(b).TakeWhile(x => x.First == x.Second).Select(x => x.First).ToList());
            return (GlobPattern.Compile(patterns, ignoreCase: GlobIgnoresCase), prefix);
        }
        catch (ArgumentException ex) { return Result<(Regex, IReadOnlyList<string>)>.Fail("glob.invalid", ex.Message); }
    }

    public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("glob.invalid", "Pattern is empty."));
        var compiled = CompileFileGlob(pattern);
        if (compiled.IsFailure) return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail(compiled.Error!));
        var (rx, prefix) = compiled.Value;

        return Task.Run(() =>
        {
            var list = new List<GlobMatch>();
            foreach (var rel in WorkspaceWalker.EnumerateFiles(_root.RootPath, ct, directoryPrefix: prefix, prefixIgnoreCase: GlobIgnoresCase))
            {
                if (rx.IsMatch(rel)) list.Add(new GlobMatch(rel));
            }
            return Result<IReadOnlyList<GlobMatch>>.Ok(list);
        }, ct);
    }
}

using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

internal sealed class FileSystemService : IFileSystem
{
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int DefaultMaxLines = 2000;
    private const int MaxGlobResults = 1000;
    private const int MaxLineChars = 2000;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly WorkspaceRoot _root;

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
        try { text = new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)); }
        catch (DecoderFallbackException) { return Result<TextFile>.Fail("file.binary", $"'{displayPath}' is not valid UTF-8."); }
        var crlf = text.Count(c => c == '\n') > 0 && text.Split("\r\n").Length - 1 > (text.Count(c => c == '\n') / 2);
        return new TextFile(text.Replace("\r\n", "\n"), bom, crlf, text.EndsWith('\n'));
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

        var lines = loaded.Value.File.Text.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var start = Math.Max(1, offsetLine ?? 1) - 1;
        var take = Math.Max(1, maxLines ?? DefaultMaxLines);
        var slice = lines.Skip(start).Take(take).Select(l => l.Length > MaxLineChars ? l[..MaxLineChars] + "..." : l);
        var truncated = start + take < lines.Count;
        return new FileContent(rel, string.Join('\n', slice), lines.Count, truncated);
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
        if (string.IsNullOrEmpty(oldText)) return Result<(string, string, string, string, TextFile)>.Fail("edit.invalid", "oldText must not be empty.");
        if (oldText == newText) return Result<(string, string, string, string, TextFile)>.Fail("edit.invalid", "oldText and newText are identical.");
        var loaded = await LoadAsync(r.Value, rel, ct);
        if (loaded.IsFailure) return Result<(string, string, string, string, TextFile)>.Fail(loaded.Error!);
        var file = loaded.Value.File;

        var needle = oldText.Replace("\r\n", "\n");
        var replacement = newText.Replace("\r\n", "\n");
        var count = 0;
        for (var idx = file.Text.IndexOf(needle, StringComparison.Ordinal); idx >= 0; idx = file.Text.IndexOf(needle, idx + needle.Length, StringComparison.Ordinal)) count++;
        if (count == 0) return Result<(string, string, string, string, TextFile)>.Fail("edit.not_found", $"oldText was not found in '{rel}'.");
        if (count > 1 && !replaceAll)
            return Result<(string, string, string, string, TextFile)>.Fail("edit.ambiguous", $"oldText occurs {count} times in '{rel}'; add context to make it unique or set replaceAll.");

        var updated = replaceAll ? file.Text.Replace(needle, replacement, StringComparison.Ordinal) : ReplaceFirst(file.Text, needle, replacement);
        return (r.Value, rel, file.Text, updated, file);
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
        var (diff, add, rem) = UnifiedDiff.Create(rel, old, updated);
        return new FileDiff(rel, diff, add, rem);
    }

    public async Task<Result<FileDiff>> EditAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct)
    {
        var e = await ComputeEditAsync(path, oldText, newText, replaceAll, ct);
        if (e.IsFailure) return Result<FileDiff>.Fail(e.Error!);
        var (abs, rel, old, updated, file) = e.Value;
        var w = await WriteAtomicAsync(abs, Encode(updated, file.Crlf), file.Bom, ct);
        if (w.IsFailure) return Result<FileDiff>.Fail(w.Error!);
        var (diff, add, rem) = UnifiedDiff.Create(rel, old, updated);
        return new FileDiff(rel, diff, add, rem);
    }

    // ---- glob / grep ---------------------------------------------------------------------

    private static Regex CompileFileGlob(string pattern)
    {
        pattern = pattern.Replace('\\', '/').TrimStart('/');
        if (pattern.StartsWith("./")) pattern = pattern[2..];
        if (!pattern.Contains('/')) pattern = "**/" + pattern; // bare names match at any depth
        return GlobPattern.Compile(pattern, ignoreCase: OperatingSystem.IsWindows());
    }

    public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("glob.invalid", "Pattern is empty."));
        if (pattern.Contains("..")) return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("path.outside_root", "Glob patterns must not contain '..'."));
        Regex rx;
        try { rx = CompileFileGlob(pattern); }
        catch (ArgumentException ex) { return Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Fail("glob.invalid", ex.Message)); }

        return Task.Run(() =>
        {
            var list = new List<GlobMatch>();
            foreach (var rel in WorkspaceWalker.EnumerateFiles(_root.RootPath, ct))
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
            rx = new Regex(options.Pattern, RegexOptions.CultureInvariant | (options.IgnoreCase ? RegexOptions.IgnoreCase : 0), TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex) { return Task.FromResult(Result<IReadOnlyList<GrepMatch>>.Fail("grep.invalid_pattern", ex.Message)); }

        Regex? fileFilter = null;
        if (!string.IsNullOrWhiteSpace(options.Glob))
        {
            if (options.Glob.Contains("..")) return Task.FromResult(Result<IReadOnlyList<GrepMatch>>.Fail("path.outside_root", "Glob must not contain '..'."));
            try { fileFilter = CompileFileGlob(options.Glob); }
            catch (ArgumentException ex) { return Task.FromResult(Result<IReadOnlyList<GrepMatch>>.Fail("glob.invalid", ex.Message)); }
        }
        var max = Math.Clamp(options.MaxResults, 1, 5000);

        return Task.Run(() =>
        {
            var results = new List<GrepMatch>();
            foreach (var rel in WorkspaceWalker.EnumerateFiles(_root.RootPath, ct))
            {
                if (fileFilter is not null && !fileFilter.IsMatch(rel)) continue;
                var abs = Path.Combine(_root.RootPath, rel);
                byte[] bytes;
                try
                {
                    if (new FileInfo(abs).Length > MaxFileBytes) continue;
                    bytes = File.ReadAllBytes(abs);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (LooksBinary(bytes)) continue;
                var text = Encoding.UTF8.GetString(bytes);
                var lineNo = 0;
                foreach (var line in text.Split('\n'))
                {
                    lineNo++;
                    var l = line.TrimEnd('\r');
                    try
                    {
                        if (!rx.IsMatch(l)) continue;
                    }
                    catch (RegexMatchTimeoutException) { return Result<IReadOnlyList<GrepMatch>>.Fail("grep.timeout", "Regex evaluation timed out."); }
                    results.Add(new GrepMatch(rel, lineNo, l.Length > MaxLineChars ? l[..MaxLineChars] + "..." : l));
                    if (results.Count >= max) return Result<IReadOnlyList<GrepMatch>>.Ok(results);
                }
                ct.ThrowIfCancellationRequested();
            }
            return Result<IReadOnlyList<GrepMatch>>.Ok(results);
        }, ct);
    }
}

using System.Text;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Agent.Tools;

/// <summary>Formats Application results as bounded, model-friendly plain text. Line/column numbers are always 1-based.</summary>
internal static partial class ToolOutput
{
    public const int MaxChars = 12_000;
    public const int MaxListLines = 500;
    private const string TruncatedSymbolKind = "truncated";   // mirrors Ass.Infrastructure.Roslyn.TruncationMarker.Kind
    private const string TruncatedDiagnosticId = "ASS-TRUNCATED";
    private const string SingleTargetDiagnosticId = "ASS-SINGLE-TARGET";   // mirrors RoslynDiagnosticsService.SingleTargetNoteId

    public static string Error(Error error) => $"ERROR [{error.Code}]: {error.Message}";

    /// <summary>Caps the text at <paramref name="max"/> characters (keeps the head) and tells the model how much was cut and how to get it.</summary>
    public static string Bound(string text, int max = MaxChars, string? hint = null)
    {
        if (text.Length <= max) return text;
        return text[..max] + $"\n[output truncated: {text.Length - max} more characters omitted{(hint is null ? "" : "; " + hint)}]";
    }

    /// <summary>Like <see cref="Bound"/> but keeps the head AND the tail (cut on line boundaries), which suits command output where the end holds the result.</summary>
    public static string BoundHeadTail(string text, int max = MaxChars, string? hint = null)
    {
        if (text.Length <= max) return text;
        var headMax = max / 3;
        var tailMax = max - headMax;
        var headEnd = text.LastIndexOf('\n', headMax);
        if (headEnd <= 0) headEnd = headMax;
        var tailStart = text.IndexOf('\n', text.Length - tailMax);
        tailStart = tailStart < 0 ? text.Length - tailMax : tailStart + 1;
        if (tailStart <= headEnd) return Bound(text, max, hint);
        var omitted = text[headEnd..tailStart];
        var omittedLines = omitted.Count(c => c == '\n');
        return text[..headEnd] + $"\n[output truncated: {omittedLines} line(s) / {omitted.Length} characters omitted from the middle{(hint is null ? "" : "; " + hint)}]\n" + text[tailStart..];
    }

    /// <summary>Collapses runs of identical consecutive lines into one line with a count, e.g. "warning X (x12)".</summary>
    public static string CollapseRepeats(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Length;)
        {
            var j = i + 1;
            while (j < lines.Length && lines[j].TrimEnd() == lines[i].TrimEnd() && lines[i].Trim().Length > 0) j++;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(lines[i].TrimEnd());
            if (j - i > 1) sb.Append($" (x{j - i})");
            i = j;
        }
        return sb.ToString();
    }

    public static string Lines(IEnumerable<string> lines, string empty, string? hint = null)
    {
        var sb = new StringBuilder();
        var n = 0;
        var more = 0;
        foreach (var line in lines)
        {
            if (n >= MaxListLines) { more++; continue; }
            sb.AppendLine(line);
            n++;
        }
        if (n == 0) return empty;
        if (more > 0) sb.AppendLine($"[results truncated: {more} more entries omitted{(hint is null ? "" : "; " + hint)}]");
        return Bound(sb.ToString().TrimEnd(), hint: hint);
    }

    public static string Location(SourceLocation? l) => l is null ? "(no source location)" : $"{l.Path}:{l.Line}:{l.Column}";

    /// <summary>
    /// Numbered lines of a file range. The text is cut on a line boundary to fit <paramref name="max"/> characters and, whenever the
    /// file continues past what is shown, ends with the exact offset to continue from (the hint is never cut off).
    /// </summary>
    public static string File(FileContent f, int? offsetLine, int max = MaxChars, Func<FileContent, string>? header = null)
    {
        var start = offsetLine is > 0 ? offsetLine.Value : 1;
        var lines = f.Text.Split('\n');
        // An empty last element is a blank line of the file, unless the file ends before it.
        if (lines[^1].Length == 0 && start + lines.Length - 1 > f.TotalLines) lines = lines[..^1];
        var sb = new StringBuilder();
        sb.Append(header?.Invoke(f) ?? $"{f.Path} ({f.TotalLines} lines total{EncodingNote(f)}; line numbers are 1-based and not part of the file)");
        if (lines.Length == 0)
            return sb.Append(f.TotalLines == 0 ? "\n[the file is empty]" : $"\n[offset_line={start} is past the end of the file]").ToString();
        var budget = max - FileHintReserve;
        var shown = 0;
        var cutLine = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var number = (start + i).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var line = lines[i].TrimEnd('\r');
            var cost = 1 + number.Length + 1 + line.Length;
            if (sb.Length + cost > budget)
            {
                if (shown > 0) break;
                // A single line longer than the whole budget: show its beginning so the read always makes progress.
                var room = Math.Max(0, budget - sb.Length - number.Length - 2);
                sb.Append('\n').Append(number).Append('\t').Append(line, 0, Math.Min(room, line.Length));
                shown = 1; cutLine = true;
                break;
            }
            sb.Append('\n').Append(number).Append('\t').Append(line);
            shown++;
        }
        var last = start + shown - 1;
        if (cutLine) sb.Append($"\n[line {last} is longer than the output limit and was cut]");
        var more = shown < lines.Length || f.Truncated;
        if (more && shown > 0) sb.Append($"\n[showing lines {start}-{last} of {f.TotalLines}; continue with offset_line={last + 1}]");
        return sb.ToString();
    }

    /// <summary>Said because it limits the characters an edit may use, and because a code page is a guess.</summary>
    private static string EncodingNote(FileContent f) => f.Encoding is null ? "" : $"; encoding {f.Encoding}";

    private const int FileHintReserve = 200;

    public static string Diff(FileDiff d) => $"{d.Path} (+{d.Added} -{d.Removed})\n{d.UnifiedDiff}";

    /// <summary>Maximum size of the diff echoed back by edit_file with replace_all (the model did not see where the other occurrences are).</summary>
    public const int MaxEditDiffChars = 1_500;

    /// <summary>
    /// Result of edit_file. The call already carries old_text and new_text, so the diff is not repeated: only the path, the line counts and
    /// the changed line ranges (in the new file). With replace_all a bounded diff is kept because the occurrences were not chosen by the model.
    /// </summary>
    public static string Edited(FileDiff d, bool replaceAll)
    {
        var summary = $"Edited {EditSummary(d)}.";
        return replaceAll && d.UnifiedDiff.Length > 0
            ? summary + "\n" + Bound(d.UnifiedDiff, MaxEditDiffChars, "read the file to see the rest")
            : summary;
    }

    /// <summary>Result of edit_files: one line per file, and one bounded diff over all files when an edit used replace_all.</summary>
    public static string EditedFiles(IReadOnlyList<FileDiff> files, int edits, bool replaceAll)
    {
        var text = $"Edited {files.Count} {(files.Count == 1 ? "file" : "files")} with {edits} {(edits == 1 ? "edit" : "edits")}:" + string.Concat(files.Select(d => $"\n  {EditSummary(d)}"));
        return replaceAll ? text + "\n" + Bound(EditsPreview(files), MaxEditDiffChars, "read the files to see the rest") : text;
    }

    /// <summary>The approval prompt of edit_files: the diffs of all files, uncut, so that no edit is approved unseen (the prompt folds long diffs).</summary>
    public static string EditsPreview(IReadOnlyList<FileDiff> files) => string.Join("\n", files.Select(d => d.UnifiedDiff.TrimEnd('\n')));

    /// <summary>"path (+added -removed), lines a-b", the ranges in the new file.</summary>
    private static string EditSummary(FileDiff d)
    {
        var ranges = HunkRanges(d.UnifiedDiff);
        var where = ranges.Count == 0 ? "" : $", {(ranges.Count == 1 ? "lines" : $"{ranges.Count} places, lines")} {string.Join(", ", ranges.Take(MaxEditRanges))}{(ranges.Count > MaxEditRanges ? ", ..." : "")}";
        return $"{d.Path} (+{d.Added} -{d.Removed}){where}";
    }

    private const int MaxEditRanges = 12;

    /// <summary>The "+start,count" side of every "@@ -a,b +c,d @@" hunk header as "c-(c+d-1)" ranges.</summary>
    internal static IReadOnlyList<string> HunkRanges(string unifiedDiff)
    {
        var ranges = new List<string>();
        foreach (var raw in unifiedDiff.Split('\n'))
        {
            if (!raw.StartsWith("@@ ", StringComparison.Ordinal)) continue;
            var plus = raw.IndexOf('+', 3);
            if (plus < 0) continue;
            var end = raw.IndexOf(' ', plus);
            var spec = (end < 0 ? raw[(plus + 1)..] : raw[(plus + 1)..end]).Split(',');
            if (!int.TryParse(spec[0], out var from)) continue;
            var count = spec.Length > 1 && int.TryParse(spec[1], out var c) ? c : 1;
            ranges.Add(count <= 1 ? from.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{from}-{from + count - 1}");
        }
        return ranges;
    }

    /// <summary>Added/removed line counts of a unified diff (headers excluded).</summary>
    internal static (int Added, int Removed) DiffStat(string unifiedDiff)
    {
        int added = 0, removed = 0;
        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)) continue;
            if (line.StartsWith('+')) added++;
            else if (line.StartsWith('-')) removed++;
        }
        return (added, removed);
    }

    public static string Symbols(IReadOnlyList<SymbolInfo> symbols) => Lines(symbols.Select(Symbol), "No symbols found.");

    public static string Symbol(SymbolInfo s) =>
        s.Kind == TruncatedSymbolKind
            ? $"Note: results truncated. {s.Signature}"
            : $"{s.Kind} {s.Name}{(string.IsNullOrEmpty(s.ContainingSymbol) ? "" : " in " + s.ContainingSymbol)} at {Location(s.Location)}"
              + (string.IsNullOrEmpty(s.Signature) ? "" : $"\n    {s.Signature}");

    public static string Outline(IReadOnlyList<OutlineNode> nodes)
    {
        var lines = new List<string>();
        void Walk(OutlineNode n, int depth)
        {
            lines.Add($"{new string(' ', depth * 2)}{n.Kind} {n.Name} (line {n.Line})");
            foreach (var c in n.Children) Walk(c, depth + 1);
        }
        foreach (var n in nodes) Walk(n, 0);
        return Lines(lines, "No declarations found.");
    }

    public static string Diagnostics(IReadOnlyList<DiagnosticInfo> items) => Lines(items.Select(d =>
        d.Id == TruncatedDiagnosticId
            ? $"Note: results truncated. {d.Message}"
            : d.Id == SingleTargetDiagnosticId ? $"Note: {d.Message}"
            : $"{d.Severity} {d.Id} {Location(d.Location)}: {d.Message}"), "No diagnostics.");

    public static string Preview(RefactoringPreview p)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Preview id: {p.PreviewId}");
        sb.AppendLine(p.Description);
        sb.AppendLine($"Files affected: {p.Diffs.Count}");
        foreach (var d in p.Diffs) sb.AppendLine().AppendLine(Diff(d));
        sb.AppendLine().Append("Nothing has been written yet. To write the change call apply_refactoring (or apply_syntax_edit for member edits) with this preview id (the user must approve).");
        return Bound(sb.ToString());
    }

    /// <summary>Start of the result of every apply tool that writes a stored preview; the workspace-relative paths follow, separated by ", ".</summary>
    internal const string AppliedPrefix = "Applied. Changed files: ";

    /// <summary>
    /// Result of apply_refactoring, apply_syntax_edit and apply_project_edit. One line on purpose: <see cref="Runtime.HistoryPruner"/> reads
    /// the written files back from it (the call itself only carries a preview id), so the shape must stay "prefix + paths".
    /// </summary>
    public static string Applied(AppliedRefactoring a) => AppliedPrefix + string.Join(", ", a.ChangedFiles);

    /// <summary>The approval prompt of an apply tool: all diffs, uncut, so that no change is approved unseen (the prompt folds long diffs).</summary>
    public static string PreviewDiffText(RefactoringPreview p) => string.Join("\n\n", p.Diffs.Select(Diff));
}

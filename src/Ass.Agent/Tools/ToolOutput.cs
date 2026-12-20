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

    public static string File(FileContent f, int? offsetLine)
    {
        var start = offsetLine ?? 1;
        var lines = f.Text.Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0) lines = lines[..^1];
        var sb = new StringBuilder();
        sb.AppendLine($"{f.Path} ({f.TotalLines} lines total; line numbers are 1-based and not part of the file)");
        for (var i = 0; i < lines.Length; i++) sb.Append(start + i).Append('\t').AppendLine(lines[i].TrimEnd('\r'));
        if (f.Truncated) sb.AppendLine($"[results truncated: file has {f.TotalLines} lines; read more with offset_line and max_lines]");
        return Bound(sb.ToString().TrimEnd('\r', '\n'));
    }

    public static string Diff(FileDiff d) => $"{d.Path} (+{d.Added} -{d.Removed})\n{d.UnifiedDiff}";

    public static string Symbols(IReadOnlyList<SymbolInfo> symbols) => Lines(symbols.Select(Symbol), "No symbols found.");

    public static string Symbol(SymbolInfo s) =>
        s.Kind == TruncatedSymbolKind
            ? $"Note: results truncated. {s.Signature}"
            : $"{s.Kind} {s.Name}{(string.IsNullOrEmpty(s.ContainingSymbol) ? "" : " in " + s.ContainingSymbol)} at {Location(s.Location)}"
              + (string.IsNullOrEmpty(s.Signature) ? "" : $"\n    {s.Signature}");

    public static string References(IReadOnlyList<ReferenceInfo> refs) => Lines(refs.Select(r =>
        string.IsNullOrEmpty(r.Location.Path)
            ? $"Note: results truncated. {r.LineText}"
            : $"{Location(r.Location)}: {r.LineText.Trim()}"), "No references found.");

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

    public static string PreviewDiffText(RefactoringPreview p) => Bound(string.Join("\n\n", p.Diffs.Select(Diff)));
}

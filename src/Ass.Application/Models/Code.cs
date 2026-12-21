namespace Ass.Application.Models;

public sealed record SourceLocation(string Path, int Line, int Column, int EndLine, int EndColumn);
public sealed record SymbolInfo(string Name, string Kind, string ContainingSymbol, string? Signature, SourceLocation? Location);
public sealed record ReferenceInfo(SourceLocation Location, string LineText);
/// <summary>A declaration of a file. <paramref name="EndLine"/> is the last line of the declaration (1-based, inclusive); 0 when the source did not say.</summary>
public sealed record OutlineNode(string Name, string Kind, int Line, IReadOnlyList<OutlineNode> Children, int EndLine = 0);
public enum DiagnosticSeverityLevel { Info, Warning, Error }
public sealed record DiagnosticInfo(string Id, DiagnosticSeverityLevel Severity, string Message, SourceLocation? Location);

/// <summary>Symbol reference given by the agent: either file+position or a fully qualified metadata name.</summary>
public sealed record SymbolRef(string? Path, int? Line, int? Column, string? QualifiedName);

/// <summary>Result of a refactoring preview. Nothing is written until Apply(PreviewId).</summary>
public sealed record RefactoringPreview(string PreviewId, string Description, IReadOnlyList<FileDiff> Diffs);
public sealed record AppliedRefactoring(string PreviewId, IReadOnlyList<string> ChangedFiles);

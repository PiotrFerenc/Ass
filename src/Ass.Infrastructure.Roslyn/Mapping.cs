using SymbolInfo = Ass.Application.Models.SymbolInfo;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Roslyn;

/// <summary>Marker entries appended to capped lists so the agent knows output was cut.</summary>
public static class TruncationMarker
{
    public const string Kind = "truncated";
    public static string Message(int shown, int total) => $"Output truncated: showing {shown} of {total} results. Narrow the query.";
}

internal static class Mapping
{
    public const int MaxSymbols = 100;
    public const int MaxReferences = 200;
    public const int MaxDiagnostics = 200;

    public static SourceLocation? ToLocation(Location? location, IWorkspaceRoot root)
    {
        if (location is null || !location.IsInSource) { return null; }
        var span = location.GetLineSpan();
        return new SourceLocation(RelativePath(span.Path, root),
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }

    public static string RelativePath(string path, IWorkspaceRoot root)
    {
        try { return root.ToRelative(path); }
        catch (Exception) { return Path.GetFileName(path); }
    }

    private static readonly SymbolDisplayFormat Sig = SymbolDisplayFormat.CSharpShortErrorMessageFormat
        .AddMemberOptions(SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters);

    public static SymbolInfo ToSymbolInfo(ISymbol s, IWorkspaceRoot root, string? signaturePrefix = null)
    {
        var kind = s is INamedTypeSymbol t ? t.TypeKind.ToString() : s.Kind.ToString();
        var sig = s.ToDisplayString(Sig);
        if (signaturePrefix is not null) { sig = signaturePrefix + ": " + sig; }
        return new SymbolInfo(s.Name, kind, s.ContainingSymbol?.ToDisplayString() ?? "", sig,
            ToLocation(s.Locations.FirstOrDefault(l => l.IsInSource), root));
    }

    public static SymbolInfo TruncatedSymbol(int shown, int total) =>
        new("...", TruncationMarker.Kind, "", TruncationMarker.Message(shown, total), null);

    public static Result<T> FromException<T>(Exception ex) => ex switch
    {
        WorkspaceLoadException w => Result<T>.Fail(w.Error),
        _ => Result<T>.Fail("roslyn.internal", ex.Message)
    };
}

using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace Ass.Infrastructure.Refactoring.Internal;

internal static class MemberEdits
{
    public static async Task<Result<Solution>> ReplaceAsync(Document doc, string? typeName, string memberName, string source, CancellationToken ct)
    {
        var parsed = Parse(source);
        if (parsed.IsFailure) return Result<Solution>.Fail(parsed.Error!);
        var root = await doc.GetSyntaxRootAsync(ct);
        var found = Find(root!, typeName, memberName);
        if (found.IsFailure) return Result<Solution>.Fail(found.Error!);
        var old = found.Value;
        var leading = parsed.Value.GetLeadingTrivia().All(t => t.IsKind(SyntaxKind.WhitespaceTrivia) || t.IsKind(SyntaxKind.EndOfLineTrivia))
            ? old.GetLeadingTrivia() : parsed.Value.GetLeadingTrivia();
        var replacement = parsed.Value.WithLeadingTrivia(leading).WithTrailingTrivia(old.GetTrailingTrivia()).WithAdditionalAnnotations(Formatter.Annotation);
        return await FormatAsync(doc, root!.ReplaceNode(old, replacement), ct);
    }

    public static async Task<Result<Solution>> InsertAsync(Document doc, string typeName, string source, CancellationToken ct)
    {
        var parsed = Parse(source);
        if (parsed.IsFailure) return Result<Solution>.Fail(parsed.Error!);
        var root = await doc.GetSyntaxRootAsync(ct);
        var type = FindType(root!, typeName);
        if (type.IsFailure) return Result<Solution>.Fail(type.Error!);
        var t = type.Value;
        if (t.OpenBraceToken.IsKind(SyntaxKind.None))
            return Result<Solution>.Fail("syntax.unsupported", $"Type '{typeName}' has no body.");
        var member = parsed.Value.WithLeadingTrivia(t.Members.Count > 0 ? SyntaxFactory.TriviaList(SyntaxFactory.ElasticCarriageReturnLineFeed) : SyntaxFactory.TriviaList())
            .WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
            .WithAdditionalAnnotations(Formatter.Annotation);
        return await FormatAsync(doc, root!.ReplaceNode(t, t.AddMembers(member)), ct);
    }

    public static async Task<Result<Solution>> RemoveAsync(Document doc, string? typeName, string memberName, CancellationToken ct)
    {
        var root = await doc.GetSyntaxRootAsync(ct);
        var found = Find(root!, typeName, memberName);
        if (found.IsFailure) return Result<Solution>.Fail(found.Error!);
        var newRoot = root!.RemoveNode(found.Value, SyntaxRemoveOptions.KeepUnbalancedDirectives);
        if (newRoot is null) return Result<Solution>.Fail("syntax.failed", "Removal failed.");
        return doc.WithSyntaxRoot(newRoot).Project.Solution;
    }

    private static async Task<Result<Solution>> FormatAsync(Document doc, SyntaxNode newRoot, CancellationToken ct)
    {
        var formatted = await Formatter.FormatAsync(doc.WithSyntaxRoot(newRoot), Formatter.Annotation, cancellationToken: ct);
        return formatted.Project.Solution;
    }

    private static Result<MemberDeclarationSyntax> Parse(string source)
    {
        var member = SyntaxFactory.ParseMemberDeclaration(source);
        if (member is null || member.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            return Result<MemberDeclarationSyntax>.Fail("syntax.invalid_source", "Member source could not be parsed as a C# member declaration.");
        return member;
    }

    private static Result<TypeDeclarationSyntax> FindType(SyntaxNode root, string typeName)
    {
        var simple = typeName.Split('.').Last();
        var types = root.DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Where(t => t.Identifier.Text == simple && (!typeName.Contains('.') || Qualified(t) .EndsWith(typeName, StringComparison.Ordinal))).ToList();
        if (types.Count == 0) return Result<TypeDeclarationSyntax>.Fail("syntax.type_not_found", $"Type '{typeName}' not found in the file.");
        if (types.Count > 1) return Result<TypeDeclarationSyntax>.Fail("syntax.ambiguous", $"Type '{typeName}' matches {types.Count} declarations; qualify it.");
        return types[0];
    }

    private static string Qualified(TypeDeclarationSyntax t) =>
        string.Join('.', t.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(x => x.Identifier.Text));

    private static Result<MemberDeclarationSyntax> Find(SyntaxNode root, string? typeName, string memberName)
    {
        IEnumerable<MemberDeclarationSyntax> candidates;
        if (typeName is not null)
        {
            var t = FindType(root, typeName);
            if (t.IsFailure) return Result<MemberDeclarationSyntax>.Fail(t.Error!);
            candidates = t.Value.Members;
        }
        else candidates = root.DescendantNodes().OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members);

        string? owner = null;
        var open = memberName.IndexOf('(');
        var name = (open < 0 ? memberName : memberName[..open]).Trim();
        var parameters = open < 0 ? null : ParameterTypes(memberName[(open + 1)..]);
        if (typeName is null && name.Contains('.')) { var i = name.LastIndexOf('.'); owner = name[..i]; name = name[(i + 1)..]; }

        var matches = candidates.Where(m => NamesOf(m).Contains(name) && (parameters is null || HasParameters(m, parameters)) && (owner is null || (m.Parent is TypeDeclarationSyntax p && Qualified(p).EndsWith(owner, StringComparison.Ordinal)))).ToList();
        if (matches.Count == 0) return Result<MemberDeclarationSyntax>.Fail("syntax.member_not_found", $"Member '{memberName}' not found.");
        if (matches.Count > 1) return Result<MemberDeclarationSyntax>.Fail("syntax.ambiguous", $"Member '{memberName}' matches {matches.Count} declarations (overloads or several types); qualify with the type, and pick an overload by its parameter types: '{name}(int, string)'.");
        if (matches[0] is FieldDeclarationSyntax f && f.Declaration.Variables.Count > 1)
            return Result<MemberDeclarationSyntax>.Fail("syntax.unsupported", "Fields declaring several variables are not supported.");
        return matches[0];
    }

    /// <summary>"int, Dictionary&lt;string, int&gt;)" as its parts without white space; commas inside brackets do not separate.</summary>
    private static List<string> ParameterTypes(string list)
    {
        var parts = new List<string>();
        var part = new System.Text.StringBuilder();
        var depth = 0;
        foreach (var c in list)
        {
            if (c == ')' && depth == 0) break;
            if (c is '<' or '(' or '[') depth++;
            else if (c is '>' or ')' or ']') depth--;
            if (c == ',' && depth == 0) { parts.Add(part.ToString()); part.Clear(); }
            else if (!char.IsWhiteSpace(c)) part.Append(c);
        }
        if (part.Length > 0 || parts.Count > 0) parts.Add(part.ToString());
        return parts;
    }

    /// <summary>Compares the types as they are written in the file; modifiers such as ref may be given or left out.</summary>
    private static bool HasParameters(MemberDeclarationSyntax member, List<string> types)
    {
        if (member is not BaseMethodDeclarationSyntax { ParameterList.Parameters: var declared } || declared.Count != types.Count) return false;
        for (var i = 0; i < types.Count; i++)
        {
            var type = string.Concat((declared[i].Type?.ToString() ?? "").Where(c => !char.IsWhiteSpace(c)));
            if (types[i] != type && types[i] != string.Concat(declared[i].Modifiers.Select(m => m.Text)) + type) return false;
        }
        return true;
    }

    private static IEnumerable<string> NamesOf(MemberDeclarationSyntax m) => m switch
    {
        MethodDeclarationSyntax x => [x.Identifier.Text],
        PropertyDeclarationSyntax x => [x.Identifier.Text],
        ConstructorDeclarationSyntax x => [x.Identifier.Text],
        FieldDeclarationSyntax x => x.Declaration.Variables.Select(v => v.Identifier.Text),
        EventFieldDeclarationSyntax x => x.Declaration.Variables.Select(v => v.Identifier.Text),
        EventDeclarationSyntax x => [x.Identifier.Text],
        BaseTypeDeclarationSyntax x => [x.Identifier.Text],
        DelegateDeclarationSyntax x => [x.Identifier.Text],
        _ => []
    };
}

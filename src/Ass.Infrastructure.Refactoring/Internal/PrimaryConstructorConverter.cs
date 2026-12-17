using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>
/// C# 12 primary constructor conversion. Limits: a class with exactly one instance constructor (public, no attributes or doc comments,
/// no ': this(...)') whose body only contains 'member = parameter;' assignments to its own fields/auto-properties. The assigned members are
/// kept and initialised from the parameters, so no reference rewriting is needed. The result is compiled and rejected on new errors.
/// </summary>
internal static class PrimaryConstructorConverter
{
    public static async Task<Result<Solution>> RunAsync(OperationContext ctx, SymbolRef typeRef, CancellationToken ct)
    {
        var target = await GeneratorSupport.ResolveTypeAsync(ctx, typeRef, allowStruct: false, ct);
        if (target.IsFailure) return Result<Solution>.Fail(target.Error!);
        var (type, decl, doc) = target.Value;
        var fail = (string msg) => Result<Solution>.Fail("refactoring.unsupported", msg);

        if (((CSharpParseOptions)decl.SyntaxTree.Options).LanguageVersion.MapSpecifiedToEffectiveVersion() < LanguageVersion.CSharp12)
            return fail("Primary constructors need C# 12 or newer; this project uses an older language version.");
        if (decl.ParameterList is not null) return fail($"'{type.Name}' already has a primary constructor.");

        var ctors = decl.Members.OfType<ConstructorDeclarationSyntax>().Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList();
        if (ctors.Count == 0) return fail($"'{type.Name}' has no explicit instance constructor.");
        if (ctors.Count > 1) return fail($"'{type.Name}' has {ctors.Count} constructors; only a single constructor can be converted.");
        var ctor = ctors[0];
        var visible = ctor.Modifiers.Any(SyntaxKind.PublicKeyword) || (type.IsAbstract && ctor.Modifiers.Any(SyntaxKind.ProtectedKeyword) && !ctor.Modifiers.Any(SyntaxKind.InternalKeyword));
        if (!visible) return fail("The constructor is not public; a primary constructor is always public, so converting would change accessibility.");
        if (ctor.AttributeLists.Count > 0) return fail("The constructor has attributes, which cannot be moved to a primary constructor.");
        if (ctor.GetLeadingTrivia().Any(t => t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)))
            return fail("The constructor has an XML documentation comment; move it manually to avoid losing it.");
        if (ctor.Body is null) return fail("The constructor has no block body.");
        if (ctor.Initializer is { } init && init.IsKind(SyntaxKind.ThisConstructorInitializer)) return fail("The constructor chains to another constructor with ': this(...)'.");
        if (ctor.Initializer is { ArgumentList.Arguments.Count: > 0 } && (type.BaseType is null || type.BaseType.SpecialType == SpecialType.System_Object
            || decl.BaseList is null || decl.BaseList.Types[0] is not SimpleBaseTypeSyntax))
            return fail("The constructor passes arguments to a base class that could not be determined from the base list.");

        var model = (await doc.GetSemanticModelAsync(ct))!;
        if (ctor.ParameterList.Parameters.Any(p => p.Modifiers.Any(m => m.IsKind(SyntaxKind.RefKeyword) || m.IsKind(SyntaxKind.OutKeyword) || m.IsKind(SyntaxKind.InKeyword))))
            return fail("Primary constructors do not support ref/out/in parameters.");

        // Parameter names must not collide with anything visible in the class body (members, base members, types): they would shadow it.
        var lookupPos = decl.OpenBraceToken.Span.End;
        foreach (var p in ctor.ParameterList.Parameters)
        {
            var clash = model.LookupSymbols(lookupPos, name: p.Identifier.Text).FirstOrDefault();
            if (clash is not null)
                return fail($"Parameter '{p.Identifier.Text}' has the same name as '{clash.ToDisplayString()}' visible in the class; as a primary constructor parameter it would shadow it. Rename one of them first.");
        }

        // Body: only 'member = parameter;'.
        var ctorSymbol = model.GetDeclaredSymbol(ctor, ct)!;
        var assigned = new Dictionary<ISymbol, IParameterSymbol>(SymbolEqualityComparer.Default);
        foreach (var st in ctor.Body.Statements)
        {
            var lineNo = st.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            if (st is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax a } || !a.IsKind(SyntaxKind.SimpleAssignmentExpression))
                return fail($"Constructor statement on line {lineNo} is not a simple 'member = parameter;' assignment (guards and other logic cannot be moved).");
            var left = model.GetSymbolInfo(a.Left, ct).Symbol;
            var right = model.GetSymbolInfo(a.Right, ct).Symbol as IParameterSymbol;
            var leftOk = a.Left is IdentifierNameSyntax || a.Left is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax };
            if (!leftOk || left is not (IFieldSymbol or IPropertySymbol) || left.IsStatic || !SymbolEqualityComparer.Default.Equals(left.ContainingType, type)
                || right is null || !SymbolEqualityComparer.Default.Equals(right.ContainingSymbol, ctorSymbol) || a.Right is not IdentifierNameSyntax)
                return fail($"Constructor statement on line {lineNo} is not an assignment of a constructor parameter to a field or property of '{type.Name}'.");
            if (!assigned.TryAdd(left, right)) return fail($"Member '{left.Name}' is assigned more than once.");
        }

        // Map each assigned member to its declaration and build the initialised version.
        var replacements = new Dictionary<MemberDeclarationSyntax, MemberDeclarationSyntax>();
        foreach (var (member, param) in assigned)
        {
            if (!SymbolEqualityComparer.Default.Equals(member.OriginalDefinition, member) || member.DeclaringSyntaxReferences.Length != 1)
                return fail($"Member '{member.Name}' has no single declaration in this type.");
            var node = await member.DeclaringSyntaxReferences[0].GetSyntaxAsync(ct);
            var initializer = SyntaxFactory.EqualsValueClause(SyntaxFactory.Token(SyntaxKind.EqualsToken).WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space),
                SyntaxFactory.IdentifierName(param.Name));
            switch (node)
            {
                case VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } v:
                {
                    if (v.Initializer is not null) return fail($"Field '{member.Name}' already has an initializer.");
                    var current = replacements.TryGetValue(field, out var r) ? (FieldDeclarationSyntax)r : field;
                    var old = current.Declaration.Variables.First(x => x.Identifier.Text == v.Identifier.Text);
                    replacements[field] = current.ReplaceNode(old, old.WithInitializer(initializer).WithTrailingTrivia(old.GetTrailingTrivia()));
                    break;
                }
                case PropertyDeclarationSyntax prop:
                {
                    if (prop.Initializer is not null) return fail($"Property '{member.Name}' already has an initializer.");
                    if (prop.ExpressionBody is not null || prop.AccessorList is null || prop.AccessorList.Accessors.Any(x => x.Body is not null || x.ExpressionBody is not null))
                        return fail($"Property '{member.Name}' is not an auto-property.");
                    if (prop.ExplicitInterfaceSpecifier is not null || prop.Modifiers.Any(SyntaxKind.AbstractKeyword)) return fail($"Property '{member.Name}' cannot be initialised.");
                    var close = prop.AccessorList.CloseBraceToken;
                    var semi = SyntaxFactory.Token(SyntaxKind.SemicolonToken).WithTrailingTrivia(close.TrailingTrivia);
                    replacements[prop] = prop.WithAccessorList(prop.AccessorList.WithCloseBraceToken(close.WithTrailingTrivia(SyntaxTriviaList.Empty)))
                        .WithInitializer(initializer).WithSemicolonToken(semi);
                    break;
                }
                default:
                    return fail($"Member '{member.Name}' is not a plain field or auto-property declared in this file.");
            }
        }
        if (replacements.Keys.Any(k => k.SyntaxTree != decl.SyntaxTree)) return fail("Assigned members are declared in another file.");

        var members = decl.Members.Where(m => m != ctor).Select(m => replacements.TryGetValue(m, out var r) ? r.WithAdditionalAnnotations(Formatter.Annotation) : m);
        var newDecl = decl.WithMembers(SyntaxFactory.List(members));

        // Header: parameters after the identifier / type parameters, base arguments on the base type.
        var prev = newDecl.TypeParameterList?.GreaterThanToken ?? newDecl.Identifier;
        var trailing = prev.TrailingTrivia;
        var plist = ctor.ParameterList.WithoutTrivia().WithTrailingTrivia(trailing);
        newDecl = newDecl.ReplaceToken(prev, prev.WithTrailingTrivia(SyntaxTriviaList.Empty)).WithParameterList(plist);
        if (ctor.Initializer is { ArgumentList.Arguments.Count: > 0 } bi && newDecl.BaseList is { } bl && bl.Types[0] is SimpleBaseTypeSyntax first)
        {
            var args = bi.ArgumentList.WithoutTrivia().WithTrailingTrivia(first.GetTrailingTrivia());
            var primaryBase = SyntaxFactory.PrimaryConstructorBaseType(first.Type.WithoutTrailingTrivia(), args).WithLeadingTrivia(first.GetLeadingTrivia());
            newDecl = newDecl.WithBaseList(bl.WithTypes(bl.Types.Replace(first, primaryBase)));
        }
        newDecl = newDecl.WithAdditionalAnnotations(Formatter.Annotation);

        var root = await decl.SyntaxTree.GetRootAsync(ct);
        return await GeneratorSupport.FinishAsync(doc, root.ReplaceNode(decl, newDecl), ct);
    }
}

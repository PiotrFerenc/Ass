using System.Text;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Adds stub members (throw NotImplementedException) for the not yet implemented members of an interface.</summary>
internal static class ImplementInterfaceGenerator
{
    private static readonly SymbolDisplayFormat Format = SymbolDisplayFormat.MinimallyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    public static async Task<Result<Solution>> RunAsync(OperationContext ctx, SymbolRef typeRef, string interfaceName, bool explicitImpl, CancellationToken ct)
    {
        var target = await GeneratorSupport.ResolveTypeAsync(ctx, typeRef, allowStruct: true, ct);
        if (target.IsFailure) return Result<Solution>.Fail(target.Error!);
        var (type, decl, doc) = target.Value;

        // 1. Resolve the interface at the class body position (honours usings, supports generic arguments).
        var model = (await doc.GetSemanticModelAsync(ct))!;
        var typeSyntax = SyntaxFactory.ParseTypeName(interfaceName.Trim());
        if (typeSyntax.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            return Result<Solution>.Fail("refactoring.invalid_name", $"'{interfaceName}' is not a valid type name.");
        var iface = model.GetSpeculativeTypeInfo(decl.OpenBraceToken.SpanStart, typeSyntax, SpeculativeBindingOption.BindAsTypeOrNamespace).Type as INamedTypeSymbol
            ?? model.Compilation.GetTypeByMetadataName(interfaceName.Trim());
        if (iface is null || iface.TypeKind != TypeKind.Interface)
            return Result<Solution>.Fail("symbol.not_found", $"Interface '{interfaceName}' was not found (give a qualified or generic name, e.g. 'System.IDisposable' or 'IComparable<Foo>').");

        // 2. Make the class declare the interface (when it does not yet) in a scratch copy to compute what is missing.
        var root = await decl.SyntaxTree.GetRootAsync(ct);
        var declared = type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, iface));
        var working = decl;
        if (!declared) working = AddBase(decl, typeSyntax.ToString());
        var scratchRoot = declared ? root : root.ReplaceNode(decl, working);
        var scratchDoc = doc.WithSyntaxRoot(scratchRoot);
        var scratchModel = (await scratchDoc.GetSemanticModelAsync(ct))!;
        var scratchDecl = (await scratchDoc.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<TypeDeclarationSyntax>().First(t => t.SpanStart == decl.SpanStart);
        var scratchType = (INamedTypeSymbol)scratchModel.GetDeclaredSymbol(scratchDecl, ct)!;
        var position = scratchDecl.CloseBraceToken.SpanStart;
        var notImpl = GeneratorSupport.TypeNameAt(scratchModel, position, "System.NotImplementedException");

        var constructedIfaces = scratchType.AllInterfaces.Where(i => Same(i.OriginalDefinition, iface.OriginalDefinition)
            || iface.AllInterfaces.Any(b => Same(b.OriginalDefinition, i.OriginalDefinition))).ToList();
        var members = new List<MemberDeclarationSyntax>();
        foreach (var i in constructedIfaces)
        {
            foreach (var m in i.GetMembers())
            {
                if (m.IsStatic) { if (m.IsAbstract) return Result<Solution>.Fail("refactoring.unsupported", $"'{i.Name}.{m.Name}' is a static abstract member; not supported."); continue; }
                if (m is IMethodSymbol { MethodKind: not MethodKind.Ordinary } or INamedTypeSymbol) continue;
                if (!m.IsAbstract) continue; // default interface implementation exists
                if (scratchType.FindImplementationForInterfaceMember(m) is not null) continue;
                var text = Stub(m, i, explicitImpl, notImpl, scratchModel, position);
                if (text is null) continue;
                var parsed = SyntaxFactory.ParseMemberDeclaration(text);
                if (parsed is null || parsed.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                    return Result<Solution>.Fail("refactoring.failed", $"Could not generate a stub for '{i.Name}.{m.Name}'.");
                members.Add(parsed.WithAdditionalAnnotations(Formatter.Annotation));
            }
        }
        if (members.Count == 0)
            return Result<Solution>.Fail("refactoring.no_changes", $"'{type.Name}' already implements every member of '{iface.Name}'.");

        var withBlank = members.Select((m, idx) => m.WithLeadingTrivia(idx > 0 || working.Members.Count > 0 ? SyntaxFactory.TriviaList(GeneratorSupport.Eol) : SyntaxFactory.TriviaList())
            .WithTrailingTrivia(GeneratorSupport.Eol));
        var newDecl = working.AddMembers(withBlank.ToArray());
        return await GeneratorSupport.FinishAsync(doc, root.ReplaceNode(decl, newDecl), ct);
    }

    // Symbols of the scratch compilation differ from the original ones, so compare by name.
    private static bool Same(ISymbol a, ISymbol b) => a.ToDisplayString() == b.ToDisplayString();

    private static TypeDeclarationSyntax AddBase(TypeDeclarationSyntax decl, string typeText)
    {
        var baseType = SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName(typeText));
        if (decl.BaseList is { } bl)
        {
            var last = bl.Types.Last();
            var trailing = last.GetTrailingTrivia();
            var types = bl.Types.Replace(last, last.WithoutTrailingTrivia()).Add(baseType.WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(trailing));
            return decl.WithBaseList(bl.WithTypes(types));
        }
        var prev = decl.ParameterList?.CloseParenToken ?? decl.TypeParameterList?.GreaterThanToken ?? decl.Identifier;
        var colon = SyntaxFactory.Token(SyntaxKind.ColonToken).WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space);
        var list = SyntaxFactory.BaseList(colon, SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(baseType.WithTrailingTrivia(prev.TrailingTrivia)));
        return decl.ReplaceToken(prev, prev.WithTrailingTrivia(SyntaxTriviaList.Empty)).WithBaseList(list);
    }

    private static string? Stub(ISymbol m, INamedTypeSymbol owner, bool explicitImpl, string notImpl, SemanticModel model, int pos)
    {
        string T(ITypeSymbol t) => t.ToMinimalDisplayString(model, pos, Format);
        var ownerName = owner.ToMinimalDisplayString(model, pos, Format);
        var throwExpr = $"throw new {notImpl}()";
        var acc = explicitImpl ? "" : "public ";
        var qual = explicitImpl ? ownerName + "." : "";
        switch (m)
        {
            case IMethodSymbol method:
            {
                var ret = (method.ReturnsByRef ? "ref " : method.ReturnsByRefReadonly ? "ref readonly " : "") + T(method.ReturnType);
                var tps = method.TypeParameters.Length > 0 ? "<" + string.Join(", ", method.TypeParameters.Select(t => t.Name)) + ">" : "";
                var ps = string.Join(", ", method.Parameters.Select(p => Param(p, T, explicitImpl)));
                var cons = explicitImpl ? "" : Constraints(method, T);
                return $"{acc}{ret} {qual}{method.Name}{tps}({ps}){cons} {{ {throwExpr}; }}";
            }
            case IPropertySymbol prop:
            {
                var accessors = new StringBuilder();
                if (prop.GetMethod is not null) accessors.Append($"get => {throwExpr}; ");
                if (prop.SetMethod is not null) accessors.Append($"{(prop.SetMethod.IsInitOnly ? "init" : "set")} => {throwExpr}; ");
                var type = (prop.ReturnsByRef ? "ref " : prop.ReturnsByRefReadonly ? "ref readonly " : "") + T(prop.Type);
                var head = prop.IsIndexer
                    ? $"{type} {qual}this[{string.Join(", ", prop.Parameters.Select(p => Param(p, T, explicitImpl)))}]"
                    : $"{type} {qual}{prop.Name}";
                return $"{acc}{head} {{ {accessors}}}";
            }
            case IEventSymbol ev:
                return explicitImpl
                    ? $"event {T(ev.Type)} {qual}{ev.Name} {{ add => {throwExpr}; remove => {throwExpr}; }}"
                    : $"public event {T(ev.Type)} {ev.Name};";
            default: return null;
        }
    }

    private static string Param(IParameterSymbol p, Func<ITypeSymbol, string> t, bool explicitImpl)
    {
        var mod = p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", RefKind.RefReadOnlyParameter => "ref readonly ", _ => "" };
        if (p.IsParams) mod = "params " + mod;
        var name = SyntaxFacts.GetKeywordKind(p.Name) != SyntaxKind.None ? "@" + p.Name : p.Name;
        var def = !explicitImpl && p.HasExplicitDefaultValue ? " = " + DefaultValue(p) : "";
        return $"{mod}{t(p.Type)} {name}{def}";
    }

    private static string DefaultValue(IParameterSymbol p)
    {
        var v = p.ExplicitDefaultValue;
        if (v is null) return p.Type.IsValueType ? "default" : "null";
        if (p.Type.TypeKind == TypeKind.Enum)
            return $"({p.Type.ToDisplayString()}){SymbolDisplay.FormatPrimitive(v, true, false)}";
        return SymbolDisplay.FormatPrimitive(v, quoteStrings: true, useHexadecimalNumbers: false) ?? "default";
    }

    private static string Constraints(IMethodSymbol m, Func<ITypeSymbol, string> t)
    {
        var sb = new StringBuilder();
        foreach (var tp in m.TypeParameters)
        {
            var parts = new List<string>();
            if (tp.HasReferenceTypeConstraint) parts.Add("class");
            if (tp.HasValueTypeConstraint) parts.Add("struct");
            if (tp.HasNotNullConstraint) parts.Add("notnull");
            if (tp.HasUnmanagedTypeConstraint) parts.Add("unmanaged");
            parts.AddRange(tp.ConstraintTypes.Select(t));
            if (tp.HasConstructorConstraint) parts.Add("new()");
            if (parts.Count > 0) sb.Append($" where {tp.Name} : {string.Join(", ", parts)}");
        }
        return sb.ToString();
    }
}

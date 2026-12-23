using System.Text;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>
/// File-level refactorings (extract interface, move type to file, rename file to type, test skeleton).
/// They produce a <see cref="ChangePlan"/> (edits, new files, renames) that goes through the normal preview/apply pipeline.
/// </summary>
internal static class FileRefactorings
{
    // ------------------------------------------------------------------ extract interface
    public static async Task<Result<ChangePlan>> ExtractInterfaceAsync(
        OperationContext ctx, Application.Models.SymbolRef typeRef, string interfaceName, IReadOnlyList<string>? filter, CancellationToken ct)
    {
        if (!SyntaxFacts.IsValidIdentifier(interfaceName))
            return Result<ChangePlan>.Fail("refactoring.invalid_name", $"'{interfaceName}' is not a valid identifier.");
        var resolved = await SymbolResolver.ResolveAsync(ctx, typeRef, ct);
        if (resolved.IsFailure) return Result<ChangePlan>.Fail(resolved.Error!);
        var symbol = resolved.Value;
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            return Result<ChangePlan>.Fail("refactoring.unsupported", "Extract interface needs a class or struct.");
        if (type.ContainingType is not null)
            return Result<ChangePlan>.Fail("refactoring.unsupported", "Nested types are not supported; only top-level types.");
        if (type.IsStatic)
            return Result<ChangePlan>.Fail("refactoring.unsupported", "A static class cannot implement an interface.");
        if (type.DeclaringSyntaxReferences.Length != 1)
            return Result<ChangePlan>.Fail("refactoring.unsupported", "Partial types are not supported.");
        if (type.ContainingNamespace.GetTypeMembers(interfaceName).Any())
            return Result<ChangePlan>.Fail("refactoring.name_conflict", $"A type named '{interfaceName}' already exists in namespace '{type.ContainingNamespace.ToDisplayString()}'.");

        var decl = (TypeDeclarationSyntax)await type.DeclaringSyntaxReferences[0].GetSyntaxAsync(ct);
        var doc = ctx.Lease.Solution.GetDocument(decl.SyntaxTree);
        if (doc?.FilePath is null) return Result<ChangePlan>.Fail("file.not_in_workspace", "The type's file is not part of the loaded workspace.");

        var members = new List<(string Name, string Source)>();
        foreach (var m in type.GetMembers())
        {
            if (m.IsStatic || m.IsImplicitlyDeclared || m.DeclaredAccessibility != Accessibility.Public) continue;
            var syntax = m.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct);
            switch (m)
            {
                case IMethodSymbol { MethodKind: MethodKind.Ordinary } when syntax is MethodDeclarationSyntax md:
                    members.Add((md.Identifier.Text, MethodSource(md)));
                    break;
                case IPropertySymbol ps when syntax is PropertyDeclarationSyntax pd:
                {
                    var acc = Accessors(ps);
                    if (acc is not null) members.Add((pd.Identifier.Text, $"{pd.Type} {pd.Identifier.Text} {acc}"));
                    break;
                }
                case IPropertySymbol ps when syntax is IndexerDeclarationSyntax ix:
                {
                    var acc = Accessors(ps);
                    if (acc is not null) members.Add(("this", $"{ix.Type} this{ix.ParameterList.NormalizeWhitespace()} {acc}"));
                    break;
                }
            }
        }
        if (filter is { Count: > 0 })
        {
            var wanted = new HashSet<string>(filter.Select(f => f.Trim() == "Item" ? "this" : f.Trim()), StringComparer.Ordinal);
            var unknown = wanted.Where(w => members.All(c => c.Name != w)).ToList();
            if (unknown.Count > 0)
                return Result<ChangePlan>.Fail("refactoring.member_not_found",
                    $"Not public instance methods/properties of '{type.Name}': {string.Join(", ", unknown)}. Available: {string.Join(", ", members.Select(c => c.Name).Distinct())}.");
            members = members.Where(c => wanted.Contains(c.Name)).ToList();
        }
        if (members.Count == 0)
            return Result<ChangePlan>.Fail("refactoring.no_members", $"'{type.Name}' has no public instance methods, properties or indexers to extract.");

        var access = type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        var tpl = decl.TypeParameterList?.ToString() ?? "";
        var constraints = string.Concat(decl.ConstraintClauses.Select(c => " " + c.NormalizeWhitespace()));
        var sb = new StringBuilder();
        sb.Append($"{access} interface {interfaceName}{tpl}{constraints}\n{{\n");
        foreach (var (_, src) in members) sb.Append("    ").Append(src).Append('\n');
        sb.Append("}\n");

        var root = (CompilationUnitSyntax)await decl.SyntaxTree.GetRootAsync(ct);
        var interfaceText = BuildFile(root, NamespaceChain(decl), sb.ToString(), reindent: true, header: null);
        var newPath = Path.Combine(Path.GetDirectoryName(doc.FilePath)!, interfaceName + ".cs");

        // Add the base list entry to the class.
        var baseType = SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName(interfaceName + tpl));
        TypeDeclarationSyntax newDecl;
        if (decl.BaseList is { } bl)
        {
            var last = bl.Types.Last();
            var trailing = last.GetTrailingTrivia();
            var types = bl.Types.Replace(last, last.WithoutTrailingTrivia()).Add(baseType.WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(trailing));
            newDecl = decl.WithBaseList(bl.WithTypes(types));
        }
        else
        {
            var prev = decl.ParameterList?.CloseParenToken ?? decl.TypeParameterList?.GreaterThanToken ?? decl.Identifier;
            var trailing = prev.TrailingTrivia;
            var colon = SyntaxFactory.Token(SyntaxKind.ColonToken).WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space);
            var list = SyntaxFactory.BaseList(colon, SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(baseType.WithTrailingTrivia(trailing)));
            newDecl = decl.ReplaceToken(prev, prev.WithTrailingTrivia(SyntaxTriviaList.Empty)).WithBaseList(list);
        }
        var newClassText = root.ReplaceNode(decl, newDecl).ToFullString();

        var verify = await VerifyAsync(doc.Project, [(doc.Id, newClassText)], [(newPath, interfaceText)], ct);
        if (verify is not null) return Result<ChangePlan>.Fail(verify);
        return ChangePlan.Of(edits: [new PlannedEdit(doc.FilePath, newClassText)],
            creates: [new PlannedCreate(newPath, interfaceText, LineEndingOf(doc.FilePath))]);
    }

    private static string MethodSource(MethodDeclarationSyntax md)
    {
        var sb = new StringBuilder();
        sb.Append(md.ReturnType.ToString()).Append(' ').Append(md.Identifier.Text);
        if (md.TypeParameterList is { } tp) sb.Append(tp.ToString());
        sb.Append(md.ParameterList.NormalizeWhitespace());
        foreach (var c in md.ConstraintClauses) sb.Append(' ').Append(c.NormalizeWhitespace());
        return sb.Append(';').ToString();
    }

    private static string? Accessors(IPropertySymbol p)
    {
        var get = p.GetMethod is { DeclaredAccessibility: Accessibility.Public };
        var set = p.SetMethod is { DeclaredAccessibility: Accessibility.Public };
        if (!get && !set) return null;
        var sb = new StringBuilder("{");
        if (get) sb.Append(" get;");
        if (set) sb.Append(p.SetMethod!.IsInitOnly ? " init;" : " set;");
        return sb.Append(" }").ToString();
    }

    // ------------------------------------------------------------------ move type to file
    /// <summary>Moves the named types out, each into its own file; at least one type stays.</summary>
    public static async Task<Result<ChangePlan>> MoveTypesToFilesAsync(OperationContext ctx, string path, IReadOnlyList<string> typeNames, CancellationToken ct)
    {
        var docResult = ctx.GetDocument(path);
        if (docResult.IsFailure) return Result<ChangePlan>.Fail(docResult.Error!);
        var doc = docResult.Value;
        var root = (CompilationUnitSyntax)(await doc.GetSyntaxRootAsync(ct))!;
        var types = TopLevelTypes(root).ToList();
        if (types.Count < 2)
            return Result<ChangePlan>.Fail("refactoring.single_type", $"'{path}' declares {types.Count} top-level type(s); there is nothing to move out.");

        var header = HeaderOf(root);
        var nodes = new List<SyntaxNode>();
        var added = new List<(string Path, string Text)>();
        var refusals = new List<(int, Error)>();
        for (var i = 0; i < typeNames.Count; i++)
        {
            var found = FindMovable(doc, types, path, typeNames[i]);
            if (found.IsFailure) { refusals.Add((i, found.Error!)); continue; }
            nodes.Add(found.Value);
            added.Add((Path.Combine(Path.GetDirectoryName(doc.FilePath!)!, typeNames[i] + ".cs"),
                BuildFile(root, NamespaceChain(found.Value), TrimBlankLines(found.Value.ToFullString()), reindent: false, header)));
        }
        if (refusals.Count > 0) return Result<ChangePlan>.Fail(Batch.Refused(refusals, typeNames.Count));
        if (nodes.Count == types.Count)
            return Result<ChangePlan>.Fail("refactoring.unsupported", $"This would move every type out of '{path}'. Leave one of them out; preview_rename_file_to_type can then rename the file after it.");

        var remaining = root.RemoveNodes(nodes, SyntaxRemoveOptions.KeepUnbalancedDirectives);
        if (remaining is null) return Result<ChangePlan>.Fail("refactoring.failed", "Removing the type failed.");
        var remainingText = remaining.ToFullString();

        var verify = await VerifyAsync(doc.Project, [(doc.Id, remainingText)], added, ct);
        if (verify is not null) return Result<ChangePlan>.Fail(verify);
        var lineEnding = LineEndingOf(doc.FilePath!);
        return ChangePlan.Of(edits: [new PlannedEdit(doc.FilePath!, remainingText)], creates: added.Select(a => new PlannedCreate(a.Path, a.Text, lineEnding)));
    }

    private static Result<MemberDeclarationSyntax> FindMovable(Document doc, List<MemberDeclarationSyntax> types, string path, string typeName)
    {
        var matches = types.Where(t => NameOf(t) == typeName).ToList();
        if (matches.Count == 0)
            return Result<MemberDeclarationSyntax>.Fail("refactoring.type_not_found", $"No top-level type '{typeName}' in '{path}'. Found: {string.Join(", ", types.Select(NameOf))}.");
        if (matches.Count > 1)
            return Result<MemberDeclarationSyntax>.Fail("refactoring.unsupported", $"'{typeName}' is declared several times in the file (generic arities or partial parts).");
        if (matches[0].Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
            return Result<MemberDeclarationSyntax>.Fail("refactoring.unsupported", "Partial types are not supported.");
        if (string.Equals(typeName + ".cs", Path.GetFileName(doc.FilePath), StringComparison.Ordinal))
            return Result<MemberDeclarationSyntax>.Fail("refactoring.target_exists", $"The target '{typeName}.cs' is the file itself; the file name already matches the type being moved.");
        return matches[0];
    }

    // ------------------------------------------------------------------ rename file to type
    public static async Task<Result<ChangePlan>> RenameFileToTypeAsync(OperationContext ctx, string path, CancellationToken ct)
    {
        var docResult = ctx.GetDocument(path);
        if (docResult.IsFailure) return Result<ChangePlan>.Fail(docResult.Error!);
        var doc = docResult.Value;
        var root = (CompilationUnitSyntax)(await doc.GetSyntaxRootAsync(ct))!;
        var types = TopLevelTypes(root).ToList();
        if (types.Count == 0)
            return Result<ChangePlan>.Fail("refactoring.no_type", $"'{path}' declares no top-level type.");
        if (types.Count > 1)
            return Result<ChangePlan>.Fail("refactoring.multiple_types",
                $"'{path}' declares {types.Count} top-level types ({string.Join(", ", types.Select(NameOf))}); use preview_move_types_to_files first.");
        var name = NameOf(types[0]);
        var current = doc.FilePath!;
        var target = Path.Combine(Path.GetDirectoryName(current)!, name + Path.GetExtension(current));
        if (string.Equals(target, current, StringComparison.Ordinal))
            return Result<ChangePlan>.Fail("refactoring.no_changes", $"File name already matches type '{name}'.");
        return ChangePlan.Of(renames: [new PlannedRename(current, target)]);
    }

    // ------------------------------------------------------------------ test skeleton
    public static async Task<Result<ChangePlan>> GenerateTestSkeletonAsync(OperationContext ctx, Application.Models.SymbolRef target, CancellationToken ct)
    {
        var resolved = await SymbolResolver.ResolveAsync(ctx, target, ct);
        if (resolved.IsFailure) return Result<ChangePlan>.Fail(resolved.Error!);
        var symbol = resolved.Value;
        IMethodSymbol? single = null;
        INamedTypeSymbol? type;
        if (symbol is IMethodSymbol ms)
        {
            if (ms.MethodKind != MethodKind.Ordinary)
                return Result<ChangePlan>.Fail("refactoring.unsupported", "Only ordinary public methods or whole classes are supported.");
            single = ms; type = ms.ContainingType;
        }
        else type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            return Result<ChangePlan>.Fail("refactoring.unsupported", "Test skeletons are generated for classes, structs or their methods.");
        if (type.ContainingType is not null || type.DeclaredAccessibility != Accessibility.Public)
            return Result<ChangePlan>.Fail("refactoring.unsupported", $"'{type.Name}' must be a public top-level type.");

        var methods = (single is null
            ? type.GetMembers().OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary && m.DeclaredAccessibility == Accessibility.Public && !m.IsImplicitlyDeclared)
            : [single]).ToList();
        if (single is not null && single.DeclaredAccessibility != Accessibility.Public)
            return Result<ChangePlan>.Fail("refactoring.unsupported", $"Method '{single.Name}' is not public.");
        if (methods.Count == 0)
            return Result<ChangePlan>.Fail("refactoring.no_members", $"'{type.Name}' has no public methods to test.");

        var syntaxRef = type.DeclaringSyntaxReferences.FirstOrDefault();
        var sourceDoc = syntaxRef is null ? null : ctx.Lease.Solution.GetDocument(syntaxRef.SyntaxTree);
        if (sourceDoc is null) return Result<ChangePlan>.Fail("file.not_in_workspace", "The type is not declared in the loaded workspace.");
        var sourceProject = sourceDoc.Project;

        var candidates = ctx.Lease.Solution.Projects
            .Where(p => p.Id != sourceProject.Id && p.ProjectReferences.Any(r => r.ProjectId == sourceProject.Id) && p.FilePath is not null)
            .Where(p => p.Name.Contains("test", StringComparison.OrdinalIgnoreCase)
                        || p.MetadataReferences.Any(r => r.Display?.Contains("xunit", StringComparison.OrdinalIgnoreCase) == true))
            .ToList();
        if (candidates.Count == 0)
            return Result<ChangePlan>.Fail("refactoring.no_test_project",
                $"No test project that references project '{sourceProject.Name}' was found in the solution.");
        var testProject = candidates.FirstOrDefault(p => p.Name == sourceProject.Name + ".Tests")
            ?? candidates.FirstOrDefault(p => p.Name.StartsWith(sourceProject.Name, StringComparison.Ordinal))
            ?? candidates[0];
        if (!testProject.MetadataReferences.Any(r => r.Display?.Contains("xunit", StringComparison.OrdinalIgnoreCase) == true))
            return Result<ChangePlan>.Fail("refactoring.no_xunit", $"Test project '{testProject.Name}' does not reference xunit; only xunit skeletons are generated.");

        var testNamespace = string.IsNullOrWhiteSpace(testProject.DefaultNamespace) ? testProject.Name : testProject.DefaultNamespace!;
        var className = type.Name + "Tests";
        var newPath = Path.Combine(Path.GetDirectoryName(testProject.FilePath!)!, className + ".cs");

        var sb = new StringBuilder();
        sb.Append("using Xunit;\n");
        if (!type.ContainingNamespace.IsGlobalNamespace && type.ContainingNamespace.ToDisplayString() != testNamespace)
            sb.Append("using ").Append(type.ContainingNamespace.ToDisplayString()).Append(";\n");
        sb.Append("\nnamespace ").Append(testNamespace).Append(";\n\npublic class ").Append(className).Append("\n{\n");
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < methods.Count; i++)
        {
            var baseName = methods[i].Name + "_Scenario";
            used[baseName] = used.GetValueOrDefault(baseName) + 1;
            var name = used[baseName] == 1 ? baseName : baseName + used[baseName];
            if (i > 0) sb.Append('\n');
            sb.Append("    [Fact]\n    public void ").Append(name).Append("()\n    {\n")
              .Append("        // Arrange\n\n        // Act\n\n        // Assert\n        Assert.Fail(\"TODO\");\n    }\n");
        }
        sb.Append("}\n");
        return ChangePlan.Of(creates: [new PlannedCreate(newPath, sb.ToString(), LineEndingOf(sourceDoc.FilePath ?? newPath))]);
    }

    // ------------------------------------------------------------------ helpers
    private static IEnumerable<MemberDeclarationSyntax> TopLevelTypes(CompilationUnitSyntax root) =>
        root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .OfType<MemberDeclarationSyntax>().Where(m => m is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);

    private static string NameOf(MemberDeclarationSyntax m) => m switch
    {
        BaseTypeDeclarationSyntax b => b.Identifier.Text,
        DelegateDeclarationSyntax d => d.Identifier.Text,
        _ => "",
    };

    private static List<BaseNamespaceDeclarationSyntax> NamespaceChain(SyntaxNode node) =>
        node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToList();

    private static string Indent(SyntaxNode ns)
    {
        var ws = ns.GetFirstToken().LeadingTrivia.LastOrDefault(t => t.IsKind(SyntaxKind.WhitespaceTrivia));
        return ws.ToString();
    }

    private static string TrimBlankLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0])) lines.RemoveAt(0);
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Leading comments/directives of a file that starts with a using or namespace (e.g. license header, #nullable).</summary>
    private static string? HeaderOf(CompilationUnitSyntax root)
    {
        var first = root.GetFirstToken();
        if (first.IsKind(SyntaxKind.None) || first.Parent is null) return null;
        var startsWithTypeDecl = first.Parent.AncestorsAndSelf().Any(a => a is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
            && !first.Parent.AncestorsAndSelf().Any(a => a is UsingDirectiveSyntax or BaseNamespaceDeclarationSyntax);
        if (startsWithTypeDecl) return null;
        var text = string.Concat(first.LeadingTrivia.Select(t => t.ToFullString()));
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\n');
        return text.EndsWith('\n') ? text : text + "\n";
    }

    /// <summary>Assembles a new file: header, usings of the original file, the same namespace form, then the type text.</summary>
    private static string BuildFile(CompilationUnitSyntax root, IReadOnlyList<BaseNamespaceDeclarationSyntax> namespaces, string typeText, bool reindent, string? header)
    {
        var sb = new StringBuilder();
        if (header is not null) sb.Append(header);
        var usings = root.Usings.Where(u => u.GlobalKeyword.IsKind(SyntaxKind.None)).ToList();
        foreach (var u in usings) sb.Append(u.ToString()).Append('\n');
        if (usings.Count > 0) sb.Append('\n');

        var closing = new List<string>();
        var innerIndent = "";
        foreach (var ns in namespaces)
        {
            var nsUsings = ns.Usings.Where(u => u.GlobalKeyword.IsKind(SyntaxKind.None)).ToList();
            if (ns is FileScopedNamespaceDeclarationSyntax)
            {
                sb.Append("namespace ").Append(ns.Name.ToString()).Append(";\n\n");
                foreach (var u in nsUsings) sb.Append(u.ToString()).Append('\n');
                if (nsUsings.Count > 0) sb.Append('\n');
            }
            else
            {
                var indent = Indent(ns);
                sb.Append(indent).Append("namespace ").Append(ns.Name.ToString()).Append('\n').Append(indent).Append("{\n");
                foreach (var u in nsUsings) sb.Append(indent).Append("    ").Append(u.ToString()).Append('\n');
                if (nsUsings.Count > 0) sb.Append('\n');
                closing.Add(indent + "}\n");
                innerIndent = indent + "    ";
            }
        }
        if (reindent && innerIndent.Length > 0)
            typeText = string.Join('\n', typeText.TrimEnd('\n').Split('\n').Select(l => l.Length == 0 ? l : innerIndent + l)) + "\n";
        sb.Append(typeText);
        for (var i = closing.Count - 1; i >= 0; i--) sb.Append(closing[i]);
        return sb.ToString();
    }

    private static string LineEndingOf(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            var buf = new char[4096];
            var n = reader.Read(buf, 0, buf.Length);
            return TextFormat.DetectLineEnding(new string(buf, 0, n));
        }
        catch (IOException) { return "\n"; }
    }

    /// <summary>Compiles the project with the planned texts and fails when the change introduces new compile errors.</summary>
    private static async Task<Error?> VerifyAsync(Project project, IReadOnlyList<(DocumentId Id, string Text)> replaced,
        IReadOnlyList<(string Path, string Text)> added, CancellationToken ct)
    {
        var solution = project.Solution;
        foreach (var (id, text) in replaced) solution = solution.WithDocumentText(id, SourceText.From(text));
        var p = solution.GetProject(project.Id)!;
        foreach (var (path, text) in added) p = p.AddDocument(Path.GetFileName(path), SourceText.From(text), filePath: path).Project;
        var after = await p.GetCompilationAsync(ct);
        if (after is null) return null;
        var fresh = await GeneratorSupport.FirstNewErrorAsync(project, after, ct);
        return fresh is null ? null
            : Error.Of("refactoring.invalid_result", $"The refactoring would introduce a compile error ({fresh.Id}: {fresh.GetMessage()}); not generated.");
    }
}

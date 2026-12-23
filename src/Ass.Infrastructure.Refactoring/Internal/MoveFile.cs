using System.Text;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>
/// Moves a C# file inside its project and lets its namespace follow the folders: the namespace declaration, using directives and qualified
/// names are updated in every project that can see the types. All edits are plain text changes, so formatting is untouched. The result is
/// checked twice: it must compile, and every name in the files concerned must still mean the same symbol as before.
/// </summary>
internal static class MoveFile
{
    private static readonly string[] ForbiddenFolders = ["bin", "obj", ".git", ".ass"];

    /// <summary>The types that change their namespace.</summary>
    private sealed record Moved(string Old, string New, string Assembly, HashSet<string> Types)
    {
        public bool Contains(ISymbol symbol, string ns)
        {
            var outer = Outermost(symbol);
            return outer is not null && Types.Contains(outer.MetadataName) && outer.ContainingAssembly?.Name == Assembly && Name(outer.ContainingNamespace) == ns;
        }
    }

    private sealed record Scanned(DocumentId Id, string Path, SourceText Text);

    public static async Task<Result<ChangePlan>> RunAsync(OperationContext ctx, string path, string destination, string? explicitNamespace, CancellationToken ct)
    {
        var docResult = ctx.GetDocument(path);
        if (docResult.IsFailure) return Result<ChangePlan>.Fail(docResult.Error!);
        var doc = docResult.Value;
        var from = doc.FilePath!;
        var target = ctx.Root.Resolve(destination);
        if (target.IsFailure) return Result<ChangePlan>.Fail(target.Error!);
        var to = target.Value;
        if (Check(ctx, doc.Project, from, to) is { } refused) return Result<ChangePlan>.Fail(refused);

        var solution = ctx.Lease.Solution;
        var owners = solution.GetDocumentIdsWithFilePath(from).Select(id => solution.GetProject(id.ProjectId)!).ToList();
        if (owners.Any(p => p.FilePath != doc.Project.FilePath))
            return Unsupported($"'{path}' is compiled into more than one project.");

        var root = (CompilationUnitSyntax)(await doc.GetSyntaxRootAsync(ct))!;
        var namespaces = root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<BaseNamespaceDeclarationSyntax>().ToList();
        if (namespaces.Count > 1) return Unsupported("The file declares several namespaces.");
        if (namespaces.Count == 0)
            return explicitNamespace is null
                ? ChangePlan.Of(renames: [new PlannedRename(from, to)]) with { Note = "The file declares no namespace; only the file moves." }
                : Unsupported("The file declares no namespace that could be changed.");

        var declaration = namespaces[0];
        var model = (await doc.GetSemanticModelAsync(ct))!;
        var oldNs = Name((INamespaceSymbol)model.GetDeclaredSymbol(declaration, ct)!);
        var newNs = explicitNamespace?.Trim() ?? Derive(doc.Project, oldNs, from, to);
        if (newNs is null || newNs == oldNs)
            return ChangePlan.Of(renames: [new PlannedRename(from, to)]) with
            {
                Note = newNs is null ? $"Namespace '{oldNs}' does not follow the folders and is kept; pass new_namespace to change it." : $"Namespace '{oldNs}' is kept.",
            };
        if (!newNs.Split('.').All(IsPlainIdentifier))
            return Result<ChangePlan>.Fail("refactoring.invalid_name", $"'{newNs}' is not a valid namespace.");

        var types = declaration.Members.Where(m => m is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
            .Select(m => model.GetDeclaredSymbol(m, ct)).OfType<INamedTypeSymbol>().ToList();
        foreach (var type in types)
        {
            // Parts written by a source generator are generated again for the new namespace; hand-written ones would be torn apart.
            if (type.DeclaringSyntaxReferences.Any(r => r.SyntaxTree != root.SyntaxTree && solution.GetDocument(r.SyntaxTree) is { } other and not SourceGeneratedDocument && other.FilePath != from))
                return Unsupported($"'{type.Name}' is a partial type with parts in other files; its namespace cannot change for one part only.");
            if (Find(model.Compilation, newNs)?.GetTypeMembers(type.Name, type.Arity).Any() == true)
                return Result<ChangePlan>.Fail("refactoring.name_conflict", $"A type named '{type.Name}' already exists in namespace '{newNs}'.");
        }
        var moved = new Moved(oldNs, newNs, model.Compilation.AssemblyName ?? "", types.Select(t => t.MetadataName).ToHashSet(StringComparer.Ordinal));
        var words = types.SelectMany(t => t.GetMembers().OfType<IMethodSymbol>().Where(m => m.IsExtensionMethod).Select(m => m.Name).Append(TrimAttribute(t.Name)))
            .Append(oldNs.Split('.')[^1]).ToHashSet(StringComparer.Ordinal);

        // ---- plan the edits of every project that can see the types
        var graph = solution.GetProjectDependencyGraph();
        var projects = owners.Select(p => p.Id).Concat(owners.SelectMany(p => graph.GetProjectsThatTransitivelyDependOnThisProject(p.Id))).Distinct()
            .Select(id => solution.GetProject(id)!).Where(p => p.Language == LanguageNames.CSharp).ToList();
        var scanned = new List<Scanned>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var compilation = (await project.GetCompilationAsync(ct))!;
            var dead = DeadNamespaces(compilation, moved);
            var projectWords = words.Concat(dead.Select(d => d.Split('.')[^1])).Distinct().ToList();
            var globals = new HashSet<string>(StringComparer.Ordinal);
            var newIsGlobal = false;
            foreach (var d in project.Documents)
            {
                if (await d.GetSyntaxRootAsync(ct) is not CompilationUnitSyntax unit) continue;
                foreach (var u in unit.Usings.Where(u => IsPlain(u) && IsGlobal(u)))
                {
                    var name = u.Name!.ToString().Replace("global::", "", StringComparison.Ordinal); // the SDK writes "global using global::System;"
                    globals.Add(name);
                    newIsGlobal |= dead.Contains(name) && !IsBuildOutput(project, d.FilePath);
                }
            }
            newIsGlobal |= globals.Contains(newNs);

            foreach (var d in project.Documents)
            {
                ct.ThrowIfCancellationRequested();
                if (d.FilePath is null || seen.Contains(d.FilePath) || IsBuildOutput(project, d.FilePath)) continue;
                var text = await d.GetTextAsync(ct);
                var content = text.ToString();
                if (d.FilePath != from && !projectWords.Any(w => content.Contains(w, StringComparison.Ordinal))) continue;
                seen.Add(d.FilePath);
                var changes = await EditsAsync(d, d.FilePath == from, moved, dead, globals, newIsGlobal, TextFormat.DetectLineEnding(content), ct);
                scanned.Add(new Scanned(d.Id, d.FilePath, changes.Count == 0 ? text : text.WithChanges(changes)));
            }
        }

        // ---- check the result
        var after = solution;
        foreach (var s in scanned)
            foreach (var id in solution.GetDocumentIdsWithFilePath(s.Path))
            {
                after = after.WithDocumentText(id, s.Text);
                if (s.Path == from) after = after.WithDocumentFilePath(id, to).WithDocumentName(id, Path.GetFileName(to));
            }
        foreach (var project in projects)
        {
            var compilation = await after.GetProject(project.Id)!.GetCompilationAsync(ct);
            if (compilation is not null && await GeneratorSupport.FirstNewErrorAsync(project, compilation, ct) is { } error)
                return Result<ChangePlan>.Fail("refactoring.invalid_result",
                    $"Changing the namespace from '{oldNs}' to '{newNs}' would introduce a compile error ({error.Id}: {error.GetMessage()}{(error.Location.SourceTree?.FilePath is { Length: > 0 } where ? " in " + ctx.Root.ToRelative(where) : "")}); not generated.");
        }
        foreach (var s in scanned)
        {
            var before = await MeaningsAsync(solution.GetDocument(s.Id)!, moved, oldNs, ct);
            var now = await MeaningsAsync(after.GetDocument(s.Id)!, moved, newNs, ct);
            if (!before.SequenceEqual(now))
                return Result<ChangePlan>.Fail("refactoring.invalid_result",
                    $"Changing the namespace from '{oldNs}' to '{newNs}' would make a name in '{ctx.Root.ToRelative(s.Path)}' refer to something else; not generated.");
        }

        var edits = new List<PlannedEdit>();
        foreach (var s in scanned.Where(s => s.Path != from))
            if (!s.Text.ContentEquals(await solution.GetDocument(s.Id)!.GetTextAsync(ct))) edits.Add(new PlannedEdit(s.Path, s.Text.ToString()));
        return ChangePlan.Of(edits: edits, renames: [new PlannedRename(from, to, scanned.Single(s => s.Path == from).Text.ToString())]) with
        {
            Note = $"Namespace '{oldNs}' becomes '{newNs}'.",
        };
    }

    // ------------------------------------------------------------------ checks and naming
    private static Result<ChangePlan> Unsupported(string message) => Result<ChangePlan>.Fail("refactoring.unsupported", message);

    private static Error? Check(OperationContext ctx, Project project, string from, string to)
    {
        var rel = ctx.Root.ToRelative(to);
        if (string.Equals(from, to, StringComparison.Ordinal)) return Error.Of("refactoring.no_changes", "Source and destination are the same file.");
        if (File.Exists(to) || Directory.Exists(to))
            return Error.Of("refactoring.target_exists", $"Target '{rel}' already exists. The destination is the complete new file path; existing files are never overwritten.");
        if (!to.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return Error.Of("refactoring.unsupported", "The destination must be a .cs file path.");
        if (project.FilePath is null) return Error.Of("refactoring.unsupported", "The file's project has no project file.");
        var owner = project.Solution.Projects.Select(p => p.FilePath).OfType<string>().Where(p => IsUnder(to, Path.GetDirectoryName(p)!)).MaxBy(p => Path.GetDirectoryName(p)!.Length);
        if (owner is null || Path.GetDirectoryName(owner) != Path.GetDirectoryName(project.FilePath) || !IsUnder(from, Path.GetDirectoryName(project.FilePath)!))
            return Error.Of("refactoring.unsupported", $"The file can only move inside its own project '{ctx.Root.ToRelative(project.FilePath)}'.");
        if (Folders(project, to).Any(f => ForbiddenFolders.Contains(f, StringComparer.OrdinalIgnoreCase)))
            return Error.Of("refactoring.unsupported", $"'{rel}' is not a source folder.");
        if (File.Exists(project.FilePath) && File.ReadAllText(project.FilePath).Contains(Path.GetFileName(from), StringComparison.OrdinalIgnoreCase))
            return Error.Of("refactoring.unsupported", $"The project file names '{Path.GetFileName(from)}' explicitly; change that entry first.");
        return null;
    }

    private static bool IsUnder(string path, string directory) => path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string[] Folders(Project project, string file) =>
        Path.GetRelativePath(Path.GetDirectoryName(project.FilePath!)!, Path.GetDirectoryName(file)!).Split(Path.DirectorySeparatorChar).Where(f => f is not ("" or ".")).ToArray();

    private static bool IsBuildOutput(Project project, string? file) =>
        file is not null && project.FilePath is not null && IsUnder(file, Path.GetDirectoryName(project.FilePath)!) && Folders(project, file).Any(f => f is "obj" or "bin");

    /// <summary>The namespace for the new folder, or null when the old one does not end with the old folders (then the project does not map them).</summary>
    private static string? Derive(Project project, string oldNs, string from, string to)
    {
        var oldFolders = Folders(project, from).SelectMany(Identifiers).ToList();
        string prefix;
        if (oldFolders.Count == 0)
        {
            var @default = string.IsNullOrWhiteSpace(project.DefaultNamespace) ? project.AssemblyName : project.DefaultNamespace;
            if (oldNs != @default) return Folders(project, to).Length == 0 ? oldNs : null;
            prefix = oldNs;
        }
        else
        {
            var suffix = "." + string.Join('.', oldFolders);
            if (!oldNs.EndsWith(suffix, StringComparison.Ordinal)) return Path.GetDirectoryName(from) == Path.GetDirectoryName(to) ? oldNs : null;
            prefix = oldNs[..^suffix.Length];
        }
        return string.Join('.', Folders(project, to).SelectMany(Identifiers).Prepend(prefix));
    }

    /// <summary>A folder name as namespace parts ("Foo.Bar" gives two, "my-lib" becomes "my_lib").</summary>
    private static IEnumerable<string> Identifiers(string folder) => folder.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(part =>
    {
        var id = string.Concat(part.Select(c => SyntaxFacts.IsIdentifierPartCharacter(c) ? c : '_'));
        return IsPlainIdentifier(id) ? id : "_" + id;
    });

    private static bool IsPlainIdentifier(string name) => SyntaxFacts.IsValidIdentifier(name) && SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None;

    // ------------------------------------------------------------------ symbols
    private static string Name(INamespaceSymbol? ns) => ns is null || ns.IsGlobalNamespace ? "" : ns.ToDisplayString();

    private static INamedTypeSymbol? Outermost(ISymbol symbol)
    {
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        while (type?.ContainingType is { } outer) type = outer;
        return type?.OriginalDefinition;
    }

    private static INamespaceSymbol? Find(Compilation compilation, string name)
    {
        INamespaceSymbol? current = compilation.GlobalNamespace;
        foreach (var part in name.Split('.')) current = current?.GetNamespaceMembers().FirstOrDefault(n => n.Name == part);
        return current;
    }

    /// <summary>The old namespace and its parents as far as nothing is left in them: a using directive for one of these no longer compiles.</summary>
    private static List<string> DeadNamespaces(Compilation compilation, Moved moved)
    {
        var dead = new List<string>();
        for (var ns = Find(compilation, moved.Old); ns is { IsGlobalNamespace: false } && !IsSelfOrParent(Name(ns), moved.New); ns = ns.ContainingNamespace)
        {
            if (ns.GetMembers().Any(m => m is INamespaceSymbol child ? !dead.Contains(Name(child)) : !moved.Contains(m, moved.Old))) break;
            dead.Add(Name(ns));
        }
        return dead;
    }

    private static bool IsSelfOrParent(string ns, string of) => of == ns || of.StartsWith(ns + ".", StringComparison.Ordinal);

    private static string TrimAttribute(string name) => name.Length > 9 && name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;

    private static bool IsPlain(UsingDirectiveSyntax u) => u.Alias is null && !u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) && u.Name is not null;
    private static bool IsGlobal(UsingDirectiveSyntax u) => u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);

    private static ISymbol? SymbolOf(SemanticModel model, SimpleNameSyntax node, CancellationToken ct)
    {
        var info = node.Parent is NameMemberCrefSyntax cref ? model.GetSymbolInfo(cref, ct) : model.GetSymbolInfo(node, ct);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        // The name of an attribute binds to its constructor.
        return symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor ? ctor.ContainingType : symbol;
    }

    /// <summary>What stands before the dot of a qualified name; null for a name that stands alone.</summary>
    private static SyntaxNode? Qualifier(SimpleNameSyntax node) => node.Parent switch
    {
        QualifiedNameSyntax q when q.Right == node => q.Left,
        AliasQualifiedNameSyntax a when a.Name == node => a.Alias,
        MemberAccessExpressionSyntax m when m.Name == node => m.Expression,
        MemberBindingExpressionSyntax b => b,
        NameMemberCrefSyntax { Parent: QualifiedCrefSyntax c } => c.Container,
        _ => null,
    };

    /// <summary>What every name of a document means, independent of the namespace the moved types are in.</summary>
    private static async Task<List<string>> MeaningsAsync(Document document, Moved moved, string movedNs, CancellationToken ct)
    {
        var root = (await document.GetSyntaxRootAsync(ct))!;
        var model = (await document.GetSemanticModelAsync(ct))!;
        var list = new List<string>();
        foreach (var node in root.DescendantNodes(descendIntoTrivia: true).OfType<SimpleNameSyntax>())
        {
            if (node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null || IsNamespaceName(node)) continue;
            var symbol = SymbolOf(model, node, ct);
            if (symbol is INamespaceSymbol) continue;
            if (symbol is null) { list.Add("?" + node.Identifier.ValueText); continue; }
            symbol = (symbol as IMethodSymbol)?.ReducedFrom ?? symbol;
            symbol = symbol.OriginalDefinition;
            var ns = moved.Contains(symbol, movedNs) ? "*" : Name(Outermost(symbol)?.ContainingNamespace);
            list.Add($"{ns}|{symbol.Kind}|{symbol.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)}");
        }
        return list;
    }

    private static bool IsNamespaceName(SyntaxNode node) =>
        node.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>() is { } ns && ns.Name.FullSpan.Contains(node.FullSpan);

    // ------------------------------------------------------------------ edits
    private static async Task<List<TextChange>> EditsAsync(Document document, bool isMovedFile, Moved moved, List<string> dead, HashSet<string> globals,
        bool newIsGlobal, string eol, CancellationToken ct)
    {
        var root = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync(ct))!;
        var model = (await document.GetSemanticModelAsync(ct))!;
        var directives = root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().Where(IsPlain)
            .Select(u => (Node: u, Namespace: Name(model.GetSymbolInfo(u.Name!, ct).Symbol as INamespaceSymbol))).ToList();
        bool Imported(string ns) => globals.Contains(ns) || directives.Any(d => d.Namespace == ns);

        var qualifiers = new Dictionary<TextSpan, string>();
        var partials = new Dictionary<TextSpan, string>();
        var needed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes(descendIntoTrivia: true).OfType<SimpleNameSyntax>())
        {
            if (IsNamespaceName(node) || SymbolOf(model, node, ct) is not { } symbol) continue;
            var qualifier = Qualifier(node);
            var type = symbol is INamedTypeSymbol { ContainingType: null } t && TrimAttribute(node.Identifier.ValueText) == TrimAttribute(t.Name) ? t : null;
            var isExtension = symbol is IMethodSymbol { MethodKind: MethodKind.ReducedExtension };
            var alias = qualifier is null && node.Parent is not NameMemberCrefSyntax && model.GetAliasInfo(node, ct) is not null;
            if (alias) continue;
            var inside = node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any();

            if (moved.Contains(symbol, moved.Old))
            {
                if (type is not null && qualifier is not null)
                {
                    if (qualifier is ExpressionSyntax e && model.GetSymbolInfo(e, ct).Symbol is INamespaceSymbol { IsGlobalNamespace: false })
                        qualifiers[qualifier.Span] = (qualifier.ToString().StartsWith("global::", StringComparison.Ordinal) ? "global::" : "") + moved.New;
                }
                else if ((type is not null || isExtension) && !(isMovedFile && inside) && !InNamespace(node, moved.New)) needed.Add(moved.New);
                continue;
            }
            if (!isMovedFile || !inside) continue;

            // The moved file no longer sits in its old namespace: what it saw through that needs a using or a full name now.
            if (symbol is INamespaceSymbol space)
            {
                if (qualifier is null && node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is null && LostSight(Name(space.ContainingNamespace), moved)) partials[node.Span] = Name(space);
            }
            else if ((type is not null && qualifier is null) || isExtension)
            {
                var ns = Name(Outermost(symbol)!.ContainingNamespace);
                if (LostSight(ns, moved)) needed.Add(ns);
            }
        }
        needed.RemoveWhere(ns => Imported(ns) || (ns == moved.New && newIsGlobal));

        var changes = qualifiers.Select(q => new TextChange(q.Key, q.Value)).ToList();
        changes.AddRange(partials.Where(p => !qualifiers.Keys.Any(q => q.Contains(p.Key))).Select(p => new TextChange(p.Key, p.Value)));
        if (isMovedFile) changes.Add(new TextChange(root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Single().Name.Span, moved.New));

        // Global usings of a namespace that disappears: the first one follows the types, unless the new namespace is imported already.
        var replaceGlobal = !globals.Contains(moved.New);
        foreach (var (u, _) in directives.Where(d => IsGlobal(d.Node) && dead.Contains(d.Namespace)))
        {
            changes.Add(replaceGlobal ? new TextChange(u.Name!.Span, moved.New) : new TextChange(TextSpan.FromBounds(u.SpanStart, u.FullSpan.End), ""));
            replaceGlobal = false;
        }
        var locals = directives.Where(d => !IsGlobal(d.Node)).ToList();
        // Inside the namespace a using of it says nothing; it stays when code outside (assembly attributes) may rely on it.
        var obsolete = locals.Where(d => dead.Contains(d.Namespace) || (isMovedFile && d.Namespace == moved.New && root.AttributeLists.Count == 0)).Select(d => d.Node).ToList();
        EditUsings(root, locals.Select(d => d.Node).ToList(), obsolete, needed, eol, changes);
        return changes.OrderBy(c => c.Span.Start).ThenBy(c => c.Span.Length).ToList();
    }

    private static bool LostSight(string ns, Moved moved) => ns.Length > 0 && IsSelfOrParent(ns, moved.Old) && !IsSelfOrParent(ns, moved.New);

    private static bool InNamespace(SyntaxNode node, string ns) =>
        IsSelfOrParent(ns, string.Join('.', node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString())));

    private static void EditUsings(CompilationUnitSyntax root, List<UsingDirectiveSyntax> all, List<UsingDirectiveSyntax> obsolete, SortedSet<string> needed, string eol, List<TextChange> changes)
    {
        var add = new Queue<string>(needed);
        var kept = all.Except(obsolete).ToList();
        foreach (var u in obsolete)
        {
            if (add.TryDequeue(out var name)) { changes.Add(new TextChange(u.Name!.Span, name)); kept.Add(u); continue; }
            var end = u.FullSpan.End;
            // The blank line between the usings and the code goes with the last of them.
            if (all.Count == obsolete.Count && u == obsolete[^1])
            {
                var text = root.ToFullString();
                if (string.CompareOrdinal(text, end, eol, 0, eol.Length) == 0) end += eol.Length;
            }
            changes.Add(new TextChange(TextSpan.FromBounds(u.SpanStart, end), ""));
        }
        if (add.Count == 0) return;

        if (kept.Count == 0)
        {
            // After global usings; before the namespace but below a licence header; above everything when the file starts with a type.
            var last = root.Usings.LastOrDefault();
            var block = string.Concat(add.Select(n => $"using {n};{eol}"));
            if (last is not null) { changes.Add(new TextChange(new TextSpan(last.FullSpan.End, 0), block)); return; }
            var position = root.Members.FirstOrDefault() is BaseNamespaceDeclarationSyntax ns && root.AttributeLists.Count == 0 ? ns.SpanStart : 0;
            changes.Add(new TextChange(new TextSpan(position, 0), block + eol));
            return;
        }
        // Next to the existing ones, in the usual order (System first, then by name).
        var container = kept.Any(u => u.Parent == root) ? root : kept[0].Parent;
        var anchors = kept.Where(u => u.Parent == container).OrderBy(u => u.SpanStart).ToList();
        foreach (var group in add.GroupBy(name => anchors.Find(u => Compare(u.Name!.ToString(), name) > 0)))
        {
            var column = (group.Key ?? anchors[^1]).GetLocation().GetLineSpan().StartLinePosition.Character;
            var indent = new string(' ', column);
            changes.Add(group.Key is { } before
                ? new TextChange(new TextSpan(before.SpanStart, 0), string.Concat(group.Select(n => $"using {n};{eol}{indent}")))
                : new TextChange(new TextSpan(anchors[^1].Span.End, 0), string.Concat(group.Select(n => $"{eol}{indent}using {n};"))));
        }
    }

    private static int Compare(string a, string b)
    {
        static bool System(string n) => n == "System" || n.StartsWith("System.", StringComparison.Ordinal);
        return System(a) != System(b) ? (System(a) ? -1 : 1) : string.CompareOrdinal(a, b);
    }
}

using Ass.Application.Common;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>
/// Moves C# files inside their project and lets their namespaces follow the folders: the namespace declaration, using directives and qualified
/// names are updated in every project that can see the types. All edits are plain text changes, so formatting is untouched. The files move one
/// after another, each in the solution the moves before it produced. The end result is checked twice against the loaded solution: it must
/// compile, and every name in the files concerned must still mean the same symbol as before.
/// </summary>
internal static class MoveFiles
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

    /// <summary>One file of the call. From and To are absolute.</summary>
    private sealed record Item(DocumentId Id, string From, string To, string? Namespace);

    /// <summary>
    /// The solution after one file moved, or several that hold the parts of a partial type. Moved is null when the namespace stays; Scanned and
    /// Projects are what the move may have affected.
    /// </summary>
    private sealed record Step(IReadOnlyList<Item> Items, Solution Solution, string Note, Moved? Moved, IReadOnlyList<DocumentId> Scanned, IReadOnlyList<ProjectId> Projects);

    /// <summary>What a file declares. New is null or equal to Old when only the path changes; Note says why.</summary>
    private sealed record Source(Item Item, SemanticModel Model, IReadOnlyList<Project> Owners, string Old, string? New, IReadOnlyList<INamedTypeSymbol> Types, string? Note);

    private const int MaxFiles = 100;

    public static async Task<Result<ChangePlan>> RunAsync(OperationContext ctx, IReadOnlyList<FileMove> moves, CancellationToken ct)
    {
        var original = ctx.Lease.Solution;
        var refusals = new List<(int, Error)>();
        var notes = new List<string>();
        var items = new List<Item>();
        for (var i = 0; i < moves.Count; i++)
        {
            var expanded = Expand(ctx, moves[i], notes);
            if (expanded.IsFailure) refusals.Add((i, expanded.Error!)); else items.AddRange(expanded.Value);
        }
        if (refusals.Count > 0) return Result<ChangePlan>.Fail(Batch.Refused(refusals, moves.Count));
        if (items.Count > MaxFiles) return Unsupported($"This would move {items.Count} files; at most {MaxFiles} are possible in one call.");
        if (items.GroupBy(f => f.From).FirstOrDefault(g => g.Count() > 1) is { } twice) return Unsupported($"'{ctx.Root.ToRelative(twice.Key)}' would move twice.");

        // ---- one file after another, the deepest folders first: a namespace is empty, and a using of it can follow, only when those below it are gone
        var after = original;
        var moved = new List<Moved>();
        var scanned = new HashSet<DocumentId>();
        var projects = new HashSet<ProjectId>();
        var waiting = items.ToDictionary(f => f.From, StringComparer.Ordinal);
        foreach (var i in Enumerable.Range(0, items.Count).OrderByDescending(n => items[n].From.Count(c => c == Path.DirectorySeparatorChar)))
        {
            if (!waiting.ContainsKey(items[i].From)) continue;   // moved with another part of its type
            var step = await MoveAsync(ctx, after, items[i], waiting, ct);
            if (step.IsFailure)
            {
                var error = step.Error!;
                refusals.Add((i, items.Count == 1 ? error : Error.Of(error.Code, $"{ctx.Root.ToRelative(items[i].From)}: {error.Message}")));
                continue;
            }
            after = step.Value.Solution;
            foreach (var item in step.Value.Items) waiting.Remove(item.From);
            if (step.Value.Moved is { } m) moved.Add(m);
            if (!notes.Contains(step.Value.Note)) notes.Add(step.Value.Note);
            scanned.UnionWith(step.Value.Scanned);
            projects.UnionWith(step.Value.Projects);
        }
        if (refusals.Count > 0) return Result<ChangePlan>.Fail(Batch.Refused(refusals.OrderBy(r => r.Item1).ToList(), items.Count, "file", "files"));
        if (moved.Count > 1) after = await WithoutLeftoverUsingsAsync(original, after, scanned, ct);

        if (await CheckAsync(ctx, original, after, moved, scanned, projects, ct) is { } broken) return Result<ChangePlan>.Fail(broken);

        // ---- the difference between the two solutions
        var targets = items.ToDictionary(f => f.From, f => f.To, StringComparer.Ordinal);
        var edits = new List<PlannedEdit>();
        foreach (var id in scanned)
        {
            var path = original.GetDocument(id)!.FilePath!;
            if (!targets.ContainsKey(path) && await ChangedTextAsync(original, after, id, ct) is { } text) edits.Add(new PlannedEdit(path, text));
        }
        var renames = new List<PlannedRename>();
        foreach (var item in items) renames.Add(new PlannedRename(item.From, item.To, await ChangedTextAsync(original, after, item.Id, ct)));
        return ChangePlan.Of(edits: edits.OrderBy(e => e.AbsolutePath, StringComparer.Ordinal), renames: renames) with { Note = string.Join(" ", notes) };
    }

    private static async Task<string?> ChangedTextAsync(Solution before, Solution after, DocumentId id, CancellationToken ct)
    {
        var text = await after.GetDocument(id)!.GetTextAsync(ct);
        return text.ContentEquals(await before.GetDocument(id)!.GetTextAsync(ct)) ? null : text.ToString();
    }

    /// <summary>The files of an entry: the file itself, or every C# file of the workspace below the folder.</summary>
    private static Result<List<Item>> Expand(OperationContext ctx, FileMove move, List<string> notes)
    {
        var source = ctx.Root.Resolve(move.Path);
        if (source.IsFailure) return Result<List<Item>>.Fail(source.Error!);
        var isFolder = Directory.Exists(source.Value);
        if (!isFolder && ctx.GetDocument(move.Path) is { IsFailure: true } missing) return Result<List<Item>>.Fail(missing.Error!);
        var target = ctx.Root.Resolve(move.Destination);
        if (target.IsFailure) return Result<List<Item>>.Fail(target.Error!);
        if (!isFolder)
        {
            var doc = ctx.GetDocument(move.Path).Value;
            return new List<Item> { new(doc.Id, doc.FilePath!, target.Value, move.NewNamespace?.Trim()) };
        }

        if (move.NewNamespace is not null) return Result<List<Item>>.Fail("refactoring.unsupported", "new_namespace is for a single file; a folder follows its new path.");
        var files = ctx.Lease.Solution.Projects.Where(p => p.Language == LanguageNames.CSharp).SelectMany(p => p.Documents)
            .Where(d => d.FilePath is not null && IsUnder(d.FilePath, source.Value) && !IsBuildOutput(d.Project, d.FilePath))
            .DistinctBy(d => d.FilePath).OrderBy(d => d.FilePath, StringComparer.Ordinal)
            .Select(d => new Item(d.Id, d.FilePath!, Path.Combine(target.Value, Path.GetRelativePath(source.Value, d.FilePath!)), null)).ToList();
        if (files.Count == 0) return Result<List<Item>>.Fail("file.not_in_workspace", $"'{move.Path}' holds no C# file of the loaded workspace.");

        var known = files.Select(f => f.From).ToHashSet(StringComparer.Ordinal);
        var others = Directory.EnumerateFiles(source.Value, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(f => !known.Contains(f)).Select(f => Path.GetRelativePath(source.Value, f))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")).Order(StringComparer.Ordinal).ToList();
        if (others.Count > 0)
            notes.Add($"{others.Count} other file(s) in '{move.Path}' stay there: {string.Join(", ", others.Take(5))}{(others.Count > 5 ? ", ..." : "")}.");
        return files;
    }

    private static async Task<Result<Source>> ReadAsync(OperationContext ctx, Solution solution, Item item, CancellationToken ct)
    {
        static Result<Source> No(string message) => Result<Source>.Fail("refactoring.unsupported", message);
        var doc = solution.GetDocument(item.Id)!;
        if (Check(ctx, doc.Project, item.From, item.To) is { } refused) return Result<Source>.Fail(refused);

        var owners = solution.GetDocumentIdsWithFilePath(item.From).Select(id => solution.GetProject(id.ProjectId)!).ToList();
        if (owners.Any(p => p.FilePath != doc.Project.FilePath))
            return No($"'{ctx.Root.ToRelative(item.From)}' is compiled into more than one project.");

        var root = (CompilationUnitSyntax)(await doc.GetSyntaxRootAsync(ct))!;
        var model = (await doc.GetSemanticModelAsync(ct))!;
        var namespaces = root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<BaseNamespaceDeclarationSyntax>().ToList();
        if (namespaces.Count > 1) return No("The file declares several namespaces.");
        if (namespaces.Count == 0)
            return item.Namespace is null
                ? new Source(item, model, owners, "", null, [], "The file declares no namespace; only the file moves.")
                : No("The file declares no namespace that could be changed.");

        var declaration = namespaces[0];
        var oldNs = Name((INamespaceSymbol)model.GetDeclaredSymbol(declaration, ct)!);
        var newNs = item.Namespace ?? Derive(doc.Project, oldNs, item.From, item.To);
        if (newNs is null || newNs == oldNs)
            return new Source(item, model, owners, oldNs, newNs, [],
                newNs is null ? $"Namespace '{oldNs}' does not follow the folders and is kept; pass new_namespace to change it." : $"Namespace '{oldNs}' is kept.");
        if (!newNs.Split('.').All(IsPlainIdentifier))
            return Result<Source>.Fail("refactoring.invalid_name", $"'{newNs}' is not a valid namespace.");
        var types = declaration.Members.Where(m => m is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
            .Select(m => model.GetDeclaredSymbol(m, ct)).OfType<INamedTypeSymbol>().ToList();
        return new Source(item, model, owners, oldNs, newNs, types, null);
    }

    /// <summary>The file and, when it declares a partial type, the files of the other parts: they can only change their namespace together.</summary>
    private static async Task<Result<List<Source>>> WithPartsAsync(OperationContext ctx, Solution solution, Source first, IReadOnlyDictionary<string, Item> waiting, CancellationToken ct)
    {
        static Result<List<Source>> No(string message) => Result<List<Source>>.Fail("refactoring.unsupported", message);
        var group = new List<Source> { first };
        for (var n = 0; n < group.Count; n++)
            foreach (var type in group[n].Types)
                foreach (var reference in type.DeclaringSyntaxReferences)
                {
                    // Parts written by a source generator are generated again for the new namespace; hand-written ones would be torn apart.
                    if (solution.GetDocument(reference.SyntaxTree) is not { FilePath: { } path } document || document is SourceGeneratedDocument || group.Any(g => g.Item.From == path)) continue;
                    if (!waiting.TryGetValue(path, out var item))
                        return No($"'{type.Name}' is a partial type with a part in '{ctx.Root.ToRelative(path)}'; its namespace can only change when all parts move in the same call.");
                    var part = await ReadAsync(ctx, solution, item, ct);
                    if (part.IsFailure) return Result<List<Source>>.Fail(part.Error!);
                    if (part.Value.New != first.New)
                        return No($"The parts of the partial type '{type.Name}' would end up in different namespaces ('{first.New}' and '{part.Value.New ?? part.Value.Old}').");
                    group.Add(part.Value);
                }
        return group;
    }

    private static async Task<Result<Step>> MoveAsync(OperationContext ctx, Solution solution, Item item, IReadOnlyDictionary<string, Item> waiting, CancellationToken ct)
    {
        var first = await ReadAsync(ctx, solution, item, ct);
        if (first.IsFailure) return Result<Step>.Fail(first.Error!);
        if (first.Value is { Note: { } note }) return new Step([item], WithPath(solution, item.From, item.To), note, null, [], []);
        var read = await WithPartsAsync(ctx, solution, first.Value, waiting, ct);
        if (read.IsFailure) return Result<Step>.Fail(read.Error!);
        var group = read.Value;

        var (oldNs, newNs, model) = (first.Value.Old, first.Value.New!, first.Value.Model);
        var types = group.SelectMany(g => g.Types).DistinctBy(t => t.MetadataName).ToList();
        foreach (var type in types)
            if (Find(model.Compilation, newNs)?.GetTypeMembers(type.Name, type.Arity).Any() == true)
                return Result<Step>.Fail("refactoring.name_conflict", $"A type named '{type.Name}' already exists in namespace '{newNs}'.");
        var from = group.Select(g => g.Item.From).ToHashSet(StringComparer.Ordinal);
        var owners = group.SelectMany(g => g.Owners).DistinctBy(p => p.Id).ToList();
        var moved = new Moved(oldNs, newNs, model.Compilation.AssemblyName ?? "", types.Select(t => t.MetadataName).ToHashSet(StringComparer.Ordinal));
        var words = types.SelectMany(t => t.GetMembers().OfType<IMethodSymbol>().Where(m => m.IsExtensionMethod).Select(m => m.Name).Append(TrimAttribute(t.Name)))
            .Append(oldNs.Split('.')[^1]).ToHashSet(StringComparer.Ordinal);

        // ---- plan the edits of every project that can see the types
        var graph = solution.GetProjectDependencyGraph();
        var projects = owners.Select(p => p.Id).Concat(owners.SelectMany(p => graph.GetProjectsThatTransitivelyDependOnThisProject(p.Id))).Distinct()
            .Select(id => solution.GetProject(id)!).Where(p => p.Language == LanguageNames.CSharp).ToList();
        var scanned = new List<(DocumentId Id, string Path, SourceText Text)>();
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

            var affected = new List<(Document Document, string Path, SourceText Text)>();
            foreach (var d in project.Documents)
            {
                ct.ThrowIfCancellationRequested();
                if (d.FilePath is null || seen.Contains(d.FilePath) || IsBuildOutput(project, d.FilePath)) continue;
                var text = await d.GetTextAsync(ct);
                var content = text.ToString();
                if (!from.Contains(d.FilePath) && !projectWords.Any(w => content.Contains(w, StringComparison.Ordinal))) continue;
                seen.Add(d.FilePath);
                affected.Add((d, d.FilePath, text));
            }
            // Every file is planned against the same compilation, so all of them can be analysed side by side.
            scanned.AddRange(await Bounded.ComputeAsync(affected, Bounded.Files, async (a, token) =>
            {
                var changes = await EditsAsync(a.Document, from.Contains(a.Path) ? null : words, moved, dead, globals, newIsGlobal, TextFormat.DetectLineEnding(a.Text.ToString()), token);
                return (a.Document.Id, a.Path, changes.Count == 0 ? a.Text : a.Text.WithChanges(changes));
            }, ct));
        }

        var after = solution;
        foreach (var (_, path, text) in scanned)
            foreach (var id in solution.GetDocumentIdsWithFilePath(path)) after = after.WithDocumentText(id, text);
        foreach (var g in group) after = WithPath(after, g.Item.From, g.Item.To);
        return new Step(group.Select(g => g.Item).ToList(), after, $"Namespace '{oldNs}' becomes '{newNs}'.", moved, scanned.Select(s => s.Id).ToList(), projects.Select(p => p.Id).ToList());
    }

    private static Solution WithPath(Solution solution, string from, string to)
    {
        foreach (var id in solution.GetDocumentIdsWithFilePath(from))
            solution = solution.WithDocumentFilePath(id, to).WithDocumentName(id, Path.GetFileName(to));
        return solution;
    }

    /// <summary>
    /// Files that move together import each other's old or new namespace for a moment. What the call added itself and nothing needs in the end
    /// goes again; unused directives that were there before are left alone.
    /// </summary>
    private static async Task<Solution> WithoutLeftoverUsingsAsync(Solution original, Solution after, IEnumerable<DocumentId> scanned, CancellationToken ct)
    {
        var cleaned = await Bounded.ComputeAsync(scanned.ToList(), Bounded.Files, CleanAsync, ct);
        var result = after;
        foreach (var (path, text) in cleaned.OfType<(string, SourceText)>())
            foreach (var linked in after.GetDocumentIdsWithFilePath(path)) result = result.WithDocumentText(linked, text);
        return result;

        async Task<(string Path, SourceText Text)?> CleanAsync(DocumentId id, CancellationToken ct)
        {
            if (await ChangedTextAsync(original, after, id, ct) is not { } content) return null;
            var before = UsingsOf((CompilationUnitSyntax)(await original.GetDocument(id)!.GetSyntaxRootAsync(ct))!).Select(u => u.Name!.ToString()).ToHashSet(StringComparer.Ordinal);
            var document = after.GetDocument(id)!;
            var root = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync(ct))!;
            var usings = UsingsOf(root);
            if (usings.All(u => before.Contains(u.Name!.ToString()))) return null;
            // CS8019: unnecessary using directive.
            var unused = (await document.GetSemanticModelAsync(ct))!.GetDiagnostics(cancellationToken: ct).Where(d => d.Id == "CS8019").Select(d => d.Location.SourceSpan).ToHashSet();
            var obsolete = usings.Where(u => unused.Contains(u.Span) && !before.Contains(u.Name!.ToString())).ToList();
            if (obsolete.Count == 0) return null;
            var changes = new List<TextChange>();
            EditUsings(root, usings, obsolete, [], TextFormat.DetectLineEnding(content), changes);
            return (document.FilePath!, (await document.GetTextAsync(ct)).WithChanges(changes));
        }
    }

    private static List<UsingDirectiveSyntax> UsingsOf(CompilationUnitSyntax root) =>
        root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().Where(u => IsPlain(u) && !IsGlobal(u)).ToList();

    /// <summary>The first thing that is wrong with the end result, or null.</summary>
    private static async Task<Error?> CheckAsync(OperationContext ctx, Solution original, Solution after, List<Moved> moved, HashSet<DocumentId> scanned,
        HashSet<ProjectId> projects, CancellationToken ct)
    {
        var what = moved.Count == 1 ? $"Changing the namespace from '{moved[0].Old}' to '{moved[0].New}'" : "Moving these files together";
        // One project after another: the compiler already uses all cores for one.
        foreach (var id in projects)
        {
            var compilation = await after.GetProject(id)!.GetCompilationAsync(ct);
            if (compilation is not null && await GeneratorSupport.FirstNewErrorAsync(original.GetProject(id)!, compilation, ct) is { } error)
                return Error.Of("refactoring.invalid_result",
                    $"{what} would introduce a compile error ({error.Id}: {error.GetMessage()}{(error.Location.SourceTree?.FilePath is { Length: > 0 } where ? " in " + ctx.Root.ToRelative(where) : "")}); not generated.");
        }
        var changed = await Bounded.ComputeAsync(scanned.ToList(), Bounded.Files, async (id, token) =>
            (await MeaningsAsync(original.GetDocument(id)!, [], token)).SequenceEqual(await MeaningsAsync(after.GetDocument(id)!, moved, token)) ? null : original.GetDocument(id)!.FilePath, ct);
        if (changed.FirstOrDefault(p => p is not null) is { } file)
            return Error.Of("refactoring.invalid_result", $"{what} would make a name in '{ctx.Root.ToRelative(file)}' refer to something else; not generated.");
        return null;
    }

    // ------------------------------------------------------------------ checks and naming
    private static Result<ChangePlan> Unsupported(string message) => Result<ChangePlan>.Fail("refactoring.unsupported", message);

    private static Error? Check(OperationContext ctx, Project project, string from, string to)
    {
        var rel = ctx.Root.ToRelative(to);
        if (string.Equals(from, to, StringComparison.Ordinal)) return Error.Of("refactoring.no_changes", "Source and destination are the same file.");
        if (File.Exists(to) || Directory.Exists(to))
            return Error.Of("refactoring.target_exists", $"Target '{rel}' already exists. The destination is the complete new file path; existing files are never overwritten.");
        if (project.Solution.GetDocumentIdsWithFilePath(to).Any()) return Error.Of("refactoring.target_exists", $"Another file of this call already moves to '{rel}'.");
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

    /// <summary>What every name of a document means; the types in <paramref name="moved"/> count as if they were still in their old namespace.</summary>
    private static async Task<List<string>> MeaningsAsync(Document document, List<Moved> moved, CancellationToken ct)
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
            var ns = moved.Find(m => m.Contains(symbol, m.New))?.Old ?? Name(Outermost(symbol)?.ContainingNamespace);
            list.Add($"{ns}|{symbol.Kind}|{symbol.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)}");
        }
        return list;
    }

    private static bool IsNamespaceName(SyntaxNode node) =>
        node.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>() is { } ns && ns.Name.FullSpan.Contains(node.FullSpan);

    // ------------------------------------------------------------------ edits
    /// <summary>
    /// The edits of one file. <paramref name="names"/> is null for a file that moves; in any other file only names of the moved types and their
    /// extension methods matter, and the many others are not looked up.
    /// </summary>
    private static async Task<List<TextChange>> EditsAsync(Document document, HashSet<string>? names, Moved moved, List<string> dead, HashSet<string> globals,
        bool newIsGlobal, string eol, CancellationToken ct)
    {
        var isMovedFile = names is null;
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
            if (names is not null && !names.Contains(TrimAttribute(node.Identifier.ValueText)) && !names.Contains(node.Identifier.ValueText)) continue;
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

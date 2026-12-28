using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Roslyn.Navigation;

/// <summary>
/// Builds the repo map syntactically from the loaded solution (no semantic model, no bodies) and caches it per
/// workspace version: the cache key is the <see cref="Solution"/> instance, which changes when the workspace is
/// reloaded or when an edit is pushed into it. After an edit only the changed documents are collected again.
/// </summary>
internal sealed class RoslynRepoMap(IWorkspaceService workspace, IWorkspaceRoot root, ILogger<RoslynRepoMap> log) : IRepoMapSource
{
    private const int MaxMembersPerType = 40;
    private const int MaxMemberChars = 140;
    // Weak key: a strong reference would keep a retired solution (with all its compilations) alive after a reload.
    private WeakReference<Solution>? _cachedFor;
    private RepoMap? _cached;
    // Per document, keyed by its syntax root: an edit changes one root, so only that file is collected again.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyntaxNode, IReadOnlyList<RepoMapType>> _types = new();

    public async Task<Result<RepoMap>> GetAsync(CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var sln = lease.Solution;
            if (_cached is not null && _cachedFor is not null && _cachedFor.TryGetTarget(out var cachedFor) && ReferenceEquals(cachedFor, sln)) return Result<RepoMap>.Ok(_cached);
            var map = await BuildAsync(sln, ct).ConfigureAwait(false);
            if (map.Projects.Count == 0) return Result<RepoMap>.Fail("repo_map.no_csharp", "The workspace has no C# projects; repo_map only supports C# solutions. Use glob/grep/read_file instead.");
            _cachedFor = new WeakReference<Solution>(sln);
            _cached = map;
            return Result<RepoMap>.Ok(map);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("RepoMap failed: {Message}", ex.Message); return Mapping.FromException<RepoMap>(ex); }
    }

    private async Task<RepoMap> BuildAsync(Solution sln, CancellationToken ct)
    {
        var projects = new List<RepoMapProject>();
        // A multi-targeted project is in the solution once per target framework ("Lib(net8.0)", "Lib(net10.0)", same project file):
        // the map shows it once, with the files of all its targets.
        foreach (var targets in sln.Projects.Where(p => p.Language == LanguageNames.CSharp).GroupBy(p => p.FilePath ?? p.Name).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var p = targets.First();
            var files = new List<RepoMapFile>();
            foreach (var d in targets.SelectMany(t => t.Documents).Where(d => d.FilePath is not null && !IsGenerated(d.FilePath))
                .DistinctBy(d => d.FilePath).OrderBy(d => d.FilePath, StringComparer.Ordinal))
            {
                var tree = await d.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (tree is not CompilationUnitSyntax cu) continue;
                if (!_types.TryGetValue(cu, out var types))
                {
                    var collected = new List<RepoMapType>();
                    Collect(cu.Members, collected);
                    types = collected;
                    _types.AddOrUpdate(cu, types);
                }
                if (types.Count > 0) files.Add(new RepoMapFile(Rel(d.FilePath!), types));
            }
            var refs = targets.SelectMany(t => t.ProjectReferences).Select(r => sln.GetProject(r.ProjectId)).OfType<Project>().Select(PlainName).Distinct().Order().ToList();
            projects.Add(new RepoMapProject(PlainName(p), p.FilePath is null ? p.Name : Rel(p.FilePath), TargetFramework(p), refs, files));
        }
        return new RepoMap(projects);
    }

    /// <summary>The project name without the "(net10.0)" Roslyn appends for each target of a multi-targeted project.</summary>
    private static string PlainName(Project p) => p.FilePath is not null && p.Name.EndsWith(')') && p.Name.IndexOf('(') is > 0 and var open ? p.Name[..open] : p.Name;

    private string Rel(string absolute) => root.ToRelative(absolute).Replace('\\', '/');

    private static bool IsGenerated(string path) => Ass.Application.Common.GeneratedCode.IsGenerated(path);

    private static string TargetFramework(Project p)
    {
        try
        {
            if (p.FilePath is { } f && File.Exists(f))
            {
                var doc = System.Xml.Linq.XDocument.Load(f);
                var v = doc.Descendants().FirstOrDefault(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks")?.Value.Trim();
                if (!string.IsNullOrEmpty(v)) return v;
            }
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException) { }
        var open = p.Name.IndexOf('(');
        return open >= 0 && p.Name.EndsWith(')') ? p.Name[(open + 1)..^1] : "(unknown)";
    }

    private static void Collect(SyntaxList<MemberDeclarationSyntax> members, List<RepoMapType> into)
    {
        foreach (var m in members)
        {
            switch (m)
            {
                case BaseNamespaceDeclarationSyntax ns: Collect(ns.Members, into); break;
                case BaseTypeDeclarationSyntax t when IsVisibleType(t.Modifiers): into.Add(ToType(t)); break;
                case DelegateDeclarationSyntax d when IsVisibleType(d.Modifiers):
                    into.Add(new RepoMapType(d.Identifier.Text, Clip($"{Access(d.Modifiers)} delegate {d.ReturnType} {d.Identifier}{d.TypeParameterList}{d.ParameterList}"), [], 0));
                    break;
            }
        }
    }

    private static bool IsVisibleType(SyntaxTokenList mods) => !mods.Any(SyntaxKind.PrivateKeyword) && !mods.Any(SyntaxKind.ProtectedKeyword);

    private static string Access(SyntaxTokenList mods) => mods.Any(SyntaxKind.PublicKeyword) ? "public" : "internal";

    private static RepoMapType ToType(BaseTypeDeclarationSyntax t)
    {
        var mods = string.Join(' ', t.Modifiers.Where(x => x.Kind() is SyntaxKind.StaticKeyword or SyntaxKind.AbstractKeyword or SyntaxKind.SealedKeyword or SyntaxKind.ReadOnlyKeyword).Select(x => x.Text));
        var (keyword, tp, ps) = t switch
        {
            InterfaceDeclarationSyntax i => ("interface", i.TypeParameterList?.ToString(), null),
            StructDeclarationSyntax s => ("struct", s.TypeParameterList?.ToString(), null),
            RecordDeclarationSyntax r => (r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record", r.TypeParameterList?.ToString(), r.ParameterList?.ToString()),
            EnumDeclarationSyntax => ("enum", null, null),
            ClassDeclarationSyntax c => ("class", c.TypeParameterList?.ToString(), null),
            _ => ("type", null, null),
        };
        var sig = $"{Access(t.Modifiers)} {(mods.Length > 0 ? mods + " " : "")}{keyword} {t.Identifier.Text}{tp}{ps}{(t.BaseList is null ? "" : " " + t.BaseList.ToString().Trim())}";
        var members = new List<string>();
        var more = 0;
        if (t is EnumDeclarationSyntax e) members.Add(Clip(string.Join(", ", e.Members.Select(x => x.Identifier.Text))));
        else if (t is TypeDeclarationSyntax td)
        {
            foreach (var m in td.Members)
            {
                if (Member(m, td is InterfaceDeclarationSyntax) is not { } s) continue;
                if (members.Count >= MaxMembersPerType) more++; else members.Add(s);
            }
        }
        return new RepoMapType(t.Identifier.Text, Clip(Squash(sig)), members, more);
    }

    private static string? Member(MemberDeclarationSyntax m, bool inInterface)
    {
        var mods = m.Modifiers;
        var visible = inInterface ? !mods.Any(SyntaxKind.PrivateKeyword) : mods.Any(x => x.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.InternalKeyword);
        if (!visible) return null;
        var kw = string.Join(' ', mods.Where(x => x.Kind() is SyntaxKind.StaticKeyword or SyntaxKind.AbstractKeyword or SyntaxKind.VirtualKeyword or SyntaxKind.OverrideKeyword or SyntaxKind.ConstKeyword).Select(x => x.Text));
        var pre = kw.Length > 0 ? kw + " " : "";
        string? s = m switch
        {
            MethodDeclarationSyntax md when md.ExplicitInterfaceSpecifier is null => $"{pre}{md.ReturnType} {md.Identifier}{md.TypeParameterList}{md.ParameterList}",
            ConstructorDeclarationSyntax c => $"{c.Identifier}{c.ParameterList}",
            PropertyDeclarationSyntax p when p.ExplicitInterfaceSpecifier is null => $"{pre}{p.Type} {p.Identifier} {Accessors(p.AccessorList, p.ExpressionBody)}",
            IndexerDeclarationSyntax ix => $"{ix.Type} this{ix.ParameterList} {Accessors(ix.AccessorList, ix.ExpressionBody)}",
            FieldDeclarationSyntax f => $"{pre}{f.Declaration.Type} {string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.Text))}",
            EventFieldDeclarationSyntax ef => $"event {ef.Declaration.Type} {string.Join(", ", ef.Declaration.Variables.Select(v => v.Identifier.Text))}",
            EventDeclarationSyntax ev => $"event {ev.Type} {ev.Identifier}",
            _ => null,
        };
        return s is null ? null : Clip(Squash(s));
    }

    private static string Accessors(AccessorListSyntax? list, ArrowExpressionClauseSyntax? arrow)
    {
        if (list is null) return arrow is null ? "{ }" : "{ get; }";
        return "{ " + string.Join(" ", list.Accessors.Select(a =>
            (a.Modifiers.Count > 0 ? a.Modifiers.ToString() + " " : "") + a.Keyword.Text + ";")) + " }";
    }

    private static string Squash(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Clip(string s) => s.Length <= MaxMemberChars ? s : s[..MaxMemberChars] + "...";
}

#pragma warning disable RS1038, RS1041, RS1036, RS2008, RS1016
using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ass.Infrastructure.Refactoring.Tests;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "TST001";
    private static readonly DiagnosticDescriptor Rule = new(Id, "Class needs marker", "Class {0} needs marker", "Test", DiagnosticSeverity.Warning, true);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxNodeAction(c =>
        {
            var cls = (ClassDeclarationSyntax)c.Node;
            if (!cls.Members.Any()) c.ReportDiagnostic(Diagnostic.Create(Rule, cls.Identifier.GetLocation(), cls.Identifier.Text));
        }, SyntaxKind.ClassDeclaration);
    }
}

/// <summary>Reports only when the whole compilation has been analysed.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CompilationEndAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "TST002";
    private static readonly DiagnosticDescriptor Rule = new(Id, "End", "Type {0} seen at the end", "Test", DiagnosticSeverity.Warning, true,
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            var seen = new System.Collections.Concurrent.ConcurrentBag<INamedTypeSymbol>();
            start.RegisterSymbolAction(c => seen.Add((INamedTypeSymbol)c.Symbol), SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var type in seen) end.ReportDiagnostic(Diagnostic.Create(Rule, type.Locations[0], type.Name));
            });
        });
    }
}

[ExportCodeFixProvider(LanguageNames.CSharp), Shared]
public sealed class TestCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => [TestAnalyzer.Id];
    public override Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var doc = context.Document;
        context.RegisterCodeFix(CodeAction.Create("Add marker", async ct =>
        {
            var root = await doc.GetSyntaxRootAsync(ct);
            var cls = root!.DescendantNodes().OfType<ClassDeclarationSyntax>().First();
            var fixedCls = cls.AddMembers(SyntaxFactory.ParseMemberDeclaration("int Fixed;")!);
            return doc.WithSyntaxRoot(root.ReplaceNode(cls, fixedCls));
        }, "marker"), context.Diagnostics);
        return Task.CompletedTask;
    }
}

/// <summary>Works on the syntax tree alone: TST003 for a "// FIXME" comment, TST004 for a "// HACK" comment.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CommentAnalyzer : DiagnosticAnalyzer
{
    public const string FixmeId = "TST003";
    public const string HackId = "TST004";
    private static readonly DiagnosticDescriptor Fixme = new(FixmeId, "Fixme", "FIXME comment", "Test", DiagnosticSeverity.Warning, true);
    private static readonly DiagnosticDescriptor Hack = new(HackId, "Hack", "HACK comment", "Test", DiagnosticSeverity.Warning, true);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Fixme, Hack];
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxTreeAction(c =>
        {
            foreach (var trivia in c.Tree.GetRoot(c.CancellationToken).DescendantTrivia().Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia)))
            {
                var text = trivia.ToString();
                if (text.Contains("FIXME", StringComparison.Ordinal)) c.ReportDiagnostic(Diagnostic.Create(Fixme, trivia.GetLocation()));
                if (text.Contains("HACK", StringComparison.Ordinal)) c.ReportDiagnostic(Diagnostic.Create(Hack, trivia.GetLocation()));
            }
        });
    }
}

/// <summary>Offers its fixes as a group, the way providers with several variants do: the first variant of the group is the fix.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp), Shared]
public sealed class GroupedCommentFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => [CommentAnalyzer.FixmeId];
    public override Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var doc = context.Document;
        var span = context.Diagnostics[0].Location.SourceSpan;
        CodeAction Variant(string replacement) => CodeAction.Create("Replace with " + replacement, async ct =>
        {
            var text = await doc.GetTextAsync(ct);
            return doc.WithText(text.Replace(span, replacement));
        }, replacement);
        context.RegisterCodeFix(CodeAction.Create("Resolve FIXME", [Variant("// resolved"), Variant("// postponed")], isInlinable: false), context.Diagnostics);
        return Task.CompletedTask;
    }
}

/// <summary>Claims TST004 but never offers an action.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp), Shared]
public sealed class SilentHackFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => [CommentAnalyzer.HackId];
    public override Task RegisterCodeFixesAsync(CodeFixContext context) => Task.CompletedTask;
}

/// <summary>TST005 for every "// OLD" comment; <see cref="OldCommentFix"/> can fix all of them at once.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OldCommentAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "TST005";
    private static readonly DiagnosticDescriptor Rule = new(Id, "Old", "OLD comment", "Test", DiagnosticSeverity.Warning, true);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxTreeAction(c =>
        {
            foreach (var trivia in c.Tree.GetRoot(c.CancellationToken).DescendantTrivia().Where(t => t.ToString() == "// OLD")) c.ReportDiagnostic(Diagnostic.Create(Rule, trivia.GetLocation()));
        });
    }
}

[ExportCodeFixProvider(LanguageNames.CSharp), Shared]
public sealed class OldCommentFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => [OldCommentAnalyzer.Id];
    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;
    public override Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var (doc, span) = (context.Document, context.Span);
        // Another number of lines, so that fixing one occurrence moves the others.
        context.RegisterCodeFix(CodeAction.Create("Renew", async ct => doc.WithText((await doc.GetTextAsync(ct)).Replace(span, "// NEW\n// NEWER")), "renew"), context.Diagnostics);
        return Task.CompletedTask;
    }
}

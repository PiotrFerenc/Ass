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

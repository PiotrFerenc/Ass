using Ass.Application.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ass.Infrastructure.Roslyn.Navigation;

/// <summary>Syntax-only outline: no workspace load needed (AR-3b).</summary>
internal static class OutlineBuilder
{
    public static IReadOnlyList<OutlineNode> Build(string source, CancellationToken ct)
    {
        var root = CSharpSyntaxTree.ParseText(source, cancellationToken: ct).GetRoot(ct);
        return Members(root is CompilationUnitSyntax cu ? cu.Members : []);
    }

    private static List<OutlineNode> Members(IEnumerable<MemberDeclarationSyntax> members)
    {
        var list = new List<OutlineNode>();
        foreach (var m in members)
        {
            switch (m)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    list.Add(Node(ns.Name.ToString(), "Namespace", ns, Members(ns.Members)));
                    break;
                case EnumDeclarationSyntax e:
                    list.Add(Node(e.Identifier.Text, "Enum", e,
                        e.Members.Select(x => Node(x.Identifier.Text, "EnumMember", x, [])).ToList()));
                    break;
                case BaseTypeDeclarationSyntax t:
                    list.Add(Node(t.Identifier.Text, TypeKind(t), t, Members(((TypeDeclarationSyntax)t).Members)));
                    break;
                case DelegateDeclarationSyntax d:
                    list.Add(Node(d.Identifier.Text, "Delegate", d, []));
                    break;
                case MethodDeclarationSyntax md:
                    list.Add(Node(md.Identifier.Text + Params(md.ParameterList), "Method", md, []));
                    break;
                case ConstructorDeclarationSyntax c:
                    list.Add(Node(c.Identifier.Text + Params(c.ParameterList), "Constructor", c, []));
                    break;
                case PropertyDeclarationSyntax p:
                    list.Add(Node(p.Identifier.Text, "Property", p, []));
                    break;
                case IndexerDeclarationSyntax ix:
                    list.Add(Node("this[]", "Indexer", ix, []));
                    break;
                case FieldDeclarationSyntax f:
                    list.AddRange(f.Declaration.Variables.Select(v => Node(v.Identifier.Text, "Field", v, [])));
                    break;
                case EventDeclarationSyntax ev:
                    list.Add(Node(ev.Identifier.Text, "Event", ev, []));
                    break;
                case EventFieldDeclarationSyntax ef:
                    list.AddRange(ef.Declaration.Variables.Select(v => Node(v.Identifier.Text, "Event", v, [])));
                    break;
                case OperatorDeclarationSyntax op:
                    list.Add(Node("operator " + op.OperatorToken.Text, "Operator", op, []));
                    break;
            }
        }
        return list;
    }

    private static string TypeKind(BaseTypeDeclarationSyntax t) => t switch
    {
        InterfaceDeclarationSyntax => "Interface",
        StructDeclarationSyntax => "Struct",
        RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "RecordStruct" : "Record",
        _ => "Class"
    };

    private static string Params(ParameterListSyntax pl) =>
        "(" + string.Join(", ", pl.Parameters.Select(p => p.Type?.ToString() ?? p.Identifier.Text)) + ")";

    private static OutlineNode Node(string name, string kind, SyntaxNode node, IReadOnlyList<OutlineNode> children)
    {
        // The span without leading comments and attributes' trivia: the lines a coverage report can attribute to the declaration.
        var span = node.GetLocation().GetLineSpan();
        return new(name, kind, span.StartLinePosition.Line + 1, children, span.EndLinePosition.Line + 1);
    }
}

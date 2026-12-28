using Ass.Application.Common;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>
/// Collects the declarations of source files and their terms, from syntax alone. A member's text belongs to the member only and a type gets
/// just its own header, comment and attributes: otherwise a type would match everything its members match and push them down.
/// One instance serves one refresh, on any number of threads; it remembers how identifiers split, because the same ones recur everywhere.
/// </summary>
internal sealed class FileIndexer(TermTable terms)
{
    private const int MaxSignatureChars = 220;
    private const int MaxStringChars = 2_000;
    /// <summary>
    /// Comments as plain text (no structured XML trivia to build), and the newest syntax: an unknown construct must not hide a file.
    /// DEBUG is defined because of the usual #if DEBUG; other inactive branches are not indexed.
    /// </summary>
    private static readonly CSharpParseOptions Options = new(LanguageVersion.Preview, DocumentationMode.None, preprocessorSymbols: ["DEBUG"]);

    private readonly ConcurrentDictionary<string, int[]> _identifiers = new(StringComparer.Ordinal);

    public FileIndex Index(string relativePath, string source, CancellationToken ct)
    {
        var tree = CSharpSyntaxTree.ParseText(source, Options, cancellationToken: ct);
        var root = (CompilationUnitSyntax)tree.GetRoot(ct);
        var file = new Collector(this, tree.GetText(ct), ct);
        file.Words(relativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? relativePath[..^3] : relativePath);
        file.TopLevelStatements(root, Path.GetFileNameWithoutExtension(relativePath));
        file.Members(root.Members, "", []);
        return new FileIndex(file.Declarations, [.. file.PathTerms], TestCode.IsTest(relativePath), file.Postings);
    }

    /// <summary>Word terms of an identifier. Single characters are noise (I of an interface, T, i).</summary>
    private int[] Identifier(string identifier) => _identifiers.GetOrAdd(identifier, static (id, table) =>
    {
        var result = new List<int>();
        foreach (var word in SearchText.Split(id))
            if (word.Length > 1) result.Add(table.Id(SearchText.Stem(SearchText.Normalize(word))));
        return [.. result];
    }, terms);

    private sealed class Collector(FileIndexer owner, SourceText text, CancellationToken ct)
    {
        public List<Declaration> Declarations { get; } = [];
        public List<(int Term, uint Posting)> Postings { get; } = [];
        public HashSet<int> PathTerms { get; } = [];
        // Scratch state of the declaration being collected.
        private readonly Dictionary<int, (TermField Fields, int Count)> _found = [];
        private readonly List<string> _words = [];
        private int _nameWords;

        public void Words(string path)
        {
            foreach (var term in owner.Identifier(path)) PathTerms.Add(term);
        }

        public void Members(SyntaxList<MemberDeclarationSyntax> members, string container, string[] outerTypes)
        {
            foreach (var m in members)
            {
                ct.ThrowIfCancellationRequested();
                switch (m)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                        var name = ns.Name.ToString();
                        Words(name);
                        Members(ns.Members, Join(container, name), outerTypes);
                        break;
                    case TypeDeclarationSyntax t:
                        var kind = t switch { InterfaceDeclarationSyntax => "interface", StructDeclarationSyntax => "struct", RecordDeclarationSyntax => "record", _ => "class" };
                        Add(t, t.Identifier, kind, container, outerTypes, HeaderEnd(t.OpenBraceToken, t.SemicolonToken, t));
                        Members(t.Members, Join(container, t.Identifier.ValueText + t.TypeParameterList), [.. outerTypes, t.Identifier.ValueText]);
                        break;
                    case EnumDeclarationSyntax e: Add(e, e.Identifier, "enum", container, outerTypes, HeaderEnd(e.OpenBraceToken, e.SemicolonToken, e)); break;
                    case DelegateDeclarationSyntax d: Add(d, d.Identifier, "delegate", container, outerTypes, d.Span.End); break;
                    case MethodDeclarationSyntax x: Add(x, x.Identifier, "method", container, outerTypes, BodyStart(x)); break;
                    case ConstructorDeclarationSyntax x: Add(x, x.Identifier, "constructor", container, outerTypes, x.Initializer?.SpanStart ?? BodyStart(x)); break;
                    case DestructorDeclarationSyntax x: Add(x, x.Identifier, "method", container, outerTypes, BodyStart(x)); break;
                    case OperatorDeclarationSyntax x: Add(x, x.OperatorToken, "method", container, outerTypes, BodyStart(x), "operator " + x.OperatorToken.Text); break;
                    case ConversionOperatorDeclarationSyntax x: Add(x, x.OperatorKeyword, "method", container, outerTypes, BodyStart(x), "operator " + x.Type); break;
                    case PropertyDeclarationSyntax x: Add(x, x.Identifier, "property", container, outerTypes, x.AccessorList?.SpanStart ?? x.ExpressionBody?.SpanStart ?? x.Span.End); break;
                    case IndexerDeclarationSyntax x: Add(x, x.ThisKeyword, "property", container, outerTypes, x.AccessorList?.SpanStart ?? x.ExpressionBody?.SpanStart ?? x.Span.End); break;
                    case EventDeclarationSyntax x: Add(x, x.Identifier, "event", container, outerTypes, x.AccessorList?.SpanStart ?? x.Span.End); break;
                    case BaseFieldDeclarationSyntax x: Fields(x, container, outerTypes); break;
                }
            }
        }

        /// <summary>A program without a Main method: its statements are one unit named after the file.</summary>
        public void TopLevelStatements(CompilationUnitSyntax root, string fileName)
        {
            var statements = root.Members.OfType<GlobalStatementSyntax>().ToList();
            if (statements.Count == 0) return;
            _found.Clear();
            Name(fileName);
            var length = 0;
            foreach (var s in statements) Tokens(s, default, s.SpanStart, TermField.Body, ref length);
            Finish(fileName, "method", "", "top-level statements", TextSpan.FromBounds(statements[0].SpanStart, statements[^1].Span.End), statements[0].SpanStart, length);
        }

        private void Fields(BaseFieldDeclarationSyntax f, string container, string[] outerTypes)
        {
            foreach (var v in f.Declaration.Variables)
                Add(f, v.Identifier, f is EventFieldDeclarationSyntax ? "event" : "field", container, outerTypes, v.Initializer?.SpanStart ?? v.Span.End, only: f.Declaration.Variables.Count > 1 ? v : null);
        }

        /// <param name="headerEnd">Where the signature ends and the body starts.</param>
        /// <param name="only">One variable of a field with several: the others are not part of this declaration.</param>
        private void Add(MemberDeclarationSyntax node, SyntaxToken identifier, string kind, string container, string[] outerTypes, int headerEnd, string? displayName = null, VariableDeclaratorSyntax? only = null)
        {
            _found.Clear();
            var name = displayName ?? identifier.ValueText;
            Name(name);
            foreach (var type in outerTypes)
            {
                foreach (var term in owner.Identifier(type)) Found(term, TermField.Container);
                Found(owner.Terms.Id(SearchText.WholeKey(SearchText.Normalize(type))), TermField.Container);
            }
            var length = 0;
            // The members of an enum are its content; they are not declarations of their own here.
            Tokens(node, identifier, headerEnd, node is EnumDeclarationSyntax ? TermField.Text : TermField.Body, ref length, only);
            var signatureStart = node.AttributeLists.Count > 0 ? node.AttributeLists[^1].GetLastToken().GetNextToken().SpanStart : node.SpanStart;
            var signature = Squash(Header(node, signatureStart, headerEnd));
            if (only is not null) signature = Squash($"{node.Modifiers} {((BaseFieldDeclarationSyntax)node).Declaration.Type} {only.Identifier.ValueText}");
            Finish(name, kind, container, signature, node.Span, identifier.SpanStart, length);
        }

        /// <summary>Source of the header without the attributes of parameters and the like, which can be longer than the rest of it.</summary>
        private string Header(MemberDeclarationSyntax node, int start, int end)
        {
            if (end <= start) return "";
            var header = text.ToString(TextSpan.FromBounds(start, end));
            if (!header.Contains('[')) return header;
            var attributes = node.DescendantNodes(n => n is not (BlockSyntax or ArrowExpressionClauseSyntax or MemberDeclarationSyntax) || n == node)
                .OfType<AttributeListSyntax>().Where(a => a.SpanStart >= start && a.Span.End <= end).ToList();
            for (var i = attributes.Count - 1; i >= 0; i--) header = header.Remove(attributes[i].SpanStart - start, attributes[i].FullSpan.End - attributes[i].SpanStart);
            return header;
        }

        private void Finish(string name, string kind, string container, string signature, TextSpan span, int nameStart, int length)
        {
            if (Declarations.Count >= FileIndex.MaxDeclarations) return;
            var at = text.Lines.GetLinePosition(nameStart);
            var ordinal = Declarations.Count;
            Declarations.Add(new Declaration(name, kind, container, signature, text.Lines.GetLinePosition(span.Start).Line + 1, text.Lines.GetLinePosition(span.End).Line + 1,
                at.Line + 1, at.Character + 1, (byte)Math.Clamp(_nameWords, 1, 255), length));
            foreach (var (term, (fields, count)) in _found) Postings.Add((term, FileIndex.Pack(ordinal, fields, count)));
        }

        private void Name(string name)
        {
            foreach (var term in owner.Identifier(name)) Found(term, TermField.Name);
            _words.Clear();
            SearchText.Split(name, _words);
            _nameWords = _words.Count(w => w.Length > 1);
            // "timeout" has to find RequestTimeOutPolicy, and "OrderService" IOrderService.
            for (var i = 0; i + 1 < _words.Count; i++) Found(owner.Terms.Id(SearchText.WholeKey(SearchText.Normalize(_words[i] + _words[i + 1]))), TermField.Name);
            Found(owner.Terms.Id(SearchText.WholeKey(string.Concat(_words.Select(SearchText.Normalize)))), TermField.WholeName | TermField.Name);
        }

        private void Tokens(MemberDeclarationSyntax node, SyntaxToken identifier, int headerEnd, TermField body, ref int bodyLength, VariableDeclaratorSyntax? only = null)
        {
            var wholeNode = node is not TypeDeclarationSyntax;
            var first = true;
            foreach (var token in node.DescendantTokens(n => only is null || n is not VariableDeclaratorSyntax || n == only))
            {
                var inHeader = token.SpanStart < headerEnd;
                if (!inHeader && !wholeNode) break;
                if (token.HasLeadingTrivia) Comments(token.LeadingTrivia, first ? TermField.Doc : TermField.Text);
                if (token.HasTrailingTrivia) Comments(token.TrailingTrivia, TermField.Text);
                first = false;
                if (token == identifier) continue;
                switch (token.Kind())
                {
                    case SyntaxKind.IdentifierToken:
                        var ids = owner.Identifier(token.ValueText);
                        foreach (var term in ids) Found(term, inHeader ? TermField.Signature : body);
                        if (!inHeader) bodyLength += ids.Length;
                        break;
                    case SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.Utf8StringLiteralToken
                        or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
                        or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken:
                        Prose(token.ValueText.AsSpan(0, Math.Min(token.ValueText.Length, MaxStringChars)), TermField.Text);
                        break;
                }
            }
        }

        private void Comments(SyntaxTriviaList trivia, TermField field)
        {
            foreach (var t in trivia)
            {
                if (t.Kind() is not (SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
                    or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia)) continue;
                var comment = t.ToString().AsSpan();
                // XML tags are markup, except for what they quote: cref="Order", name="count".
                while (comment.Length > 0)
                {
                    var open = comment.IndexOf('<');
                    var isTag = open >= 0 && open + 1 < comment.Length && (char.IsAsciiLetterLower(comment[open + 1]) || comment[open + 1] == '/');
                    var close = isTag ? comment[open..].IndexOf('>') : -1;
                    if (close < 0) { Prose(comment, field); break; }
                    Prose(comment[..open], field);
                    var tag = comment.Slice(open, close);
                    var quote = tag.IndexOf('"');
                    if (quote >= 0) Prose(tag[(quote + 1)..], field);
                    comment = comment[(open + close + 1)..];
                }
            }
        }

        private void Prose(ReadOnlySpan<char> prose, TermField field)
        {
            _words.Clear();
            SearchText.Split(prose, _words);
            foreach (var w in _words)
                if (w.Length > 1) Found(owner.Terms.Id(SearchText.Stem(SearchText.Normalize(w))), field);
        }

        private void Found(int term, TermField field)
        {
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_found, term, out _);
            entry.Fields |= field;
            if (field == TermField.Body) entry.Count++;
        }

        private static int HeaderEnd(SyntaxToken open, SyntaxToken semicolon, SyntaxNode node) =>
            !open.IsKind(SyntaxKind.None) ? open.SpanStart : !semicolon.IsKind(SyntaxKind.None) ? semicolon.SpanStart : node.Span.End;

        private static int BodyStart(BaseMethodDeclarationSyntax m) => m.Body?.SpanStart ?? m.ExpressionBody?.SpanStart ?? (m.SemicolonToken.IsKind(SyntaxKind.None) ? m.Span.End : m.SemicolonToken.SpanStart);

        private static string Join(string container, string name) => container.Length == 0 ? name : container + "." + name;

        private static string Squash(string s)
        {
            var squashed = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd(';');
            return squashed.Length <= MaxSignatureChars ? squashed : squashed[..MaxSignatureChars] + "...";
        }
    }

    private TermTable Terms => terms;
}

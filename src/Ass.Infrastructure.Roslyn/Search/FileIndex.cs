namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>Where in a declaration a term occurs.</summary>
[Flags]
internal enum TermField : byte
{
    None = 0,
    /// <summary>A word of the name, or two neighbouring words of it written together.</summary>
    Name = 1,
    /// <summary>The complete name.</summary>
    WholeName = 2,
    /// <summary>Names of the containing types.</summary>
    Container = 4,
    /// <summary>Types, parameters, base types, attributes.</summary>
    Signature = 8,
    /// <summary>The comment above the declaration.</summary>
    Doc = 16,
    /// <summary>String literals and comments inside; the members of an enum.</summary>
    Text = 32,
    /// <summary>Identifiers in the body.</summary>
    Body = 64,
    /// <summary>File path and namespace: the same for the whole file, see <see cref="FileIndex.PathTerms"/>.</summary>
    Path = 128,
}

/// <summary>One declaration. Lines and columns are 1-based; the range covers attributes but not the comment above.</summary>
/// <param name="NameWords">Number of words in the name: a match in a short name says more.</param>
/// <param name="BodyLength">Number of terms in the body, for the length normalisation.</param>
internal sealed record Declaration(string Name, string Kind, string Container, string Signature, int StartLine, int EndLine, int NameLine, int NameColumn,
    byte NameWords, int BodyLength)
{
    public bool IsType => Kind is "class" or "interface" or "struct" or "record" or "enum" or "delegate";
}

/// <summary>
/// The searchable form of one source file; immutable. Neither the text nor the syntax tree is kept. Every file is its own little inverted
/// index, so refreshing one file replaces one object and a search, which looks up a handful of terms per file, needs no global structure.
/// </summary>
internal sealed class FileIndex
{
    /// <summary>Declarations beyond this are left out: a posting has 16 bits for the ordinal, and only generated code gets there.</summary>
    public const int MaxDeclarations = 10_000;

    // Parallel arrays sorted by term, then declaration. A posting is ordinal << 16 | field << 8 | occurrences in the body (at most 255).
    private readonly int[] _terms;
    private readonly uint[] _postings;

    public FileIndex(IReadOnlyList<Declaration> declarations, int[] pathTerms, bool isTest, List<(int Term, uint Posting)> postings)
    {
        Declarations = [.. declarations];
        PathTerms = pathTerms;
        IsTest = isTest;
        postings.Sort();
        _terms = new int[postings.Count];
        _postings = new uint[postings.Count];
        for (var i = 0; i < postings.Count; i++) (_terms[i], _postings[i]) = postings[i];
    }

    public Declaration[] Declarations { get; }
    /// <summary>Terms of the path and the namespaces, stored once instead of with every declaration.</summary>
    public int[] PathTerms { get; }
    public bool IsTest { get; }

    public static uint Pack(int declaration, TermField fields, int bodyCount) => (uint)declaration << 16 | (uint)(byte)fields << 8 | (uint)Math.Min(bodyCount, 255);

    public ReadOnlySpan<uint> Find(int term)
    {
        var terms = _terms.AsSpan();
        var at = terms.BinarySearch(term);
        if (at < 0) return [];
        var start = at;
        var end = at + 1;
        while (start > 0 && terms[start - 1] == term) start--;
        while (end < terms.Length && terms[end] == term) end++;
        return _postings.AsSpan(start, end - start);
    }
}

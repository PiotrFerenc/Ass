namespace Ass.Application.Models;

/// <summary>One caller/callee in a call hierarchy. Depth starts at 1; Direction is "caller" or "callee".</summary>
public sealed record CallEntry(int Depth, string Direction, string Symbol, SourceLocation? Location);

/// <summary>Call hierarchy of a method; <see cref="Total"/> is the number of entries found before capping.</summary>
public sealed record CallHierarchy(string Root, IReadOnlyList<CallEntry> Entries, int Total);

/// <summary>Detailed description of one symbol (source or metadata).</summary>
public sealed record SymbolDetails(
    string Name, string Kind, string Signature, string Accessibility, IReadOnlyList<string> Modifiers,
    IReadOnlyList<string> Attributes, string? Summary, string? ContainingType, string? Namespace, string? Assembly, SourceLocation? Location);

public sealed record MemberEntry(string Kind, string Signature, string Accessibility, string DeclaringType);

/// <summary>Members of a type; <see cref="Total"/> is the number of members before capping.</summary>
public sealed record TypeMembers(string TypeName, string Kind, string? Assembly, IReadOnlyList<MemberEntry> Members, int Total);

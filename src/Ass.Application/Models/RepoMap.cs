namespace Ass.Application.Models;

/// <summary>Compact structural map of the solution (projects, files, top-level types and their key members), built without bodies.</summary>
public sealed record RepoMap(IReadOnlyList<RepoMapProject> Projects);

/// <summary>One project: workspace-relative path, target framework(s) and the names of the projects it references.</summary>
public sealed record RepoMapProject(string Name, string Path, string TargetFramework, IReadOnlyList<string> References, IReadOnlyList<RepoMapFile> Files);

public sealed record RepoMapFile(string Path, IReadOnlyList<RepoMapType> Types);

/// <summary>A public/internal top-level type. <see cref="Signature"/> is e.g. "public sealed class Foo : IBar"; <see cref="Members"/> are signatures only; <see cref="MoreMembers"/> counts members left out by the builder.</summary>
public sealed record RepoMapType(string Name, string Signature, IReadOnlyList<string> Members, int MoreMembers = 0);

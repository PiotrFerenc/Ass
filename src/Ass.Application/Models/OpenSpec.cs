namespace Ass.Application.Models;

/// <summary>A current spec: <paramref name="Capability"/> is the folder name under openspec/specs.</summary>
public sealed record OpenSpecSpecInfo(string Capability, int Requirements);

/// <summary>An active (not archived) change under openspec/changes. Tasks are the '- [ ]' / '- [x]' items of tasks.md.</summary>
public sealed record OpenSpecChangeInfo(string Id, bool HasProposal, int TasksDone, int TasksTotal, IReadOnlyList<string> Capabilities);

public sealed record OpenSpecOverview(IReadOnlyList<OpenSpecSpecInfo> Specs, IReadOnlyList<OpenSpecChangeInfo> Changes);

public sealed record OpenSpecIssue(string Path, string Message);

public sealed record OpenSpecValidation(string ChangeId, IReadOnlyList<OpenSpecIssue> Issues)
{
    public bool Valid => Issues.Count == 0;
}

public sealed record OpenSpecArchiveResult(string ArchivedTo, IReadOnlyList<string> UpdatedSpecs, int Added, int Modified, int Removed, int Renamed);

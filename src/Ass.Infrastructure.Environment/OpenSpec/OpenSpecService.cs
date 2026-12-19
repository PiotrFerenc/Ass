using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// OpenSpec workflow over the workspace (see <see cref="IOpenSpec"/>). All paths go through <see cref="WorkspaceRoot"/>.
/// Archiving computes every merged spec in memory first and writes only when the whole change is valid.
/// </summary>
internal sealed partial class OpenSpecService(WorkspaceRoot root, TimeProvider? clock = null) : IOpenSpec
{
    private const string Dir = "openspec";
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$")] private static partial Regex IdRegex();
    [GeneratedRegex(@"^###\s+Requirement:\s*(.+?)\s*$")] private static partial Regex ReqHeader();
    [GeneratedRegex(@"^####\s+Scenario:")] private static partial Regex ScenarioHeader();
    [GeneratedRegex(@"\b(SHALL|MUST)\b")] private static partial Regex Normative();
    [GeneratedRegex(@"^##\s+(ADDED|MODIFIED|REMOVED|RENAMED)\s+Requirements\s*$", RegexOptions.IgnoreCase)] private static partial Regex SectionHeader();
    [GeneratedRegex(@"^\s*-?\s*(FROM|TO):\s*`?###\s+Requirement:\s*(.+?)\s*`?\s*$", RegexOptions.IgnoreCase)] private static partial Regex RenameLine();
    [GeneratedRegex(@"^\s*[-*]\s+\[( |x|X)\]")] private static partial Regex TaskLine();

    private sealed class Req(string name, List<string> lines)
    {
        public string Name { get; set; } = name;
        public List<string> Lines { get; } = lines;
        public string Body => string.Join('\n', Lines.Skip(1));
    }

    private sealed record Parsed(List<string> Prefix, List<Req> Reqs, List<string> Tail);

    private sealed class Delta
    {
        public List<Req> Added { get; } = [];
        public List<Req> Modified { get; } = [];
        public List<Req> Removed { get; } = [];
        public List<(string From, string To)> Renamed { get; } = [];
        public bool Empty => Added.Count + Modified.Count + Removed.Count + Renamed.Count == 0;
    }

    private sealed record Plan(string Id, List<OpenSpecIssue> Issues, Dictionary<string, string> SpecWrites, int Added, int Modified, int Removed, int Renamed, int TasksOpen);

    // ---- list ---------------------------------------------------------------------------------

    public Task<Result<OpenSpecOverview>> ListAsync(CancellationToken ct)
    {
        var dir = Locate(Dir);
        if (dir.IsFailure) return Task.FromResult(Result<OpenSpecOverview>.Fail(dir.Error!));
        if (!Directory.Exists(dir.Value))
            return Task.FromResult(Result<OpenSpecOverview>.Fail("openspec.not_initialized",
                "There is no 'openspec' directory in the workspace. Create openspec/project.md, openspec/specs/ and openspec/changes/ to start using OpenSpec."));

        var specs = new List<OpenSpecSpecInfo>();
        foreach (var d in SubDirs(Path.Combine(dir.Value, "specs")))
            if (ReadText(Path.Combine(d, "spec.md")) is { } t)
                specs.Add(new OpenSpecSpecInfo(Path.GetFileName(d), Parse(t).Reqs.Count));

        var changes = new List<OpenSpecChangeInfo>();
        foreach (var d in SubDirs(Path.Combine(dir.Value, "changes")).Where(d => Path.GetFileName(d) != "archive"))
        {
            var (done, total) = CountTasks(ReadText(Path.Combine(d, "tasks.md")));
            var caps = SubDirs(Path.Combine(d, "specs")).Where(c => File.Exists(Path.Combine(c, "spec.md"))).Select(Path.GetFileName).Cast<string>().ToList();
            changes.Add(new OpenSpecChangeInfo(Path.GetFileName(d), File.Exists(Path.Combine(d, "proposal.md")), done, total, caps));
        }
        return Task.FromResult(Result<OpenSpecOverview>.Ok(new OpenSpecOverview(specs, changes)));
    }

    // ---- validate -----------------------------------------------------------------------------

    public Task<Result<IReadOnlyList<OpenSpecValidation>>> ValidateAsync(string? changeId, CancellationToken ct)
    {
        var ids = new List<string>();
        if (changeId is not null)
        {
            if (!IdRegex().IsMatch(changeId)) return Task.FromResult(Result<IReadOnlyList<OpenSpecValidation>>.Fail("openspec.invalid_id", InvalidId(changeId)));
            ids.Add(changeId);
        }
        else
        {
            var changes = Locate($"{Dir}/changes");
            if (changes.IsFailure) return Task.FromResult(Result<IReadOnlyList<OpenSpecValidation>>.Fail(changes.Error!));
            ids.AddRange(SubDirs(changes.Value).Select(d => Path.GetFileName(d)).Where(n => n != "archive"));
        }

        var results = new List<OpenSpecValidation>();
        foreach (var id in ids)
        {
            var plan = BuildPlan(id);
            if (plan.IsFailure) return Task.FromResult(Result<IReadOnlyList<OpenSpecValidation>>.Fail(plan.Error!));
            results.Add(new OpenSpecValidation(id, plan.Value.Issues));
        }
        return Task.FromResult(Result<IReadOnlyList<OpenSpecValidation>>.Ok(results));
    }

    // ---- archive ------------------------------------------------------------------------------

    public Task<Result<OpenSpecArchiveResult>> ArchiveAsync(string changeId, bool allowOpenTasks, CancellationToken ct)
    {
        if (!IdRegex().IsMatch(changeId)) return Task.FromResult(Result<OpenSpecArchiveResult>.Fail("openspec.invalid_id", InvalidId(changeId)));
        var planResult = BuildPlan(changeId);
        if (planResult.IsFailure) return Task.FromResult(Result<OpenSpecArchiveResult>.Fail(planResult.Error!));
        var plan = planResult.Value;

        if (plan.Issues.Count > 0)
            return Task.FromResult(Result<OpenSpecArchiveResult>.Fail("openspec.invalid",
                "The change is not valid, nothing was archived:\n" + string.Join('\n', plan.Issues.Select(i => $"- {i.Path}: {i.Message}"))));
        if (plan.TasksOpen > 0 && !allowOpenTasks)
            return Task.FromResult(Result<OpenSpecArchiveResult>.Fail("openspec.tasks_open",
                $"{plan.TasksOpen} task(s) in tasks.md are not done. Finish them, or archive anyway with allow_open_tasks=true if the user agrees."));

        var changeDir = Locate($"{Dir}/changes/{changeId}").Value;
        var date = _clock.GetLocalNow().ToString("yyyy-MM-dd");
        var archiveRel = $"{Dir}/changes/archive/{date}-{changeId}";
        var target = root.ResolveForWrite(archiveRel);
        if (target.IsFailure) return Task.FromResult(Result<OpenSpecArchiveResult>.Fail(target.Error!));
        if (Directory.Exists(target.Value))
            return Task.FromResult(Result<OpenSpecArchiveResult>.Fail("openspec.archive_exists", $"'{archiveRel}' already exists."));

        try
        {
            foreach (var (rel, text) in plan.SpecWrites)
            {
                var path = root.ResolveForWrite(rel);
                if (path.IsFailure) return Task.FromResult(Result<OpenSpecArchiveResult>.Fail(path.Error!));
                Directory.CreateDirectory(Path.GetDirectoryName(path.Value)!);
                File.WriteAllText(path.Value, text, Utf8NoBom);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target.Value)!);
            Directory.Move(changeDir, target.Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(Result<OpenSpecArchiveResult>.Fail("openspec.io", $"Archiving failed: {ex.Message}"));
        }
        return Task.FromResult(Result<OpenSpecArchiveResult>.Ok(new OpenSpecArchiveResult(archiveRel, plan.SpecWrites.Keys.Order().ToList(), plan.Added, plan.Modified, plan.Removed, plan.Renamed)));
    }

    // ---- planning (pure except for reads) -----------------------------------------------------

    private Result<Plan> BuildPlan(string id)
    {
        var changeDirR = Locate($"{Dir}/changes/{id}");
        if (changeDirR.IsFailure) return Result<Plan>.Fail(changeDirR.Error!);
        var changeDir = changeDirR.Value;
        if (!Directory.Exists(changeDir))
            return Result<Plan>.Fail("openspec.change_not_found", $"There is no active change '{id}' (expected the directory {Dir}/changes/{id}). Use openspec_list to see the changes.");

        var rel = $"{Dir}/changes/{id}";
        var issues = new List<OpenSpecIssue>();
        var writes = new Dictionary<string, string>();
        int added = 0, modified = 0, removed = 0, renamed = 0;

        if (!File.Exists(Path.Combine(changeDir, "proposal.md"))) issues.Add(new($"{rel}/proposal.md", "Missing proposal.md (Why / What Changes / Impact)."));

        var caps = SubDirs(Path.Combine(changeDir, "specs")).ToList();
        if (caps.Count == 0) issues.Add(new($"{rel}/specs", "The change has no spec deltas: add specs/<capability>/spec.md with ADDED/MODIFIED/REMOVED/RENAMED Requirements."));
        foreach (var capDir in caps)
        {
            var cap = Path.GetFileName(capDir);
            var deltaRel = $"{rel}/specs/{cap}/spec.md";
            if (!IdRegex().IsMatch(cap)) { issues.Add(new(deltaRel, $"Capability folder '{cap}' must be lowercase kebab-case.")); continue; }
            var deltaText = ReadText(Path.Combine(capDir, "spec.md"));
            if (deltaText is null) { issues.Add(new(deltaRel, "Missing spec.md.")); continue; }

            var delta = ParseDelta(deltaText);
            if (delta.Empty) { issues.Add(new(deltaRel, "No delta found: use '## ADDED Requirements', '## MODIFIED Requirements', '## REMOVED Requirements' or '## RENAMED Requirements' with '### Requirement: <name>' blocks.")); continue; }

            var specRel = $"{Dir}/specs/{cap}/spec.md";
            var baseText = ReadText(Path.Combine(root.RootPath, specRel.Replace('/', Path.DirectorySeparatorChar)));
            var merged = Apply(cap, id, baseText, delta, deltaRel, issues);
            if (merged is not null) writes[specRel] = merged;
            added += delta.Added.Count; modified += delta.Modified.Count; removed += delta.Removed.Count; renamed += delta.Renamed.Count;
        }

        var tasks = CountTasks(ReadText(Path.Combine(changeDir, "tasks.md")));
        return new Plan(id, issues, writes, added, modified, removed, renamed, tasks.Total - tasks.Done);
    }

    private static string? Apply(string capability, string changeId, string? baseText, Delta d, string deltaPath, List<OpenSpecIssue> issues)
    {
        var before = issues.Count;
        void Bad(string msg) => issues.Add(new(deltaPath, msg));

        var names = d.Added.Concat(d.Modified).Concat(d.Removed).Select(r => Norm(r.Name)).ToList();
        foreach (var dup in names.GroupBy(n => n).Where(g => g.Count() > 1)) Bad($"Requirement '{dup.Key}' appears more than once in this delta.");
        foreach (var r in d.Added.Concat(d.Modified))
        {
            if (!Normative().IsMatch(r.Body)) Bad($"Requirement '{r.Name}' must state a normative SHALL or MUST.");
            if (!r.Lines.Any(l => ScenarioHeader().IsMatch(l))) Bad($"Requirement '{r.Name}' needs at least one '#### Scenario: ...'.");
        }

        var parsed = baseText is null
            ? new Parsed([$"# {capability} Specification", "", "## Purpose", $"TBD - created by archiving change {changeId}. Update Purpose after archive.", "", "## Requirements"], [], [])
            : Parse(baseText);
        var reqs = parsed.Reqs;
        int Find(string name) => reqs.FindIndex(r => Norm(r.Name) == Norm(name));
        var hint = baseText is null ? $" (the spec '{capability}' does not exist yet; a new spec can only use ADDED)" : "";

        foreach (var (from, to) in d.Renamed)
        {
            var i = Find(from);
            if (i < 0) { Bad($"RENAMED: requirement '{from}' does not exist in the spec{hint}."); continue; }
            if (Find(to) >= 0) { Bad($"RENAMED: requirement '{to}' already exists."); continue; }
            reqs[i].Name = to;
            reqs[i].Lines[0] = $"### Requirement: {to}";
        }
        foreach (var r in d.Removed)
        {
            var i = Find(r.Name);
            if (i < 0) Bad($"REMOVED: requirement '{r.Name}' does not exist in the spec{hint}."); else reqs.RemoveAt(i);
        }
        foreach (var r in d.Modified)
        {
            var i = Find(r.Name);
            if (i < 0) Bad($"MODIFIED: requirement '{r.Name}' does not exist in the spec{hint}. Use the exact current name (after any RENAMED), or ADDED for a new one."); else reqs[i] = r;
        }
        foreach (var r in d.Added)
        {
            if (Find(r.Name) >= 0) Bad($"ADDED: requirement '{r.Name}' already exists; use MODIFIED."); else reqs.Add(r);
        }
        if (issues.Count > before) return null;

        var sb = new StringBuilder();
        foreach (var l in TrimEnd(parsed.Prefix)) sb.Append(l).Append('\n');
        foreach (var r in reqs) { sb.Append('\n'); foreach (var l in TrimEnd(r.Lines)) sb.Append(l).Append('\n'); }
        if (parsed.Tail.Count > 0) { sb.Append('\n'); foreach (var l in TrimEnd(parsed.Tail)) sb.Append(l).Append('\n'); }
        return sb.ToString();
    }

    // ---- parsing ------------------------------------------------------------------------------

    private static List<string> Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static List<string> TrimEnd(List<string> lines)
    {
        var n = lines.Count;
        while (n > 0 && string.IsNullOrWhiteSpace(lines[n - 1])) n--;
        return lines.GetRange(0, n);
    }

    private static Parsed Parse(string text)
    {
        var prefix = new List<string>(); var reqs = new List<Req>(); var tail = new List<string>();
        Req? cur = null; var inTail = false; var fence = false;
        foreach (var l in Lines(text))
        {
            if (inTail) { tail.Add(l); continue; }
            if (l.TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
            if (!fence && ReqHeader().Match(l) is { Success: true } m) { cur = new Req(m.Groups[1].Value, [l]); reqs.Add(cur); continue; }
            if (!fence && cur is not null && l.StartsWith("## ", StringComparison.Ordinal)) { inTail = true; tail.Add(l); continue; }
            (cur?.Lines ?? prefix).Add(l);
        }
        return new Parsed(prefix, reqs, tail);
    }

    private static Delta ParseDelta(string text)
    {
        var d = new Delta();
        string? section = null; Req? cur = null; string? from = null; var fence = false;
        foreach (var l in Lines(text))
        {
            if (l.TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
            if (!fence && SectionHeader().Match(l) is { Success: true } s) { section = s.Groups[1].Value.ToUpperInvariant(); cur = null; continue; }
            if (!fence && l.StartsWith("## ", StringComparison.Ordinal)) { section = null; cur = null; continue; }
            if (section is null) continue;

            if (section == "RENAMED")
            {
                if (RenameLine().Match(l) is not { Success: true } m) continue;
                if (m.Groups[1].Value.Equals("FROM", StringComparison.OrdinalIgnoreCase)) from = m.Groups[2].Value;
                else if (from is not null) { d.Renamed.Add((from, m.Groups[2].Value)); from = null; }
                continue;
            }
            if (!fence && ReqHeader().Match(l) is { Success: true } h)
            {
                cur = new Req(h.Groups[1].Value, [l]);
                (section switch { "ADDED" => d.Added, "MODIFIED" => d.Modified, _ => d.Removed }).Add(cur);
                continue;
            }
            cur?.Lines.Add(l);
        }
        return d;
    }

    private static (int Done, int Total) CountTasks(string? text)
    {
        if (text is null) return (0, 0);
        int done = 0, total = 0;
        foreach (var l in Lines(text))
            if (TaskLine().Match(l) is { Success: true } m) { total++; if (m.Groups[1].Value != " ") done++; }
        return (done, total);
    }

    // ---- file helpers -------------------------------------------------------------------------

    private static string Norm(string name) => name.Trim().ToUpperInvariant();

    private static string InvalidId(string id) => $"'{id}' is not a valid id: use lowercase kebab-case (letters, digits and single hyphens), e.g. 'add-two-factor-auth'.";

    private Result<string> Locate(string relative) => root.Resolve(relative);

    private static IEnumerable<string> SubDirs(string path)
    {
        if (!Directory.Exists(path)) return [];
        try { return Directory.EnumerateDirectories(path).Where(d => new DirectoryInfo(d).LinkTarget is null).OrderBy(d => d, StringComparer.Ordinal).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>Reads MSBuild project files as XML (no MSBuild evaluation) and edits them structurally. All paths are confined to the workspace (SEC-1).</summary>
internal sealed partial class ProjectService(IWorkspaceRoot root, TimeProvider? clock = null) : IProjectService
{
    private const int MaxProjects = 500;
    private const int MaxSourceFiles = 5000;
    private const int MaxNamespaceUses = 200;
    private const int PreviewCapacity = 32;
    /// <summary>Same lifetime as the other preview stores: a preview may be applied in a later turn, but not indefinitely.</summary>
    internal static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly string[] SkipDirs = ["bin", "obj", ".git", ".ass", "node_modules", ".vs", ".idea"];
    private static readonly string[] EditableExtensions = [".csproj", ".fsproj", ".vbproj", ".props", ".targets"];

    private sealed record PendingFile(string Abs, string Rel, string BaseHash, string NewText, bool Bom);
    private sealed record Pending(IReadOnlyList<PendingFile> Files, DateTimeOffset CreatedAt);
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    // ---------------------------------------------------------------- discovery

    private Result<IReadOnlyList<string>> FindProjects(string? path)
    {
        var projects = new List<string>();
        string scan;
        if (string.IsNullOrWhiteSpace(path)) scan = root.RootPath;
        else
        {
            var r = root.Resolve(path.Trim());
            if (r.IsFailure) return Result<IReadOnlyList<string>>.Fail(r.Error!);
            scan = r.Value;
            if (File.Exists(scan))
            {
                var ext = Path.GetExtension(scan).ToLowerInvariant();
                if (ext is ".csproj" or ".fsproj" or ".vbproj") return Result<IReadOnlyList<string>>.Ok([scan]);
                if (ext is ".sln" or ".slnx") return ParseSolution(scan);
                return Result<IReadOnlyList<string>>.Fail("project.unsupported", $"'{path}' is not a solution or project file.");
            }
            if (!Directory.Exists(scan)) return Result<IReadOnlyList<string>>.Fail("file.not_found", $"'{path}' does not exist.");
        }
        Walk(scan, projects);
        if (projects.Count == 0) return Result<IReadOnlyList<string>>.Fail("project.none", "No project files (.csproj/.fsproj/.vbproj) found.");
        projects.Sort(StringComparer.Ordinal);
        return Result<IReadOnlyList<string>>.Ok(projects);
    }

    private void Walk(string dir, List<string> found)
    {
        if (found.Count >= MaxProjects) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                if (Path.GetExtension(f).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj") found.Add(f);
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(d);
                if (SkipDirs.Contains(name, StringComparer.OrdinalIgnoreCase) || new DirectoryInfo(d).LinkTarget is not null) continue;
                Walk(d, found);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private Result<IReadOnlyList<string>> ParseSolution(string sln)
    {
        var dir = Path.GetDirectoryName(sln)!;
        var text = File.ReadAllText(sln);
        var rels = new List<string>();
        if (sln.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            try { rels.AddRange(XDocument.Parse(text).Descendants().Where(e => e.Name.LocalName == "Project").Select(e => e.Attribute("Path")?.Value).OfType<string>()); }
            catch (System.Xml.XmlException ex) { return Result<IReadOnlyList<string>>.Fail("project.invalid_xml", $"Cannot parse solution: {ex.Message}"); }
        }
        else rels.AddRange(SlnProject().Matches(text).Select(m => m.Groups[1].Value));
        var list = new List<string>();
        foreach (var rel in rels)
        {
            var abs = Path.GetFullPath(Path.Combine(dir, rel.Replace('\\', '/')));
            if (!root.Resolve(abs).IsSuccess || !File.Exists(abs)) continue;
            if (Path.GetExtension(abs).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj") list.Add(abs);
        }
        return list.Count == 0 ? Result<IReadOnlyList<string>>.Fail("project.none", "The solution lists no readable project files.") : Result<IReadOnlyList<string>>.Ok(list);
    }

    [GeneratedRegex("\"([^\"]+\\.(?:cs|fs|vb)proj)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SlnProject();

    // ---------------------------------------------------------------- project info

    public Task<Result<IReadOnlyList<ProjectDescription>>> GetProjectInfoAsync(string? path, CancellationToken ct)
    {
        var files = FindProjects(path);
        if (files.IsFailure) return Task.FromResult(Result<IReadOnlyList<ProjectDescription>>.Fail(files.Error!));
        var list = new List<ProjectDescription>();
        var shared = new SharedProps();
        foreach (var f in files.Value)
        {
            ct.ThrowIfCancellationRequested();
            var info = Load(f, shared);
            if (info.IsFailure) return Task.FromResult(Result<IReadOnlyList<ProjectDescription>>.Fail(info.Error!));
            list.Add(info.Value);
        }
        return Task.FromResult<Result<IReadOnlyList<ProjectDescription>>>(list);
    }

    /// <summary>
    /// Directory-level files (Directory.Build.props, Directory.Packages.props) seen while describing the projects of ONE request: projects
    /// share them, so each is located and parsed once. Never kept across requests, so edits are always picked up. The XML is only read.
    /// </summary>
    private sealed class SharedProps
    {
        public Dictionary<(string Dir, string FileName), List<string>> Chains { get; } = [];
        public Dictionary<string, XElement?> Roots { get; } = new(StringComparer.Ordinal);
    }

    private List<string> PropsChain(string projectDir, string fileName, SharedProps shared)
    {
        if (shared.Chains.TryGetValue((projectDir, fileName), out var cached)) return cached;
        // Directory.Build.props: every one from the workspace root down to the project directory (outermost first).
        var dirs = new List<string>();
        for (var d = projectDir; d is not null && root.Resolve(d).IsSuccess; d = Path.GetDirectoryName(d)) { dirs.Add(d); if (string.Equals(d, root.RootPath, StringComparison.Ordinal)) break; }
        dirs.Reverse();
        return shared.Chains[(projectDir, fileName)] = dirs.Select(d => Path.Combine(d, fileName)).Where(File.Exists).ToList();
    }

    private static XElement? SharedRoot(string file, SharedProps shared)
    {
        if (!shared.Roots.TryGetValue(file, out var r)) shared.Roots[file] = r = TryRoot(file);
        return r;
    }

    private static XElement? TryRoot(string file)
    {
        try { return XDocument.Load(file).Root; } catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<XElement> UnconditionalGroups(XElement r, string name) =>
        r.Elements().Where(g => g.Name.LocalName == name && g.Attribute("Condition") is null);

    private Result<ProjectDescription> Load(string abs, SharedProps shared)
    {
        var rel = root.ToRelative(abs);
        var proj = TryRoot(abs);
        if (proj is null) return Result<ProjectDescription>.Fail("project.invalid_xml", $"'{rel}' cannot be read as XML.");
        var notes = new List<string>();
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        var packageRefs = new List<XElement>();
        var dir = Path.GetDirectoryName(abs)!;

        var sources = PropsChain(dir, "Directory.Build.props", shared).Select(f => (f, SharedRoot(f, shared))).Where(x => x.Item2 is not null).Select(x => (x.f, R: x.Item2!)).ToList();
        sources.Add((abs, proj));
        foreach (var (f, r) in sources)
        {
            foreach (var g in UnconditionalGroups(r, "PropertyGroup"))
                foreach (var p in g.Elements().Where(e => e.Attribute("Condition") is null)) props[p.Name.LocalName] = p.Value.Trim();
            foreach (var g in UnconditionalGroups(r, "ItemGroup"))
                packageRefs.AddRange(g.Elements().Where(e => e.Name.LocalName == "PackageReference" && e.Attribute("Condition") is null));
            if (f != abs && r.Elements().Any(g => g.Attribute("Condition") is not null)) notes.Add($"Conditional groups in {root.ToRelative(f)} are ignored.");
        }

        var central = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cpm = props.TryGetValue("ManagePackageVersionsCentrally", out var m) && m.Equals("true", StringComparison.OrdinalIgnoreCase);
        var pkgFile = PropsChain(dir, "Directory.Packages.props", shared).LastOrDefault();
        if (pkgFile is not null && SharedRoot(pkgFile, shared) is { } pr)
        {
            foreach (var g in UnconditionalGroups(pr, "PropertyGroup"))
                foreach (var p in g.Elements()) if (p.Name.LocalName == "ManagePackageVersionsCentrally") cpm = p.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            foreach (var g in pr.Elements().Where(g => g.Name.LocalName == "ItemGroup"))
                foreach (var e in g.Elements().Where(e => e.Name.LocalName == "PackageVersion" && e.Attribute("Include") is not null))
                    central[e.Attribute("Include")!.Value] = e.Attribute("Version")?.Value ?? e.Elements().FirstOrDefault(v => v.Name.LocalName == "Version")?.Value ?? "";
        }

        var packages = new List<PackageRefInfo>();
        foreach (var e in packageRefs)
        {
            var id = e.Attribute("Include")?.Value;
            if (id is null) continue;
            var ver = e.Attribute("VersionOverride")?.Value ?? e.Attribute("Version")?.Value ?? e.Elements().FirstOrDefault(v => v.Name.LocalName is "Version" or "VersionOverride")?.Value;
            var viaCentral = false;
            if (ver is null && cpm && central.TryGetValue(id, out var cv)) { ver = cv; viaCentral = true; }
            packages.Add(new PackageRefInfo(id, ver, viaCentral));
        }

        var projRefs = proj.Elements().Where(g => g.Name.LocalName == "ItemGroup" && g.Attribute("Condition") is null).SelectMany(g => g.Elements())
            .Where(e => e.Name.LocalName == "ProjectReference" && e.Attribute("Include") is not null)
            .Select(e => ResolveRef(dir, e.Attribute("Include")!.Value)).ToList();

        var sdk = proj.Attribute("Sdk")?.Value ?? proj.Elements().FirstOrDefault(e => e.Name.LocalName == "Sdk")?.Attribute("Name")?.Value ?? "(none)";
        var tfms = (props.GetValueOrDefault("TargetFrameworks") ?? props.GetValueOrDefault("TargetFramework") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var isTest = props.GetValueOrDefault("IsTestProject")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true
                     || packages.Any(p => p.Id.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase));
        return new ProjectDescription(rel, Path.GetFileNameWithoutExtension(abs), sdk, tfms, props.GetValueOrDefault("OutputType"), props.GetValueOrDefault("LangVersion"),
            props.GetValueOrDefault("Nullable"), props.GetValueOrDefault("ImplicitUsings"), isTest, cpm, projRefs, packages, notes);
    }

    private string ResolveRef(string projectDir, string include)
    {
        var abs = Path.GetFullPath(Path.Combine(projectDir, include.Replace('\\', '/')));
        return root.ToRelative(abs);
    }

    // ---------------------------------------------------------------- dependency graph

    public async Task<Result<DependencyGraph>> GetDependencyGraphAsync(string? path, IReadOnlyList<string>? layers, bool includeNamespaces, CancellationToken ct)
    {
        var infos = await GetProjectInfoAsync(path, ct);
        if (infos.IsFailure) return Result<DependencyGraph>.Fail(infos.Error!);
        var byPath = infos.Value.ToDictionary(p => p.Path, StringComparer.Ordinal);
        string Name(string p) => byPath.TryGetValue(p, out var i) ? i.Name : Path.GetFileNameWithoutExtension(p);
        var notes = new List<string>();

        var edges = new List<GraphEdge>();
        foreach (var p in infos.Value)
            foreach (var r in p.ProjectReferences.Distinct())
            {
                if (!byPath.ContainsKey(r)) notes.Add($"{p.Name} references {Name(r)} which is outside the analysed set.");
                edges.Add(new GraphEdge(p.Name, Name(r)));
            }
        var names = infos.Value.Select(p => p.Name).Concat(edges.Select(e => e.To)).Distinct().Order(StringComparer.Ordinal).ToList();
        var cycles = FindCycles(names, edges);
        var findings = layers is { Count: > 0 } ? LayerFindings(names, edges, layers, notes) : [];
        var uses = includeNamespaces ? await NamespaceUsesAsync(infos.Value, ct) : (IReadOnlyList<NamespaceUse>)[];
        if (includeNamespaces && uses.Count >= MaxNamespaceUses) notes.Add($"Namespace uses truncated at {MaxNamespaceUses} entries.");
        return new DependencyGraph(names, edges.Distinct().ToList(), cycles, findings, uses, notes.Distinct().ToList());
    }

    private static IReadOnlyList<IReadOnlyList<string>> FindCycles(List<string> nodes, List<GraphEdge> edges)
    {
        // Tarjan strongly connected components; a component with >1 node (or a self loop) is a cycle.
        var adj = nodes.ToDictionary(n => n, n => edges.Where(e => e.From == n).Select(e => e.To).Distinct().ToList());
        var index = new Dictionary<string, int>(); var low = new Dictionary<string, int>();
        var stack = new Stack<string>(); var on = new HashSet<string>(); var result = new List<IReadOnlyList<string>>(); var counter = 0;
        void Visit(string v)
        {
            index[v] = low[v] = counter++; stack.Push(v); on.Add(v);
            foreach (var w in adj.GetValueOrDefault(v) ?? [])
            {
                if (!index.ContainsKey(w)) { Visit(w); low[v] = Math.Min(low[v], low[w]); }
                else if (on.Contains(w)) low[v] = Math.Min(low[v], index[w]);
            }
            if (low[v] != index[v]) return;
            var comp = new List<string>();
            string x;
            do { x = stack.Pop(); on.Remove(x); comp.Add(x); } while (x != v);
            if (comp.Count > 1 || (adj.GetValueOrDefault(v) ?? []).Contains(v)) { comp.Sort(StringComparer.Ordinal); result.Add(comp); }
        }
        foreach (var n in nodes) if (!index.ContainsKey(n)) Visit(n);
        return result;
    }

    private static List<string> LayerFindings(List<string> names, List<GraphEdge> edges, IReadOnlyList<string> layers, List<string> notes)
    {
        int? LayerOf(string project)
        {
            var segs = project.Split('.');
            for (var i = 0; i < layers.Count; i++)
                if (segs.Any(s => s.Equals(layers[i], StringComparison.OrdinalIgnoreCase))) return i;
            return null;
        }
        var findings = new List<string>();
        var unassigned = names.Where(n => LayerOf(n) is null).ToList();
        if (unassigned.Count > 0) notes.Add("Not assigned to any layer (ignored): " + string.Join(", ", unassigned));
        foreach (var e in edges.Distinct())
        {
            if (LayerOf(e.From) is not { } from || LayerOf(e.To) is not { } to) continue;
            if (to > from) findings.Add($"VIOLATION: {e.From} ({layers[from]}) references {e.To} ({layers[to]}): dependency points outward.");
            else if (from - to > 1) findings.Add($"SKIPS LAYER: {e.From} ({layers[from]}) references {e.To} ({layers[to]}), skipping {string.Join(", ", layers.Skip(to + 1).Take(from - to - 1))}.");
        }
        return findings;
    }

    [GeneratedRegex(@"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline)]
    private static partial Regex NamespaceDecl();
    [GeneratedRegex(@"^\s*(?:global\s+)?using\s+(?:static\s+)?(?!var\b)([\w.]+)\s*;", RegexOptions.Multiline)]
    private static partial Regex UsingDirective();

    private async Task<IReadOnlyList<NamespaceUse>> NamespaceUsesAsync(IReadOnlyList<ProjectDescription> projects, CancellationToken ct)
    {
        var files = new List<(string Project, string Declared, HashSet<string> Usings)>();
        var owner = new Dictionary<string, string>(StringComparer.Ordinal); // namespace -> first project that declares it
        var count = 0;
        foreach (var p in projects)
        {
            var dir = Path.GetDirectoryName(Path.Combine(root.RootPath, p.Path))!;
            foreach (var cs in EnumerateSources(dir))
            {
                if (++count > MaxSourceFiles) goto done;
                ct.ThrowIfCancellationRequested();
                string text;
                try { text = await File.ReadAllTextAsync(cs, ct); } catch (IOException) { continue; }
                var declared = NamespaceDecl().Match(text) is { Success: true } m ? m.Groups[1].Value : "";
                var usings = UsingDirective().Matches(text).Select(x => x.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
                if (declared.Length > 0) owner.TryAdd(declared, p.Name);
                files.Add((p.Name, declared, usings));
            }
        }
        done:
        var result = new HashSet<NamespaceUse>();
        foreach (var (project, declared, usings) in files)
            foreach (var u in usings)
                if (owner.TryGetValue(u, out var target) && target != project)
                    result.Add(new NamespaceUse(project, declared, target, u));
        return result.OrderBy(r => r.FromProject, StringComparer.Ordinal).ThenBy(r => r.FromNamespace, StringComparer.Ordinal).ThenBy(r => r.ToNamespace, StringComparer.Ordinal)
            .Take(MaxNamespaceUses).ToList();
    }

    private static IEnumerable<string> EnumerateSources(string dir)
    {
        IEnumerable<string> files = [];
        try { files = Directory.EnumerateFiles(dir, "*.cs"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var f in files) yield return f;
        IEnumerable<string> subs = [];
        try { subs = Directory.EnumerateDirectories(dir); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var d in subs)
        {
            if (SkipDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase) || new DirectoryInfo(d).LinkTarget is not null) continue;
            if (Directory.EnumerateFiles(d, "*.*proj").Any()) continue;   // nested project owns its files
            foreach (var f in EnumerateSources(d)) yield return f;
        }
    }

    // ---------------------------------------------------------------- edit (preview + apply)

    /// <summary>A file while the edits of one call are applied to it.</summary>
    private sealed class Draft(string abs, string rel, byte[] bytes)
    {
        public string Abs => abs;
        public string Rel => rel;
        public string BaseHash { get; } = Hash(bytes);
        public bool Bom { get; } = bytes is [0xEF, 0xBB, 0xBF, ..];
        public string Original { get; } = bytes is [0xEF, 0xBB, 0xBF, ..] ? new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3) : new UTF8Encoding(false).GetString(bytes);
        public string? Edited { get; set; }
        public string Text => Edited ?? Original;
        public bool Changed => Edited is not null && Edited != Original;
        public List<string> Summary { get; } = [];
    }

    public async Task<Result<RefactoringPreview>> PreviewEditAsync(IReadOnlyList<ProjectFileEdit> edits, CancellationToken ct)
    {
        var drafts = new Dictionary<string, Draft>(StringComparer.Ordinal);
        var refusals = new List<(string Path, Error Error)>();
        foreach (var edit in edits)
            foreach (var path in edit.Paths)
                if (await ApplyAsync(path, edit.Operations, drafts, ct) is { } error) refusals.Add((path.Trim(), error));

        var count = edits.Sum(e => e.Paths.Count);
        if (refusals.Count > 0)
            return Result<RefactoringPreview>.Fail(count == 1 ? refusals[0].Error : Error.Of("project.batch_refused",
                $"No preview was made; {refusals.Count} of {count} files are refused:" + string.Concat(refusals.Select(r => $"\n  {r.Path}: [{r.Error.Code}] {r.Error.Message}"))));
        var changed = drafts.Values.Where(d => d.Changed).ToList();
        if (changed.Count == 0)
            return Result<RefactoringPreview>.Fail("project.no_change", drafts.Count == 1 ? "The operations would not change the file." : "The operations would not change any of the files.");

        var diffs = changed.Select(d =>
        {
            var (diff, added, removed) = UnifiedDiff.Create(d.Rel, d.Original.Replace("\r\n", "\n"), d.Text.Replace("\r\n", "\n"));
            return new FileDiff(d.Rel, diff, added, removed);
        }).ToList();
        var id = "pe-" + Guid.NewGuid().ToString("N")[..12];
        lock (_gate)
        {
            _pending[id] = new Pending(changed.Select(d => new PendingFile(d.Abs, d.Rel, d.BaseHash, d.Text, d.Bom)).ToList(), _clock.GetUtcNow());
            _order.Enqueue(id);
            while (_order.Count > PreviewCapacity) _pending.Remove(_order.Dequeue());
        }
        var description = changed.Count == 1
            ? $"Edit {changed[0].Rel}: {string.Join("; ", changed[0].Summary)}"
            : $"Edit {changed.Count} project files:" + string.Concat(changed.Select(d => $"\n  {d.Rel}: {string.Join("; ", d.Summary)}"));
        var same = drafts.Values.Where(d => !d.Changed).Select(d => d.Rel).ToList();
        if (same.Count > 0) description += $"\nAlready as requested: {string.Join(", ", same)}";
        return new RefactoringPreview(id, description, diffs);
    }

    /// <summary>Applies the operations to the draft of the file, which is loaded on first use. Null when they fit.</summary>
    private async Task<Error?> ApplyAsync(string path, IReadOnlyList<ProjectEditOperation> operations, Dictionary<string, Draft> drafts, CancellationToken ct)
    {
        var r = root.Resolve(path.Trim());
        if (r.IsFailure) return r.Error;
        var abs = r.Value;
        if (!drafts.TryGetValue(abs, out var draft))
        {
            var rel = root.ToRelative(abs);
            if (rel.Split('/').Any(s => s is ".git" or ".ass")) return Error.Of("path.protected", "Editing files under .git or .ass is not allowed.");
            if (!EditableExtensions.Contains(Path.GetExtension(abs).ToLowerInvariant()))
                return Error.Of("project.unsupported", $"'{rel}' is not an MSBuild file (.csproj, .props, .targets).");
            if (!File.Exists(abs)) return Error.Of("file.not_found", $"'{rel}' does not exist.");
            var bytes = await File.ReadAllBytesAsync(abs, ct);
            // The XML editor writes UTF-8; anything else would lose its letters or contradict its XML declaration.
            if (!TextEncoding.Utf8Valid(bytes)) return Error.Of("project.unsupported_encoding", $"'{rel}' is not encoded as UTF-8. Use edit_file, which keeps the encoding, or convert the file first.");
            drafts[abs] = draft = new Draft(abs, rel, bytes);
        }
        var edited = ProjectXmlEditor.Apply(draft.Text, draft.Original.Contains("\r\n"), Path.GetFileName(abs), operations, out var summary);
        if (edited.IsFailure) return edited.Error;
        draft.Edited = edited.Value;
        draft.Summary.AddRange(summary);
        return null;
    }

    public void ClearPreviews() { lock (_gate) { _pending.Clear(); _order.Clear(); } }

    public async Task<Result<AppliedRefactoring>> ApplyEditAsync(string previewId, CancellationToken ct)
    {
        Pending? p;
        lock (_gate)
        {
            _pending.TryGetValue(previewId, out p);
            if (p is not null && _clock.GetUtcNow() - p.CreatedAt > PreviewLifetime) { _pending.Remove(previewId); p = null; }
        }
        if (p is null) return Result<AppliedRefactoring>.Fail("project.preview_not_found", $"No project edit preview '{previewId}' (unknown or expired). Call preview_edit_project_files again.");
        var checks = await Bounded.ComputeAsync(p.Files, Bounded.Files, async (f, token) =>
        {
            var again = root.Resolve(f.Abs);
            if (again.IsFailure) return again.Error;
            return !File.Exists(f.Abs) || Hash(await File.ReadAllBytesAsync(f.Abs, token)) != f.BaseHash
                ? Error.Of("project.stale", $"'{f.Rel}' changed since the preview; create a new preview.") : null;
        }, ct);
        if (checks.FirstOrDefault(e => e is not null) is { } refused) return Result<AppliedRefactoring>.Fail(refused);
        ct.ThrowIfCancellationRequested();
        var written = p.Files.Select(f => f.Rel).ToList();
        var errors = await Bounded.ChangeAsync(p.Files, "project.write_failed", async f => { await WriteAsync(f); return null; });
        if (Bounded.Failure(errors, written) is { } failure) return Result<AppliedRefactoring>.Fail(failure);
        lock (_gate) _pending.Remove(previewId);
        return new AppliedRefactoring(previewId, written);
    }

    /// <summary>Temp file plus rename, like every other write: an interrupted write must not leave a truncated project file.</summary>
    private static async Task WriteAsync(PendingFile f)
    {
        var body = new UTF8Encoding(false).GetBytes(f.NewText);
        var data = f.Bom ? [.. new byte[] { 0xEF, 0xBB, 0xBF }, .. body] : body;
        var temp = Path.Combine(Path.GetDirectoryName(f.Abs)!, $".ass-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(data, CancellationToken.None);
                await fs.FlushAsync(CancellationToken.None);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(f.Abs));
            File.Move(temp, f.Abs, overwrite: true);
            temp = null;
        }
        finally
        {
            if (temp is not null) { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

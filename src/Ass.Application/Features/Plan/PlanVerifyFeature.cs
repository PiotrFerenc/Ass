using System.Collections.Concurrent;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Plan;

/// <summary>
/// Deterministic check of the references of a plan (no LLM): files (optionally 'new:'-prefixed), symbols and projects.
/// Read-only; works on the existing file-system and code-navigation ports.
/// </summary>
public sealed record PlanVerifyQuery(IReadOnlyList<string>? Files, IReadOnlyList<string>? Symbols, IReadOnlyList<string>? Projects)
    : IRequest<Result<PlanVerification>>, IValidatableRequest
{
    public const int MaxItemsPerList = 100;
    public const int MaxItemLength = 300;

    public Error? Validate()
    {
        var total = (Files?.Count ?? 0) + (Symbols?.Count ?? 0) + (Projects?.Count ?? 0);
        if (total == 0) return Error.Of(Guard.InvalidCode, "Give at least one file, symbol or project to verify.");
        return Guard.First(CheckList(Files, "Files"), CheckList(Symbols, "Symbols"), CheckList(Projects, "Projects"));
    }

    private static Error? CheckList(IReadOnlyList<string>? items, string name)
    {
        if (items is null) return null;
        if (items.Count > MaxItemsPerList) return Error.Of(Guard.InvalidCode, $"'{name}' has {items.Count} items; the maximum is {MaxItemsPerList}.");
        foreach (var item in items)
        {
            var e = Guard.First(Guard.NotBlank(item, name), Guard.NoNul(item, name));
            if (e is not null) return e;
            if (item.Length > MaxItemLength) return Error.Of(Guard.InvalidCode, $"An item of '{name}' is longer than {MaxItemLength} characters.");
        }
        return null;
    }
}

internal sealed class PlanVerifyHandler(IFileSystem fs, ICodeNavigation nav) : IRequestHandler<PlanVerifyQuery, Result<PlanVerification>>
{
    private const string NewPrefix = "new:";
    private const int MaxConcurrentProbes = 8;
    /// <summary>A glob that returns this many paths was probably cut off by the file-system port (it stops at 1000 matches).</summary>
    private const int GlobCap = 1000;

    /// <summary>Caches that live for one request only. The handler is a singleton, so nothing may be kept in fields:
    /// path suggestions would go stale as soon as a file is created or renamed.</summary>
    private sealed class Scope
    {
        public ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<string>>>> Globs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Result<IReadOnlyList<SymbolInfo>>> Symbols { get; } = new(StringComparer.Ordinal);
    }

    public async ValueTask<Result<PlanVerification>> Handle(PlanVerifyQuery r, CancellationToken ct)
    {
        var scope = new Scope();
        var items = new List<PlanRefCheck>();
        // File and project probes only touch the file system and are independent: a few at a time. Results keep the input order.
        items.AddRange(await Bounded.MapAsync(Distinct(r.Files).ToList(), MaxConcurrentProbes, f => CheckFile(f, scope, ct), ct));
        // Symbols stay sequential: they go through the code-navigation workspace.
        foreach (var s in Distinct(r.Symbols)) items.Add(await CheckSymbol(s, scope, ct));
        items.AddRange(await Bounded.MapAsync(Distinct(r.Projects).ToList(), MaxConcurrentProbes, p => CheckProject(p, scope, ct), ct));
        return Result<PlanVerification>.Ok(new PlanVerification(items));
    }

    private static IEnumerable<string> Distinct(IReadOnlyList<string>? l) => (l ?? []).Select(x => x.Trim()).Distinct(StringComparer.Ordinal);

    private static string Norm(string p) => p.Replace('\\', '/');

    private enum Probe { Exists, Directory, Missing, Outside, Error }

    private async Task<(Probe Kind, string? Message)> Exists(string path, CancellationToken ct)
    {
        var r = await fs.ExistsAsync(path, ct);
        if (r.IsSuccess) return (r.Value switch { PathKind.File => Probe.Exists, PathKind.Directory => Probe.Directory, _ => Probe.Missing }, null);
        var code = r.Error!.Code;
        if (code.Contains("outside", StringComparison.Ordinal)) return (Probe.Outside, r.Error.Message);
        if (code.Contains("not_found", StringComparison.Ordinal)) return (Probe.Missing, null);
        return (Probe.Error, r.Error.Message);
    }

    private async Task<PlanRefCheck> CheckFile(string raw, Scope scope, CancellationToken ct)
    {
        var isNew = raw.StartsWith(NewPrefix, StringComparison.OrdinalIgnoreCase);
        var path = Norm(isNew ? raw[NewPrefix.Length..].Trim() : raw);
        var kind = isNew ? "new file" : "file";
        if (path.Length == 0) return new(kind, raw, PlanRefStatus.Rejected, "empty path", null);

        var (probe, msg) = await Exists(path, ct);
        if (probe == Probe.Outside) return new(kind, path, PlanRefStatus.Rejected, "outside the workspace", null);
        if (probe == Probe.Error) return new(kind, path, PlanRefStatus.Rejected, msg, null);

        if (!isNew)
        {
            return probe == Probe.Missing
                ? new(kind, path, PlanRefStatus.Missing, "does not exist", await SuggestPath(path, null, scope, ct))
                : new(kind, path, PlanRefStatus.Ok, probe == Probe.Directory ? "directory" : null, null);
        }

        if (probe != Probe.Missing) return new(kind, path, PlanRefStatus.Rejected, "already exists; drop the 'new:' prefix", null);
        var slash = path.LastIndexOf('/');
        if (slash <= 0) return new(kind, path, PlanRefStatus.Ok, "workspace root", null);
        var dir = path[..slash];
        var (dp, dmsg) = await Exists(dir, ct);
        return dp switch
        {
            Probe.Directory => new(kind, path, PlanRefStatus.Ok, "directory exists", null),
            Probe.Outside => new(kind, path, PlanRefStatus.Rejected, "outside the workspace", null),
            Probe.Error => new(kind, path, PlanRefStatus.Rejected, dmsg, null),
            Probe.Exists => new(kind, path, PlanRefStatus.Rejected, $"'{dir}' is a file, not a directory", null),
            _ => new(kind, path, PlanRefStatus.Missing, $"directory '{dir}' does not exist", null),
        };
    }

    private async Task<PlanRefCheck> CheckProject(string raw, Scope scope, CancellationToken ct)
    {
        var path = Norm(raw);
        if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return new("project", path, PlanRefStatus.Rejected, "not a .csproj path", null);
        var (probe, msg) = await Exists(path, ct);
        return probe switch
        {
            Probe.Exists => new("project", path, PlanRefStatus.Ok, null, null),
            Probe.Outside => new("project", path, PlanRefStatus.Rejected, "outside the workspace", null),
            Probe.Missing => new("project", path, PlanRefStatus.Missing, "does not exist", await SuggestPath(path, ".csproj", scope, ct)),
            _ => new("project", path, PlanRefStatus.Rejected, msg ?? "not a project file", null),
        };
    }

    private async Task<PlanRefCheck> CheckSymbol(string symbol, Scope scope, CancellationToken ct)
    {
        var name = Strip(symbol);
        var def = await nav.GoToDefinitionAsync(new SymbolRef(null, null, null, name), ct);
        if (def.IsSuccess) return new("symbol", symbol, PlanRefStatus.Ok, null, null);

        var last = name[(name.LastIndexOf('.') + 1)..];
        if (last.Length == 0) return new("symbol", symbol, PlanRefStatus.Rejected, "not a symbol name", null);
        // Several unresolved symbols often share the last name segment (A.Run, B.Run): search the solution once per segment.
        if (!scope.Symbols.TryGetValue(last, out var found))
        {
            found = await nav.FindSymbolsAsync(last, ct);
            scope.Symbols[last] = found;
        }
        if (found.IsFailure) return new("symbol", symbol, PlanRefStatus.Missing, "not resolvable: " + found.Error!.Message, null);

        var names = found.Value.Where(s => s.Kind != "truncated")
            .Select(s => string.IsNullOrEmpty(s.ContainingSymbol) ? s.Name : s.ContainingSymbol + "." + s.Name).Distinct().ToList();
        if (names.Any(n => n == name || n.EndsWith("." + name, StringComparison.Ordinal))) return new("symbol", symbol, PlanRefStatus.Ok, null, null);

        var best = names.OrderBy(n => Distance(n, name)).Take(3).ToList();
        return new("symbol", symbol, PlanRefStatus.Missing, "not found", best.Count == 0 ? null : string.Join(", ", best));
    }

    private static string Strip(string s)
    {
        var t = s.Trim();
        var paren = t.IndexOf('(');
        return (paren >= 0 ? t[..paren] : t).Trim();
    }

    private Task<IReadOnlyList<string>> Glob(string pattern, Scope scope, CancellationToken ct) =>
        scope.Globs.GetOrAdd(pattern, key => new Lazy<Task<IReadOnlyList<string>>>(async () =>
        {
            var g = await fs.GlobAsync(key, ct);
            return g.IsSuccess ? g.Value.Select(m => Norm(m.Path)).ToList() : [];
        })).Value;

    private async Task<string?> SuggestPath(string path, string? ext, Scope scope, CancellationToken ct)
    {
        ext ??= Path.GetExtension(path);
        var fileName = Path.GetFileName(path);
        if (fileName.Length == 0) return null;

        // 1. Right name, wrong directory (the usual mistake). This glob is narrow, so the 1000-match cap of the port cannot hide the file.
        if (IsLiteral(fileName))
        {
            var sameName = await Glob("**/" + fileName, scope, ct);
            if (sameName.Count > 0) return Closest(sameName, path, fileName);
        }

        // 2. Misspelt name: every file with the same extension. In a large repository this list is cut off at the cap,
        //    so files that start with the same character are fetched separately and merged in.
        var files = await Glob(string.IsNullOrEmpty(ext) ? "**/*" : "**/*" + ext, scope, ct);
        if (files.Count >= GlobCap && IsLiteral(fileName[..1]) && IsLiteral(ext))
        {
            var narrow = await Glob("**/" + fileName[..1] + "*" + ext, scope, ct);
            files = files.Concat(narrow).Distinct(StringComparer.Ordinal).ToList();
        }
        return Closest(files, path, fileName);
    }

    private static string? Closest(IReadOnlyList<string> files, string path, string fileName)
    {
        var max = Math.Max(2, fileName.Length / 3);
        return files
            .Select(f => (File: f, Name: Path.GetFileName(f)))
            .Where(x => Math.Abs(x.Name.Length - fileName.Length) <= max)   // the distance is at least the difference in length
            .Select(x => (x.File, Dist: Distance(x.Name, fileName)))
            .Where(x => x.Dist <= max)
            .OrderBy(x => x.Dist).ThenBy(x => Distance(x.File, path)).Take(1)
            .Select(x => x.File).FirstOrDefault();
    }

    /// <summary>True when the text has no glob metacharacters, so it can be put into a pattern as it is.</summary>
    private static bool IsLiteral(string text) => text.IndexOfAny(['*', '?', '[', ']', '{', '}', '!', '\\']) < 0;

    /// <summary>Case-insensitive Levenshtein distance.</summary>
    internal static int Distance(string a, string b)
    {
        var n = b.Length + 1;
        Span<int> prev = n <= 256 ? stackalloc int[n] : new int[n];
        Span<int> cur = n <= 256 ? stackalloc int[n] : new int[n];
        Span<char> lower = n <= 256 ? stackalloc char[b.Length] : new char[b.Length];
        for (var j = 0; j < b.Length; j++) lower[j] = char.ToLowerInvariant(b[j]);
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var ca = char.ToLowerInvariant(a[i - 1]);
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (ca == lower[j - 1] ? 0 : 1));
            var t = prev; prev = cur; cur = t;
        }
        return prev[b.Length];
    }
}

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
    private readonly Dictionary<string, IReadOnlyList<string>> _globCache = new(StringComparer.Ordinal);

    public async ValueTask<Result<PlanVerification>> Handle(PlanVerifyQuery r, CancellationToken ct)
    {
        var items = new List<PlanRefCheck>();
        foreach (var f in Distinct(r.Files)) items.Add(await CheckFile(f, ct));
        foreach (var s in Distinct(r.Symbols)) items.Add(await CheckSymbol(s, ct));
        foreach (var p in Distinct(r.Projects)) items.Add(await CheckProject(p, ct));
        return Result<PlanVerification>.Ok(new PlanVerification(items));
    }

    private static IEnumerable<string> Distinct(IReadOnlyList<string>? l) => (l ?? []).Select(x => x.Trim()).Distinct(StringComparer.Ordinal);

    private static string Norm(string p) => p.Replace('\\', '/');

    private enum Probe { Exists, Directory, Missing, Outside, Error }

    private async Task<(Probe Kind, string? Message)> Exists(string path, CancellationToken ct)
    {
        var r = await fs.ReadAsync(path, 1, 1, ct);
        if (r.IsSuccess) return (Probe.Exists, null);
        var code = r.Error!.Code;
        if (code == "file.is_directory") return (Probe.Directory, null);
        if (code is "file.binary" or "file.too_large") return (Probe.Exists, null);
        if (code.Contains("outside", StringComparison.Ordinal)) return (Probe.Outside, r.Error.Message);
        if (code.Contains("not_found", StringComparison.Ordinal)) return (Probe.Missing, null);
        return (Probe.Error, r.Error.Message);
    }

    private async Task<PlanRefCheck> CheckFile(string raw, CancellationToken ct)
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
                ? new(kind, path, PlanRefStatus.Missing, "does not exist", await SuggestPath(path, null, ct))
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

    private async Task<PlanRefCheck> CheckProject(string raw, CancellationToken ct)
    {
        var path = Norm(raw);
        if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return new("project", path, PlanRefStatus.Rejected, "not a .csproj path", null);
        var (probe, msg) = await Exists(path, ct);
        return probe switch
        {
            Probe.Exists => new("project", path, PlanRefStatus.Ok, null, null),
            Probe.Outside => new("project", path, PlanRefStatus.Rejected, "outside the workspace", null),
            Probe.Missing => new("project", path, PlanRefStatus.Missing, "does not exist", await SuggestPath(path, ".csproj", ct)),
            _ => new("project", path, PlanRefStatus.Rejected, msg ?? "not a project file", null),
        };
    }

    private async Task<PlanRefCheck> CheckSymbol(string symbol, CancellationToken ct)
    {
        var name = Strip(symbol);
        var def = await nav.GoToDefinitionAsync(new SymbolRef(null, null, null, name), ct);
        if (def.IsSuccess) return new("symbol", symbol, PlanRefStatus.Ok, null, null);

        var last = name[(name.LastIndexOf('.') + 1)..];
        if (last.Length == 0) return new("symbol", symbol, PlanRefStatus.Rejected, "not a symbol name", null);
        var found = await nav.FindSymbolsAsync(last, ct);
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

    private async Task<string?> SuggestPath(string path, string? ext, CancellationToken ct)
    {
        ext ??= Path.GetExtension(path);
        var key = string.IsNullOrEmpty(ext) ? "**/*" : "**/*" + ext;
        if (!_globCache.TryGetValue(key, out var files))
        {
            var g = await fs.GlobAsync(key, ct);
            files = g.IsSuccess ? g.Value.Select(m => Norm(m.Path)).ToList() : [];
            _globCache[key] = files;
        }
        var fileName = Path.GetFileName(path);
        var max = Math.Max(2, fileName.Length / 3);
        var best = files
            .Select(f => (File: f, Dist: Distance(Path.GetFileName(f), fileName)))
            .Where(x => x.Dist <= max)
            .OrderBy(x => x.Dist).ThenBy(x => Distance(x.File, path)).Take(1)
            .Select(x => x.File).FirstOrDefault();
        return best;
    }

    /// <summary>Case-insensitive Levenshtein distance.</summary>
    internal static int Distance(string a, string b)
    {
        a = a.ToLowerInvariant(); b = b.ToLowerInvariant();
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}

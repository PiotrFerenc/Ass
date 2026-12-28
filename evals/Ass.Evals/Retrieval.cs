using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Features.Code;
using Ass.Application.Features.Files;
using Ass.Application.Models;
using Ass.Cli.Hosting;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ass.Evals;

/// <summary>A question and the files of which any one answers it.</summary>
public sealed record RetrievalQuestion(string Query, IReadOnlyList<string> Expected);

/// <summary>1-based rank of the first expected file per tool; null = not among the results.</summary>
public sealed record RetrievalRow(RetrievalQuestion Question, int? Search, int? Grep);

/// <summary>
/// Measures without a model whether search_code finds the right file: no key, no cost, seconds. The baseline is grep for the same words,
/// files with the most matches first.
/// </summary>
public static class Retrieval
{
    private const int Depth = SearchCodeQuery.DefaultMaxResults;   // what the model sees by default

    /// <summary>One "query => file|file" per line; blank lines and lines starting with # are skipped.</summary>
    public static IReadOnlyList<RetrievalQuestion> Parse(string text)
    {
        var list = new List<RetrievalQuestion>();
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var parts = line.Split("=>", 2, StringSplitOptions.TrimEntries);
            var files = parts.Length == 2 ? parts[1].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            if (parts[0].Length == 0 || files.Length == 0) throw new EvalTaskException($"Not 'query => file|file': {line}");
            list.Add(new RetrievalQuestion(parts[0], files));
        }
        return list.Count > 0 ? list : throw new EvalTaskException("The question file has no questions.");
    }

    public static int? Rank(IEnumerable<string> paths, IReadOnlyList<string> expected)
    {
        var i = paths.Distinct(StringComparer.Ordinal).ToList().FindIndex(p => expected.Contains(p, StringComparer.Ordinal));
        return i < 0 ? null : i + 1;
    }

    public static async Task<IReadOnlyList<RetrievalRow>> RunAsync(string workspace, IReadOnlyList<RetrievalQuestion> questions, CancellationToken ct)
    {
        // A renamed file would otherwise count as a miss of the search.
        foreach (var f in questions.SelectMany(q => q.Expected))
            if (!File.Exists(Path.Combine(workspace, f))) throw new EvalTaskException($"Expected file not in the workspace: {f}");

        var userData = Directory.CreateTempSubdirectory("ass-retrieval-").FullName;
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
            services.AddAss(new AppPaths(workspace, userData, AppContext.BaseDirectory));
            await using var sp = services.BuildServiceProvider();
            var mediator = sp.GetRequiredService<IMediator>();
            var rows = new List<RetrievalRow>();
            foreach (var q in questions)
            {
                var search = await mediator.Send(new SearchCodeQuery(q.Query), ct);
                if (search.IsFailure) throw new EvalTaskException($"search_code failed: {search.Error!.Message}");
                var words = Regex.Matches(q.Query, @"\w{3,}").Select(m => m.Value).Distinct();
                var grep = await mediator.Send(new GrepFilesQuery(new GrepOptions(string.Join('|', words), "**/*.cs", IgnoreCase: true, FilesOnly: true)), ct);
                if (grep.IsFailure) throw new EvalTaskException($"grep failed: {grep.Error!.Message}");
                rows.Add(new RetrievalRow(q, Rank(search.Value.Hits.Select(h => h.Path), q.Expected),
                    Rank(grep.Value.Files.OrderByDescending(f => f.Matches).ThenBy(f => f.Path, StringComparer.Ordinal).Take(Depth).Select(f => f.Path), q.Expected)));
            }
            return rows;
        }
        finally { Directory.Delete(userData, recursive: true); }
    }

    public static string Render(IReadOnlyList<RetrievalRow> rows, TimeSpan elapsed)
    {
        static string R(int? rank) => rank?.ToString(CultureInfo.InvariantCulture) ?? "-";
        var sb = new StringBuilder("search\tgrep\tquery\n");
        foreach (var r in rows) sb.Append(CultureInfo.InvariantCulture, $"{R(r.Search)}\t{R(r.Grep)}\t{r.Question.Query}\n");
        void Line(string name, Func<RetrievalRow, int?> rank) => sb.Append(CultureInfo.InvariantCulture,
            $"{name}: first {rows.Count(r => rank(r) == 1)}, top 3 {rows.Count(r => rank(r) <= 3)}, shown at all {rows.Count(r => rank(r) is not null)} of {rows.Count}; MRR {rows.Average(r => rank(r) is { } n ? 1.0 / n : 0):0.00}\n");
        sb.Append('\n');
        Line("search_code", r => r.Search);
        Line("grep", r => r.Grep);
        return sb.Append(CultureInfo.InvariantCulture, $"{elapsed.TotalSeconds:0.0} s").ToString();
    }

    public static async Task<int> RunAndPrintAsync(string questionFile, string workspace, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(questionFile)) throw new EvalTaskException($"Question file not found: {questionFile}");
            var questions = Parse(await File.ReadAllTextAsync(questionFile, ct));
            var sw = Stopwatch.StartNew();
            var rows = await RunAsync(Path.GetFullPath(workspace), questions, ct);
            Console.WriteLine(Render(rows, sw.Elapsed));
            return 0;
        }
        catch (EvalTaskException ex) { Console.Error.WriteLine(ex.Message); return 66; }
    }
}

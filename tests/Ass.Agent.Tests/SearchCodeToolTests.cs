using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

internal sealed class FakeCodeSearch : ICodeSearch
{
    public CodeSearchResult Result { get; set; } = new([], 0, 0, [], [], 0, 1);
    public Error? Failure { get; set; }
    public CodeSearchRequest? Last { get; private set; }
    public Task<Result<CodeSearchResult>> SearchAsync(CodeSearchRequest request, CancellationToken ct)
    {
        Last = request;
        return Task.FromResult(Failure is { } e ? Result<CodeSearchResult>.Fail(e) : Result<CodeSearchResult>.Ok(Result));
    }
}

public class SearchCodeToolTests
{
    private static CodeSearchHit Hit(int n, CodeSearchSource? source = null, CodeSearchUsage? usage = null, int lines = 3) =>
        new($"src/Core/File{n}.cs", 10, 10 + lines - 1, "method", $"M{n}", "Core.Service", $"public void M{n}()", "name: retry", source, usage);

    [Fact]
    public void Is_registered_read_only_without_approval()
    {
        using var host = new ToolHost();
        Assert.Contains(ToolNames.SearchCode, ToolNames.All);
        Assert.DoesNotContain(ToolNames.SearchCode, ToolNames.AlwaysApproval);
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "search_code"));
    }

    [Fact]
    public async Task Shows_code_with_line_numbers_usages_and_where_the_rest_is()
    {
        using var host = new ToolHost();
        host.CodeSearch.Result = new CodeSearchResult(
            [
                Hit(1, new CodeSearchSource(["public void M1()", "{"], Cut: true), new CodeSearchUsage(7, [new CodeSearchSite("src/App/Use.cs", 4, "s.M1();")], 1, [new CodeSearchSite("src/App/Impl.cs", 9, "Impl.M1()")]), lines: 50),
                Hit(2),
            ],
            40, 12, [new CodeSearchProject("Core", 30), new CodeSearchProject("App", 10)], ["zxqw"], 0, 100);
        var text = (await host.Call("search_code", ("query", "retry zxqw"), ("path", " "), ("kind", " method "))).ReplaceLineEndings("\n");
        Assert.Equal(new CodeSearchRequest("retry zxqw", null, "method", 15), host.CodeSearch.Last);
        Assert.StartsWith("Showing 2 of 40 matching declarations (12 match every known term). Matching every term, by project: Core 30, App 10. Narrow with path or kind. Not found anywhere: zxqw.\n", text);
        Assert.Contains("""

            1. src/Core/File1.cs:10-59 Core.Service: public void M1() [name: retry]
              implementations/overrides: 1
                src/App/Impl.cs:9: Impl.M1()
              references: 7, e.g.
                src/App/Use.cs:4: s.M1();
            """.ReplaceLineEndings("\n"), text);
        Assert.Contains("\n10\tpublic void M1()\n11\t{\n[cut: lines 12-59 not shown; read_file with offset_line=12]", text);
        Assert.EndsWith("\n2. src/Core/File2.cs:10-12 Core.Service: public void M2() [name: retry]", text);
    }

    [Fact]
    public async Task The_largest_default_result_fits_and_a_sub_agents_cut_keeps_the_best_hits()
    {
        using var host = new ToolHost();
        var source = new CodeSearchSource(Enumerable.Range(0, 40).Select(_ => new string('x', 400)).ToList(), Cut: true);
        var hits = Enumerable.Range(1, 15).Select(n => Hit(n, n <= 3 ? source : null, lines: 200)).ToList();
        host.CodeSearch.Result = new CodeSearchResult(hits, 900, 20, [new CodeSearchProject("Core", 900)], [], 0, 100);
        var text = await host.Call("search_code", ("query", "retry"));
        Assert.True(text.Length <= ToolOutput.MaxChars, $"{text.Length}");
        Assert.Contains("\n15. ", text);
        Assert.Contains("2. src/Core/File2.cs", ToolOutput.Bound(text, 6_000));

        host.CodeSearch.Result = host.CodeSearch.Result with { Hits = [.. hits, .. Enumerable.Range(16, 35).Select(n => Hit(n) with { Signature = new string('s', 220) })] };
        Assert.Contains("[output truncated:", await host.Call("search_code", ("query", "retry"), ("max_results", 50)));
    }

    [Fact]
    public async Task Finding_nothing_says_what_to_try_next()
    {
        using var host = new ToolHost();
        host.CodeSearch.Result = new CodeSearchResult([], 0, 0, [], ["zxqw"], 0, 12);
        var nothing = await host.Call("search_code", ("query", "zxqw"));
        Assert.Contains("No matching declarations in 12 C# file(s). Not found anywhere in the C# code: zxqw.", nothing);
        Assert.Contains("synonyms", nothing);

        host.CodeSearch.Result = new CodeSearchResult([], 0, 0, [new CodeSearchProject("Core", 4)], [], 4, 12);
        Assert.Contains("4 declaration(s) match outside the requested path or kind, by project: Core 4.", await host.Call("search_code", ("query", "retry")));

        host.CodeSearch.Result = new CodeSearchResult([], 0, 0, [], [], 0, 0);
        Assert.StartsWith("No C# files", await host.Call("search_code", ("query", "retry")));

        host.CodeSearch.Failure = Error.Of("path.not_found", "'x' does not exist.");
        Assert.StartsWith("ERROR [path.not_found]", await host.Call("search_code", ("query", "retry")));
    }
}

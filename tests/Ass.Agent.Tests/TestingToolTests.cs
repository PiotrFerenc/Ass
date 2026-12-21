using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class TestingToolTests
{
    private sealed class ScriptShell(Func<string, (int, string)> script) : IShellRunner
    {
        public List<string> Ran { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct)
        {
            Ran.Add(request.Command);
            var (exit, output) = script(request.Command);
            return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output, false, false, TimeSpan.Zero)));
        }
    }

    private static ToolHost Host(ScriptShell shell)
    {
        var host = new ToolHost(s => s.AddSingleton<IShellRunner>(shell));
        host.Policy.Decide = c => c.StartsWith("dotnet format") && !c.Contains("--verify-no-changes") ? CommandDecision.RequireApproval : CommandDecision.Allow;
        return host;
    }

    [Fact]
    public void Tool_names_registration_and_approval()
    {
        using var host = new ToolHost();
        Assert.Equal(["list_tests", "run_affected_tests", "preview_format_code", "apply_format_code"], ToolNames.TestingAll);
        foreach (var n in ToolNames.TestingAll) Assert.Contains(n, ToolNames.All);
        Assert.Contains(ToolNames.ApplyFormatCode, ToolNames.AlwaysApproval);
        Assert.DoesNotContain(ToolNames.PreviewFormatCode, ToolNames.AlwaysApproval);
        Assert.IsType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == ToolNames.ApplyFormatCode));
        foreach (var n in new[] { ToolNames.ListTests, ToolNames.RunAffectedTests, ToolNames.PreviewFormatCode })
            Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == n));
        Assert.Contains("read-only", host.Tools.Single(t => t.Name == ToolNames.ListTests).Description);
    }

    [Fact]
    public async Task List_tests_renders_names_and_build_failure()
    {
        using (var host = Host(new ScriptShell(_ => (0, "The following Tests are available:\n    N.A.One\n    N.B.Two\n"))))
        {
            var text = await host.Call("list_tests", ("filter", "b."));
            Assert.Contains("1 of 2 test(s) match", text);
            Assert.Contains("N.B.Two", text);
            Assert.DoesNotContain("N.A.One", text);
        }
        using (var host = Host(new ScriptShell(_ => (1, "/ws/A.cs(1,1): error CS1002: ; expected [/ws/A.csproj]"))))
            Assert.Contains("Listing tests FAILED", await host.Call("list_tests"));
    }

    [Fact]
    public async Task Run_affected_tests_with_nothing_mapped_gives_clear_message()
    {
        var shell = new ScriptShell(_ => (0, ""));
        using var host = Host(shell);
        var text = await host.Call("run_affected_tests", ("paths", new[] { "README.md" }));
        Assert.StartsWith("No tests were run", text);
        Assert.Empty(shell.Ran);
    }

    [Fact]
    public async Task Preview_format_stores_preview_and_apply_unknown_id_is_an_error()
    {
        var shell = new ScriptShell(c => c.Contains("--verify-no-changes")
            ? (2, "/ws/a.cs(2,1): error WHITESPACE: Fix whitespace formatting. Insert '\\s'. [/ws/A.csproj]")
            : (0, "ok"));
        using var host = Host(shell);
        File.WriteAllText(Path.Combine(host.Dir.Path, "a.cs"), "class A{}");
        var text = await host.Call("preview_format_code", ("files", new[] { "a.cs" }));
        Assert.Contains("Preview id: fmt-", text);
        Assert.Contains("WHITESPACE", text);
        Assert.Contains("Nothing has been written yet", text);
        var id = text.Split('\n')[0]["Preview id: ".Length..].Trim();

        Assert.StartsWith("ERROR [format.unknown_preview]", await host.Call("apply_format_code", ("preview_id", "fmt-nope")));
        var applied = await host.Call("apply_format_code", ("preview_id", id));
        Assert.StartsWith("Formatted. Files: a.cs", applied);
        Assert.Equal("dotnet format --no-restore --include a.cs", shell.Ran[^1]);
    }

    [Fact]
    public async Task A_format_preview_is_applied_in_the_next_turn_unless_its_files_changed()
    {
        var shell = new ScriptShell(c => c.Contains("--verify-no-changes")
            ? (2, "/ws/a.cs(2,1): error WHITESPACE: Fix whitespace formatting. Insert '\\s'. [/ws/A.csproj]")
            : (0, "ok"));
        using var host = Host(shell);
        var file = Path.Combine(host.Dir.Path, "a.cs");
        File.WriteAllText(file, "class A{}");
        static string Id(string text) => text.Split('\n')[0]["Preview id: ".Length..].Trim();
        var hooks = host.Services.GetRequiredService<Ass.Agent.Runtime.IAgentTurnHooks>();

        // Turn 1 previews, turn 2 ("ok, apply it") applies.
        var first = Id(await host.Call("preview_format_code", ("files", new[] { "a.cs" })));
        await hooks.BeginTurnAsync(default);
        Assert.StartsWith("Formatted. Files: a.cs", await host.Call("apply_format_code", ("preview_id", first)));

        // The same flow, but the file was edited between the turns: the preview is refused, not applied blindly.
        var second = Id(await host.Call("preview_format_code", ("files", new[] { "a.cs" })));
        await hooks.BeginTurnAsync(default);
        File.WriteAllText(file, "class A{ int x; }");
        var ran = shell.Ran.Count;
        var stale = await host.Call("apply_format_code", ("preview_id", second));
        Assert.StartsWith("ERROR [format.stale]", stale);
        Assert.Contains("'a.cs' changed since the preview", stale);
        Assert.Equal(ran, shell.Ran.Count);                        // dotnet format did not run

        var unknown = await host.Call("apply_format_code", ("preview_id", "fmt-nope"));
        Assert.Contains("unknown or expired", unknown);
        Assert.DoesNotContain("turn", unknown);
    }

    [Fact]
    public async Task Preview_format_rejects_invalid_files_without_running()
    {
        var shell = new ScriptShell(_ => (0, ""));
        using var host = Host(shell);
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("preview_format_code", ("files", new[] { "../a.cs" })));
        Assert.Empty(shell.Ran);
    }
}

using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class BuildToolTests
{
    private sealed class OutputShell(int exit, string output) : IShellRunner
    {
        public List<string> Ran { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct)
        { Ran.Add(request.Command); return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output, false, false, TimeSpan.Zero))); }
    }

    private static ToolHost Host(OutputShell shell) => new(s => s.AddSingleton<IShellRunner>(shell));

    [Fact]
    public void Tools_are_listed_and_read_only()
    {
        using var host = new ToolHost();
        foreach (var name in new[] { ToolNames.BuildProject, ToolNames.RunTests })
        {
            Assert.Contains(name, ToolNames.All);
            Assert.DoesNotContain(name, ToolNames.AlwaysApproval);
            var tool = host.Tools.Single(t => t.Name == name);
            Assert.IsNotType<ApprovalRequiredAIFunction>(tool);
            Assert.Contains("read-only", tool.Description);
        }
        Assert.Equal("build_project", ToolNames.BuildProject);
        Assert.Equal("run_tests", ToolNames.RunTests);
        var schema = ((AIFunction)host.Tools.Single(t => t.Name == "run_tests")).JsonSchema.ToString();
        Assert.Contains("filters", schema);
        Assert.Contains("project", schema);
        Assert.Contains("configuration", ((AIFunction)host.Tools.Single(t => t.Name == "build_project")).JsonSchema.ToString());
    }

    [Fact]
    public async Task Build_failure_is_rendered_compactly_without_raw_output()
    {
        var shell = new OutputShell(1, "noise line\n/ws/src/A.cs(4,9): error CS0103: The name 'x' does not exist in the current context [/ws/src/A.csproj]\n/ws/src/A.cs(8,1): warning CS0168: unused [/ws/src/A.csproj]\n");
        using var host = Host(shell);
        host.Policy.Decide = _ => CommandDecision.Allow;
        var text = await host.Call("build_project");
        Assert.Contains("Build FAILED", text);
        Assert.Contains("1 error(s), 1 warning(s)", text);
        Assert.Contains("CS0103", text);
        Assert.Contains("(4,9)", text);
        Assert.DoesNotContain("noise line", text);
        Assert.Equal("dotnet build --nologo -v:q -clp:NoSummary", shell.Ran.Single());
    }

    [Fact]
    public async Task Build_success_and_run_tests_rendering()
    {
        var ok = new OutputShell(0, "");
        using (var host = Host(ok))
        {
            host.Policy.Decide = _ => CommandDecision.Allow;
            Assert.Equal("Build succeeded.", await host.Call("build_project"));
        }

        var fail = new OutputShell(1, "  Failed T.A [1 ms]\n  Error Message:\n   expected 1 got 2\n  Stack Trace:\n     at T.A() in /ws/tests/A.cs:line 8\n\nFailed!  - Failed:     1, Passed:     2, Skipped:     0, Total:     3, Duration: 1 ms - T.dll (net10.0)");
        using (var host = Host(fail))
        {
            host.Policy.Decide = _ => CommandDecision.Allow;
            var text = await host.Call("run_tests", ("filters", new[] { "FullyQualifiedName~T", "Name=B" }));
            Assert.Contains("Tests FAILED", text);
            Assert.Contains("failed 1, passed 2", text);
            Assert.Contains("FAILED T.A", text);
            Assert.Contains("expected 1 got 2", text);
            Assert.Contains("tests/A.cs:8", text.Replace("/ws/", ""));
            Assert.Contains("--filter \"FullyQualifiedName~T|Name=B\"", fail.Ran.Single());
        }
    }

    [Fact]
    public async Task Run_tests_reports_build_failure_and_invalid_filter()
    {
        var shell = new OutputShell(1, "/ws/A.cs(1,1): error CS1002: ; expected [/ws/A.csproj]");
        using var host = Host(shell);
        host.Policy.Decide = _ => CommandDecision.Allow;
        Assert.Contains("tests did not run", await host.Call("run_tests"));
        var bad = await host.Call("run_tests", ("filters", new[] { "A|B" }));
        Assert.StartsWith("ERROR [validation.invalid]", bad);
        Assert.Single(shell.Ran);
    }

    [Fact]
    public async Task Not_allowed_command_is_an_error_text()
    {
        var shell = new OutputShell(0, "");
        using var host = Host(shell);   // default policy: RequireApproval
        Assert.StartsWith("ERROR [command.denied]", await host.Call("build_project"));
        Assert.Empty(shell.Ran);
    }
}

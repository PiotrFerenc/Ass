using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class NuGetToolTests
{
    private sealed class ScriptedShell(Func<string, string> output, Action<string>? sideEffect = null, int exit = 0) : IShellRunner
    {
        public List<string> Ran { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct)
        {
            Ran.Add(request.Command);
            sideEffect?.Invoke(request.Command);
            return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output(request.Command), false, false, TimeSpan.Zero)));
        }
    }

    private static ToolHost Host(ScriptedShell shell, CommandDecision decision = CommandDecision.Allow)
    {
        var host = new ToolHost(s => s.AddSingleton<IShellRunner>(shell));
        host.Policy.Decide = _ => decision;
        return host;
    }

    [Fact]
    public void Tools_are_listed_and_only_nuget_add_needs_approval()
    {
        using var host = new ToolHost();
        foreach (var name in ToolNames.NuGetAll) Assert.Contains(name, ToolNames.All);
        Assert.Equal(["nuget_search", "nuget_list_outdated", "nuget_add"], ToolNames.NuGetAll);
        Assert.Equal(["nuget_add"], ToolNames.NuGetApproval);
        Assert.Contains("nuget_add", ToolNames.AlwaysApproval);
        Assert.DoesNotContain("nuget_search", ToolNames.AlwaysApproval);
        Assert.IsType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "nuget_add"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "nuget_search"));
        Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "nuget_list_outdated"));
    }

    [Fact]
    public async Task Search_renders_hits_with_truncated_description()
    {
        var longDesc = new string('x', 500);
        var shell = new ScriptedShell(_ => "{\"version\":2,\"problems\":[],\"searchResult\":[{\"sourceName\":\"nuget.org\",\"packages\":[{\"id\":\"Serilog\",\"latestVersion\":\"4.4.2\",\"totalDownloads\":1234567,\"description\":\"" + longDesc + "\"}]}]}");
        using var host = Host(shell);
        var text = await host.Call("nuget_search", ("query", "serilog"), ("take", 3), ("prerelease", true));
        Assert.Contains("Serilog 4.4.2  (1,234,567 downloads)", text);
        Assert.DoesNotContain(longDesc, text);
        Assert.EndsWith("...", text);
        Assert.Equal("dotnet package search \"serilog\" --take 3 --prerelease --format json --verbosity detailed", shell.Ran.Single());
    }

    [Fact]
    public async Task Search_rejects_bad_query_and_reports_cli_failure_as_text()
    {
        var shell = new ScriptedShell(_ => "Unable to load the service index", exit: 1);
        using var host = Host(shell);
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("nuget_search", ("query", "a; ls")));
        Assert.Empty(shell.Ran);
        var text = await host.Call("nuget_search", ("query", "serilog"));
        Assert.StartsWith("ERROR [nuget.failed]", text);
        Assert.Contains("Unable to load the service index", text);
    }

    [Fact]
    public async Task List_outdated_runs_both_queries_and_renders_them()
    {
        var shell = new ScriptedShell(cmd => cmd.Contains("--outdated")
            ? """{"projects":[{"path":"/ws/A.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Newtonsoft.Json","requestedVersion":"12.0.1","resolvedVersion":"12.0.1","latestVersion":"13.0.4"}]}]}]}"""
            : """{"projects":[{"path":"/ws/A.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Newtonsoft.Json","resolvedVersion":"12.0.1","vulnerabilities":[{"severity":"High","advisoryurl":"https://github.com/advisories/GHSA-x"}]}]}]}]}""");
        using var host = Host(shell);
        var text = await host.Call("nuget_list_outdated", ("include_transitive", true));
        Assert.Contains("Newtonsoft.Json: 12.0.1 -> 13.0.4", text);
        Assert.Contains("High https://github.com/advisories/GHSA-x", text);
        Assert.Equal(["dotnet list package --outdated --format json", "dotnet list package --vulnerable --include-transitive --format json"], shell.Ran);

        shell.Ran.Clear();
        var only = await host.Call("nuget_list_outdated", ("include_vulnerable", false));
        Assert.DoesNotContain("ulnerable", only);
        Assert.Single(shell.Ran);
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("nuget_list_outdated", ("project", "../x.csproj")));
    }

    [Fact]
    public async Task Add_runs_command_and_shows_project_diff()
    {
        var dir = new TempDir();
        try
        {
            var projectPath = Path.Combine(dir.Path, "A.csproj");
            File.WriteAllText(projectPath, "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"X\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n");
            var shell = new ScriptedShell(_ => "info : PackageReference for package 'Foo' added", _ =>
                File.WriteAllText(projectPath, "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"X\" Version=\"1.0.0\" />\n    <PackageReference Include=\"Foo\" Version=\"2.0.0\" />\n  </ItemGroup>\n</Project>\n"));
            using var h = new ToolHost(s =>
            {
                s.AddSingleton<IFileSystem>(new FakeFileSystem(dir.Path));
                s.AddSingleton<IShellRunner>(shell);
            });
            h.Policy.Decide = _ => CommandDecision.RequireApproval;   // approval already happened at the tool level
            var text = await h.Call("nuget_add", ("packages", new[] { new PackageItem("A.csproj", "Foo", "2.0.0") }));
            Assert.Contains("Command: dotnet add A.csproj package Foo --version 2.0.0", text);
            Assert.Contains("Package added.", text);
            Assert.Contains("+    <PackageReference Include=\"Foo\" Version=\"2.0.0\" />", text);
            Assert.DoesNotContain("\n-  ", text);
            Assert.Equal(1, h.Checkpoints.Created);

            h.Policy.Decide = _ => CommandDecision.Deny;
            Assert.StartsWith("ERROR [command.denied]", await h.Call("nuget_add", ("packages", new[] { new PackageItem("A.csproj", "Foo") })));
            h.Policy.Decide = _ => CommandDecision.Allow;
            Assert.StartsWith("ERROR [path.not_found]", await h.Call("nuget_add", ("packages", new[] { new PackageItem("Missing.csproj", "Foo") })));
            Assert.StartsWith("ERROR [validation.invalid]", await h.Call("nuget_add", ("packages", new[] { new PackageItem("../Evil.csproj", "Foo") })));
            Assert.Single(shell.Ran);
        }
        finally { dir.Dispose(); }
    }
}

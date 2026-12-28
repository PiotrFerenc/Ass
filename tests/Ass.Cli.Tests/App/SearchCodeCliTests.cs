using Ass.Agent.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Cli.Tests.App;

public class SearchCodeCliTests
{
    /// <summary>The whole chain in the real container, without a solution to load: the ignore rules of glob and grep apply and links are not followed.</summary>
    [Fact]
    public async Task Ignored_and_linked_files_are_not_searched()
    {
        await using var app = new TestComposition();
        app.Write(".gitignore", "vendor/\n");
        app.Write("src/App.csproj", "<Project />");
        app.Write("src/Retry.cs", "class RetryPolicy { }\n");
        app.Write("vendor/Copy.cs", "class RetryPolicyCopy { }\n");
        app.Write("src/obj/Gen.cs", "class RetryPolicyGen { }\n");
        var root = app.Services.GetRequiredService<Ass.Application.Abstractions.IWorkspaceRoot>().RootPath;
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(root, "src", "Link.cs"), Path.Combine(root, "vendor", "Copy.cs"));
        var tool = (AIFunction)app.Services.GetServices<AITool>().Single(t => t.Name == ToolNames.SearchCode);
        async Task<string> Call(string query) => (await tool.InvokeAsync(new AIFunctionArguments { ["query"] = query }))!.ToString()!;

        Assert.StartsWith("1 matching declaration(s).\n\n1. src/Retry.cs:1-1 class RetryPolicy [name: retry, policy]\n1\tclass RetryPolicy { }", (await Call("RetryPolicy")).ReplaceLineEndings("\n"));

        app.Write(".gitignore", "");
        Assert.Contains("vendor/Copy.cs:1-1", await Call("RetryPolicy")); // the rules are read again by every search
    }
}

namespace Ass.Agent.Tests;

public class NavigationToolTests
{
    [Fact]
    public void Navigation_tools_are_registered_read_only_and_without_approval()
    {
        using var host = new ToolHost();
        foreach (var name in new[] { "find_implementations", "get_call_hierarchy", "get_symbol_info", "get_type_members" })
        {
            Assert.Contains(name, Ass.Agent.Tools.ToolNames.All);
            var tool = host.Tools.Single(t => t.Name == name);
            Assert.IsNotType<Microsoft.Extensions.AI.ApprovalRequiredAIFunction>(tool);
        }
    }

    [Fact]
    public async Task Tools_format_results_as_bounded_text()
    {
        using var host = new ToolHost();
        Assert.Contains("Class Impl in Ns at Impl.cs:4:14", await host.Call("find_implementations", ("qualified_name", "Ns.IFoo")));

        var calls = await host.Call("get_call_hierarchy", ("qualified_name", "Ns.Foo.Bar"), ("depth", 2));
        Assert.Contains("Callers", calls);
        Assert.Contains("  Ns.Baz.Run() at Baz.cs:9:5", calls);
        Assert.Contains("showing 2 of 5", calls);

        var info = await host.Call("get_symbol_info", ("qualified_name", "Ns.Foo.Bar"));
        Assert.Contains("Signature: public int Bar()", info);
        Assert.Contains("Summary: Does bar.", info);

        var members = await host.Call("get_type_members", ("qualified_name", "Ns.Foo"), ("include_inherited", true));
        Assert.Contains("Method: public int Bar()", members);
        Assert.Contains("showing 1 of 3", members);
    }

    [Fact]
    public async Task Missing_symbol_reference_returns_error_text()
    {
        using var host = new ToolHost();
        Assert.StartsWith("ERROR [", await host.Call("get_symbol_info"));
        Assert.StartsWith("ERROR [", await host.Call("get_type_members", ("qualified_name", " ")));
    }
}

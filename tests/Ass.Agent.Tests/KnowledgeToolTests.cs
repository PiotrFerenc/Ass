using Ass.Agent.Tools;
using Ass.Application.Models;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

public class KnowledgeToolTests
{
    [Fact]
    public void Tools_are_listed_read_only_and_need_no_approval()
    {
        using var host = new ToolHost();
        Assert.Equal(["knowledge_search", "knowledge_read", "knowledge_list"], ToolNames.KnowledgeAll);
        foreach (var name in ToolNames.KnowledgeAll)
        {
            Assert.Contains(name, ToolNames.All);
            Assert.DoesNotContain(name, ToolNames.AlwaysApproval);
            Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == name));
        }
    }

    [Fact]
    public async Task Without_configuration_every_tool_answers_with_a_clear_error()
    {
        using var host = new ToolHost();
        Assert.StartsWith("ERROR [kb.not_configured]", await host.Call("knowledge_search", ("query", "x")));
        Assert.StartsWith("ERROR [kb.not_configured]", await host.Call("knowledge_read", ("path", "a.md")));
        Assert.StartsWith("ERROR [kb.not_configured]", await host.Call("knowledge_list"));
    }

    [Fact]
    public async Task Search_renders_files_lines_and_sections()
    {
        using var host = new ToolHost();
        host.Knowledge.Configured = true;
        host.Knowledge.Hits.Add(new KnowledgeHit("ops/deploy.md", 212, 2, [new KnowledgeLine(14, "Run the rollback script", "Rollback"), new KnowledgeLine(30, "staging first", null)]));
        host.Knowledge.Hits.Add(new KnowledgeHit("faq.md", 101, 1, []));
        var text = await host.Call("knowledge_search", ("query", "rollback staging"), ("glob", "**/*.md"), ("max_results", 1));
        Assert.Contains("ops/deploy.md (score 212, 2 word(s) matched)", text);
        Assert.Contains("  L14 [Rollback]: Run the rollback script", text);
        Assert.Contains("  L30: staging first", text);
        Assert.Contains("1 more matching files omitted", text);
        Assert.Equal("rollback staging|**/*.md|1", host.Knowledge.Queries.Single());
    }

    [Fact]
    public async Task Search_without_hits_suggests_what_to_do_and_rejects_blank_query()
    {
        using var host = new ToolHost();
        host.Knowledge.Configured = true;
        Assert.Contains("No matches in 12 files", await host.Call("knowledge_search", ("query", "nothing")));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("knowledge_search", ("query", " ")));
        Assert.Empty(host.Knowledge.Queries.Skip(1));
    }

    [Fact]
    public async Task Read_and_list_render_files()
    {
        using var host = new ToolHost();
        host.Knowledge.Configured = true;
        host.Knowledge.Files["a/b.md"] = "# Title\nbody";
        var read = await host.Call("knowledge_read", ("path", "a/b.md"));
        Assert.Contains("a/b.md (2 lines total", read);
        Assert.Contains("1\t# Title", read);
        Assert.Contains("a/b.md (12 bytes)", await host.Call("knowledge_list"));
        Assert.StartsWith("ERROR [file.not_found]", await host.Call("knowledge_read", ("path", "zzz.md")));
    }
}

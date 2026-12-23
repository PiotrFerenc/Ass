using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class ToolCatalogTests
{
    [Fact]
    public void Registers_all_tools_with_stable_snake_case_names_and_descriptions()
    {
        using var host = new ToolHost();
        var tools = host.Tools;
        Assert.Equal(ToolNames.All.Order(), tools.Select(t => t.Name).Order());
        Assert.Equal(ToolNames.All.Count, tools.Count);
        foreach (var t in tools)
        {
            Assert.Matches("^[a-z]+(_[a-z]+)*$", t.Name);
            Assert.True(t.Description.Length > 30, t.Name);
        }
        Assert.DoesNotContain(tools, t => t.Name.Contains("ass_dir", StringComparison.Ordinal));
    }

    [Fact]
    public void Approval_wrapping_per_tool()
    {
        using var host = new ToolHost();
        var wrapped = host.Tools.Where(t => t is ApprovalRequiredAIFunction).Select(t => t.Name).Order().ToList();
        var expected = new[] { "write_file", "edit_file", "git_commit", "git_create_branch", "apply_refactoring", "apply_syntax_edit", "run_shell" }.Concat(ToolNames.AlwaysApproval).Distinct().Order().ToList();
        Assert.Equal(expected, wrapped);
    }

    [Fact]
    public void Tool_schemas_use_snake_case_parameters_and_document_limits()
    {
        using var host = new ToolHost();
        // Limits that only explain a failure live in the error text (see Preview_errors_carry_the_limits_of_the_tool), not in the description.
        Assert.Contains("yield", ToolCatalog.Limits["preview_extract_method"]);
        Assert.Contains("await", ToolCatalog.Limits["preview_extract_method"]);
        Assert.Contains("analyzers", ToolCatalog.Limits["preview_apply_code_fix"]);
        Assert.DoesNotContain("Limits:", string.Join("\n", host.Tools.Select(t => t.Description)));
        // A limit the model needs in order to make the call at all stays in the description.
        Assert.Contains("default", host.Tools.Single(t => t.Name == "preview_change_signature").Description);
        Assert.Contains("switch", host.Tools.Single(t => t.Name == "git_create_branch").Description, StringComparison.OrdinalIgnoreCase);
        var schema = ((AIFunction)host.Tools.Single(t => t.Name == "edit_file")).JsonSchema.ToString();
        Assert.Contains("old_text", schema);
        Assert.Contains("replace_all", schema);
    }
}

public class ToolAdapterTests
{
    [Fact]
    public async Task Read_file_returns_numbered_lines_and_errors_with_code()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "a.txt"), "one\ntwo\n");
        var ok = await host.Call("read_file", ("path", "a.txt"));
        Assert.Contains("1\tone", ok);
        Assert.Contains("2\ttwo", ok);
        var bad = await host.Call("read_file", ("path", "missing.txt"));
        Assert.StartsWith("ERROR [path.not_found]", bad);
    }

    [Fact]
    public async Task Validation_errors_are_returned_as_text_with_code()
    {
        using var host = new ToolHost();
        var r = await host.Call("get_outline", ("path", ""));
        Assert.StartsWith("ERROR [", r);
    }

    [Fact]
    public async Task Large_output_is_bounded()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "big.txt"), new string('x', 200_000));
        var r = await host.Call("read_file", ("path", "big.txt"));
        Assert.True(r.Length <= ToolOutput.MaxChars);
        Assert.Contains("[line 1 is longer than the output limit and was cut]", r);
    }

    [Fact]
    public async Task Roslyn_truncation_markers_become_plain_sentences()
    {
        using var host = new ToolHost();
        var sym = await host.Call("find_symbols", ("query", "Foo"));
        Assert.Contains("Class Foo in Ns at Foo.cs:3:14", sym);
        Assert.Contains("results truncated", sym);
        Assert.DoesNotContain("...", sym.Replace("results truncated.", ""));

        var refs = await host.Call("find_references", ("qualified_name", "Ns.Foo"));
        Assert.Contains("A.cs:5:2", refs);
        Assert.Contains("results truncated", refs);
        Assert.DoesNotContain(":0:0", refs);

        var diags = await host.Call("get_diagnostics");
        Assert.Contains("Warning CS0168 A.cs:7:9", diags);
        Assert.Contains("results truncated", diags);
        Assert.DoesNotContain("ASS-TRUNCATED", diags);
    }

    [Fact]
    public async Task Outline_go_to_definition_error_and_git_tools()
    {
        using var host = new ToolHost();
        Assert.Contains("  Method Bar (line 5)", await host.Call("get_outline", ("path", "Foo.cs")));
        Assert.StartsWith("ERROR [symbol.not_found]", await host.Call("go_to_definition", ("qualified_name", "X")));
        Assert.Contains("Branch: main", await host.Call("git_status"));
        Assert.Equal("STAGED-DIFF", await host.Call("git_diff", ("staged", true)));
        Assert.Equal("Committed: abc123", await host.Call("git_commit", ("message", "m")));
        Assert.Contains("switched to it", await host.Call("git_create_branch", ("name", "feat")));
    }

    [Fact]
    public async Task Edit_and_write_mutate_through_mediator_and_take_one_checkpoint_per_turn()
    {
        using var host = new ToolHost();
        File.WriteAllText(Path.Combine(host.Dir.Path, "a.txt"), "hello");
        var r = await host.Call("edit_file", ("path", "a.txt"), ("old_text", "hello"), ("new_text", "bye"));
        Assert.Equal("Edited a.txt (+1 -1).", r);   // a summary: the diff the model just sent is not echoed back
        Assert.Equal("bye", File.ReadAllText(Path.Combine(host.Dir.Path, "a.txt")));
        await host.Call("write_file", ("path", "b.txt"), ("content", "x"));
        Assert.Equal(1, host.Checkpoints.Created);
    }

    [Fact]
    public async Task Preview_tools_return_id_and_diff_and_errors_are_clear()
    {
        using var host = new ToolHost();
        var r = await host.Call("preview_rename", ("renames", new[] { new RenameItem("Baz", "Foo.cs", 3, 14) }));
        Assert.Contains("Preview id: p1", r);
        Assert.Contains("+Baz", r);
        Assert.Contains("apply_refactoring", r);
        var ex = await host.Call("preview_extract_method", ("path", "Foo.cs"), ("start_line", 1), ("end_line", 2), ("method_name", "M"));
        Assert.StartsWith("ERROR [refactoring.unsupported]", ex);
        Assert.Contains("Limits of preview_extract_method:", ex);
        Assert.Contains("yield", ex);
        Assert.Contains("Applied", await host.Call("apply_refactoring", ("preview_ids", new[] { "p1" })));
    }

    [Fact]
    public async Task File_level_preview_tools_are_read_only_and_document_limits()
    {
        using var host = new ToolHost();
        foreach (var n in new[] { "preview_extract_interface", "preview_move_types_to_files", "preview_rename_file_to_type", "preview_move_files", "preview_generate_test_skeleton" })
        {
            var t = host.Tools.Single(x => x.Name == n);
            Assert.False(t is ApprovalRequiredAIFunction, n);
            Assert.Contains("apply_refactoring", t.Description);
            Assert.True(ToolCatalog.Limits.ContainsKey(n), n);
        }
        var schema = ((AIFunction)host.Tools.Single(t => t.Name == "preview_extract_interface")).JsonSchema.ToString();
        Assert.Contains("interface_name", schema);
        Assert.Contains("members", schema);
        Assert.Contains("Preview id: p5", await host.Call("preview_extract_interface", ("path", "Foo.cs"), ("line", 3), ("column", 14), ("interface_name", "IFoo")));
        Assert.Contains("Preview id: p6", await host.Call("preview_move_types_to_files", ("path", "Foo.cs"), ("type_names", new[] { "Bar", "Baz" })));
        Assert.Contains("Preview id: move:Foo.cs:X/Foo.cs:", await host.Call("preview_move_files",
            ("moves", System.Text.Json.JsonDocument.Parse("""[{"path":"Foo.cs","destination":"X/Foo.cs","new_namespace":" "}]""").RootElement)));
        var renameError = await host.Call("preview_rename_file_to_type", ("path", "Foo.cs"));
        Assert.StartsWith("ERROR [refactoring.multiple_types]", renameError);
        Assert.Contains("Limits of preview_rename_file_to_type: fails if the file declares zero or several top-level types", renameError);
        Assert.Contains("Preview id: p7", await host.Call("preview_generate_test_skeleton", ("qualified_name", "N.Foo")));
    }

    [Fact]
    public async Task Shell_output_reports_exit_code()
    {
        using var host = new ToolHost();
        var r = await host.Call("run_shell", ("command", "echo hi"));
        Assert.Contains("exit code: 0", r);
        Assert.Contains("out:echo hi", r);
    }

    [Fact]
    public async Task Denied_shell_command_is_an_error_text()
    {
        using var host = new ToolHost();
        host.Policy.Decide = _ => CommandDecision.Deny;
        var r = await host.Call("run_shell", ("command", "rm -rf /"));
        Assert.StartsWith("ERROR [command.denied]", r);
        Assert.Empty(host.Shell.Ran);
    }
}

public class ApprovalSupportTests
{
    [Fact]
    public async Task Preview_provider_gives_diffs_for_file_tools()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        var w = await p.GetDiffAsync("write_file", new Dictionary<string, object?> { ["path"] = "n.txt", ["content"] = "NEW" }, default);
        Assert.Contains("+NEW", w);
        var e = await p.GetDiffAsync("edit_file", new Dictionary<string, object?> { ["path"] = "n.txt", ["old_text"] = "A", ["new_text"] = "B" }, default);
        Assert.Contains("-A", e);
        Assert.Contains("+B", e);
    }

    [Fact]
    public async Task Preview_provider_accepts_json_element_arguments()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        var doc = System.Text.Json.JsonDocument.Parse("{\"path\":\"n.txt\",\"content\":\"VIA-JSON\"}").RootElement;
        var args = new Dictionary<string, object?> { ["path"] = doc.GetProperty("path"), ["content"] = doc.GetProperty("content") };
        Assert.Contains("+VIA-JSON", await p.GetDiffAsync("write_file", args, default));
    }

    [Fact]
    public async Task Preview_provider_returns_stored_diff_for_apply_tools_also_in_the_next_turn()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        await host.Call("preview_rename", ("renames", new[] { new RenameItem("Baz", "Foo.cs", 3, 14) }));
        await host.Call("preview_edit_members",
            ("edits", System.Text.Json.JsonDocument.Parse("""[{"op":"replace","path":"Foo.cs","member":"Bar","source":"void Bar(){}"}]""").RootElement));
        Assert.Contains("+Baz", await p.GetDiffAsync("apply_refactoring", new Dictionary<string, object?> { ["preview_ids"] = new[] { "p1" } }, default));
        Assert.Contains("SYNTAX-DIFF", await p.GetDiffAsync("apply_syntax_edit", new Dictionary<string, object?> { ["preview_id"] = "s1" }, default));

        // The user approves in the turn after the preview: the diff must still be there for the approval prompt.
        await host.Services.GetRequiredService<IAgentTurnHooks>().BeginTurnAsync(default);
        Assert.Contains("+Baz", await p.GetDiffAsync("apply_refactoring", new Dictionary<string, object?> { ["preview_ids"] = new[] { "p1" } }, default));
        Assert.Contains("SYNTAX-DIFF", await p.GetDiffAsync("apply_syntax_edit", new Dictionary<string, object?> { ["preview_id"] = "s1" }, default));

        var unknown = await p.GetDiffAsync("apply_refactoring", new Dictionary<string, object?> { ["preview_ids"] = new[] { "nope" } }, default);
        Assert.Contains("unknown or has expired", unknown);
        Assert.DoesNotContain("turn", unknown);
        var both = await p.GetDiffAsync("apply_refactoring", new Dictionary<string, object?> { ["preview_ids"] = System.Text.Json.JsonDocument.Parse("""["p1","s1","nope"]""").RootElement }, default);
        Assert.StartsWith("=== preview p1\n", both);
        Assert.Contains("SYNTAX-DIFF", both);
        Assert.Contains("=== preview nope\n(no stored diff", both);

        host.Services.GetRequiredService<PreviewCache>().Clear();   // what a new session would do
        Assert.Contains("no stored diff", await p.GetDiffAsync("apply_refactoring", new Dictionary<string, object?> { ["preview_ids"] = new[] { "p1" } }, default));
    }

    [Fact]
    public void Preview_cache_is_bounded()
    {
        var c = new PreviewCache();
        for (var i = 0; i < 100; i++) c.Store("id" + i, "d" + i);
        Assert.Null(c.Get("id0"));
        Assert.Equal("d99", c.Get("id99"));
    }

    [Fact]
    public async Task Preview_provider_for_git_commit_and_shell()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        var c = await p.GetDiffAsync("git_commit", new Dictionary<string, object?> { ["message"] = "fix" }, default);
        Assert.Contains("fix", c);
        Assert.Contains("M a.cs", c);
        Assert.Contains("STAGED-DIFF", c);
        Assert.Contains("WORKTREE-DIFF", c);
        Assert.Equal("dotnet test", await p.GetDiffAsync("run_shell", new Dictionary<string, object?> { ["command"] = "dotnet test" }, default));
        Assert.Null(await p.GetDiffAsync("read_file", null, default));
    }

    [Theory]
    [InlineData(CommandDecision.Allow, true)]
    [InlineData(CommandDecision.Deny, true)]
    [InlineData(CommandDecision.RequireApproval, false)]
    public void Shell_resolver_skips_prompt_unless_approval_required(CommandDecision decision, bool skip)
    {
        using var host = new ToolHost();
        host.Policy.Decide = _ => decision;
        var r = host.Services.GetRequiredService<IApprovalAutoResolver>();
        Assert.Equal(skip, r.ShouldSkipPrompt("run_shell", new Dictionary<string, object?> { ["command"] = "ls" }));
        Assert.False(r.ShouldSkipPrompt("write_file", new Dictionary<string, object?> { ["command"] = "ls" }));
        Assert.False(r.ShouldSkipPrompt("run_shell", null));
    }
}

public class TurnHookTests
{
    private sealed class Hook1(List<string> log) : IAgentTurnHooks
    {
        public ValueTask BeginTurnAsync(CancellationToken ct) { log.Add("b1"); return default; }
        public ValueTask EndTurnAsync(CancellationToken ct) { log.Add("e1"); return default; }
    }

    private sealed class Hook2(List<string> log) : IAgentTurnHooks
    {
        public ValueTask BeginTurnAsync(CancellationToken ct) { log.Add("b2"); return default; }
        public ValueTask EndTurnAsync(CancellationToken ct) { log.Add("e2"); throw new InvalidOperationException(); }
    }

    [Fact]
    public async Task Composite_runs_builtin_first_then_custom_in_order_and_end_in_reverse()
    {
        var log = new List<string>();
        using var host = new ToolHost(s =>
        {
            s.AddSingleton(log);
            s.AddAgentTurnHook<Hook1>();
            s.AddAgentTurnHook<Hook2>();
        });
        var hooks = host.Services.GetRequiredService<IAgentTurnHooks>();
        var turn = host.Services.GetRequiredService<ITurnContext>();
        var before = turn.TurnId;
        turn.MarkCheckpointTaken();

        await hooks.BeginTurnAsync(default);
        Assert.NotEqual(before, turn.TurnId);
        Assert.False(turn.CheckpointTaken);
        await hooks.EndTurnAsync(default);

        Assert.Equal(["b1", "b2", "e2", "e1"], log);
    }

    [Fact]
    public void AddAgent_after_hooks_does_not_replace_composite()
    {
        var s = new ServiceCollection();
        s.AddAgentTurnHook<Hook1>();
        s.AddAgent();
        var d = s.Last(x => x.ServiceType == typeof(IAgentTurnHooks));
        Assert.Equal("CompositeAgentTurnHooks", d.ImplementationType!.Name);
    }
}

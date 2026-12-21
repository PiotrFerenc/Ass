using System.Text.Json;
using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

/// <summary>Core tool adapters that had no call at all, and the result shapes of the ones that had only their happy path.</summary>
public class CoreToolAdapterTests
{
    private sealed class RecordingShell(ShellResult result) : IShellRunner
    {
        public List<ShellRequest> Requests { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct) { Requests.Add(request); return Task.FromResult(Result<ShellResult>.Ok(result)); }
    }

    private static ToolHost WithGit(Func<string, object?[]?, object?> git) => new(s => s.AddSingleton(PortProxy.Create<IGitService>(git)));

    [Fact]
    public async Task Glob_lists_the_matching_paths_one_per_line()
    {
        using var host = new ToolHost();
        Assert.Equal("a.cs\nb.cs", (await host.Call("glob", ("pattern", "**/*.cs"))).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Grep_renders_path_line_and_trimmed_text()
    {
        using var host = new ToolHost();
        Assert.Equal("a.cs:3: hit", await host.Call("grep", ("pattern", "hit"), ("glob", " "), ("ignore_case", true)));
    }

    [Fact]
    public async Task Type_hierarchy_without_results_says_so()
    {
        using var host = new ToolHost();
        Assert.Equal("No symbols found.", await host.Call("get_type_hierarchy", ("qualified_name", "Ns.Foo")));
    }

    [Fact]
    public async Task Remaining_refactoring_previews_return_their_preview_and_keep_the_diff_for_the_approval_prompt()
    {
        using var host = new ToolHost();
        var cache = host.Services.GetRequiredService<PreviewCache>();
        var signature = await host.Call("preview_change_signature", ("path", null), ("line", null), ("column", null), ("qualified_name", "Ns.Foo.Bar"), ("new_signature", "int Bar(int a = 0)"));
        Assert.StartsWith("Preview id: p2", signature);
        Assert.StartsWith("Preview id: p3", await host.Call("preview_organize_usings", ("path", "Foo.cs")));
        Assert.StartsWith("Preview id: p4", await host.Call("preview_apply_code_fix", ("path", "Foo.cs"), ("diagnostic_id", "CS8019"), ("line", 1)));
        foreach (var id in new[] { "p2", "p3", "p4" }) Assert.Contains("+Baz", cache.Get(id));
    }

    [Fact]
    public async Task A_failed_member_edit_preview_is_an_error_without_a_limits_line_and_stores_nothing()
    {
        using var host = new ToolHost();
        var insert = await host.Call("preview_insert_member", ("path", "Foo.cs"), ("type_name", "Nope"), ("member_source", "void M(){}"));
        Assert.Equal("ERROR [syntax.type_not_found]: x", insert);
        var remove = await host.Call("preview_remove_member", ("path", "Foo.cs"), ("type_name", "Nope"), ("member_name", "M"));
        Assert.Equal("ERROR [syntax.type_not_found]: x", remove);
        Assert.Null(host.Services.GetRequiredService<PreviewCache>().Get("s1"));
    }

    [Fact]
    public async Task Apply_syntax_edit_reports_the_changed_files_on_one_line()
    {
        using var host = new ToolHost();
        Assert.Equal("Applied. Changed files: Foo.cs", await host.Call("apply_syntax_edit", ("preview_id", "s1")));
        Assert.Equal(1, host.Checkpoints.Created);
    }

    [Fact]
    public void Limits_are_appended_only_for_tools_that_document_them()
    {
        var error = Error.Of("refactoring.unsupported", "no");
        Assert.Equal("ERROR [refactoring.unsupported]: no", ToolCatalog.ErrorWithLimits(error, null));
        Assert.Equal("ERROR [refactoring.unsupported]: no", ToolCatalog.ErrorWithLimits(error, ToolNames.PreviewRename));
        Assert.Equal("ERROR [refactoring.unsupported]: no\nLimits of preview_move_type_to_file: " + ToolCatalog.Limits[ToolNames.PreviewMoveTypeToFile],
            ToolCatalog.ErrorWithLimits(error, ToolNames.PreviewMoveTypeToFile));
        Assert.All(ToolCatalog.Limits.Keys, k => Assert.Contains(k, ToolNames.All));
    }

    [Fact]
    public async Task Shell_passes_working_directory_and_a_positive_timeout_and_ignores_a_non_positive_one()
    {
        var shell = new RecordingShell(new ShellResult(0, "ok", false, false, TimeSpan.Zero));
        using var host = new ToolHost(s => s.AddSingleton<IShellRunner>(shell));
        host.Policy.Decide = _ => CommandDecision.Allow;
        await host.Call("run_shell", ("command", "ls"), ("working_directory", "src"), ("timeout_seconds", 45));
        await host.Call("run_shell", ("command", "ls"), ("working_directory", "  "), ("timeout_seconds", 0));
        Assert.Equal(("src", TimeSpan.FromSeconds(45)), (shell.Requests[0].WorkingDirectory, shell.Requests[0].Timeout));
        Assert.Null(shell.Requests[1].WorkingDirectory);
        Assert.Equal(new AssSettings().ShellTimeout, shell.Requests[1].Timeout);
    }

    [Fact]
    public async Task Shell_result_says_when_the_command_was_killed_or_its_output_cut()
    {
        var shell = new RecordingShell(new ShellResult(137, "warn\nwarn\nwarn\nlast", true, true, TimeSpan.Zero));
        using var host = new ToolHost(s => s.AddSingleton<IShellRunner>(shell));
        var text = await host.Call("run_shell", ("command", "dotnet test"));
        Assert.Equal("exit code: 137 (timed out and killed) (results truncated: output was cut at the byte limit; only the beginning was captured)\nwarn (x3)\nlast", text);
    }

    [Fact]
    public async Task A_long_shell_output_keeps_its_head_and_tail_with_a_hint()
    {
        var output = "FIRST\n" + string.Join('\n', Enumerable.Range(1, 5000).Select(i => "line " + i)) + "\nLAST";
        using var host = new ToolHost(s => s.AddSingleton<IShellRunner>(new RecordingShell(new ShellResult(0, output, false, false, TimeSpan.Zero))));
        var text = await host.Call("run_shell", ("command", "dotnet build"));
        Assert.StartsWith("exit code: 0\nFIRST\n", text);
        Assert.EndsWith("\nLAST", text);
        Assert.Contains("omitted from the middle; re-run with a narrower command", text);
        Assert.True(text.Length < ToolOutput.MaxChars + 300);
    }

    [Fact]
    public async Task Git_status_of_a_detached_clean_tree_and_an_empty_diff()
    {
        using var host = WithGit((name, _) => name switch
        {
            "StatusAsync" => Task.FromResult(Result<GitStatus>.Ok(new GitStatus(null, []))),
            "DiffAsync" => Task.FromResult(Result<string>.Ok("  \n")),
            _ => throw new NotSupportedException(name),
        });
        Assert.Equal("Branch: (detached)\nWorking tree clean.", await host.Call("git_status"));
        Assert.Equal("No changes.", await host.Call("git_diff", ("path", "src/A.cs")));
    }

    [Fact]
    public async Task Git_failures_are_error_texts_and_the_diff_path_and_commit_paths_reach_the_port()
    {
        var seen = new List<object?>();
        using var host = WithGit((name, args) =>
        {
            switch (name)
            {
                case "StatusAsync": return Task.FromResult(Result<GitStatus>.Fail("git.no_repo", "not a repository"));
                case "DiffAsync": seen.Add(args![0]); seen.Add(args[1]); return Task.FromResult(Result<string>.Ok("DIFF"));
                case "CommitAsync": seen.Add(string.Join("+", (IReadOnlyList<string>)args![1]!)); return Task.FromResult(Result<string>.Fail("git.nothing_to_commit", "nothing"));
                case "CreateBranchAsync": return Task.FromResult(Result.Fail("git.branch_exists", "exists"));
                default: throw new NotSupportedException(name);
            }
        });
        Assert.Equal("ERROR [git.no_repo]: not a repository", await host.Call("git_status"));
        Assert.Equal("DIFF", await host.Call("git_diff", ("path", "src/A.cs")));
        Assert.Equal("DIFF", await host.Call("git_diff", ("path", " "), ("staged", true)));
        Assert.Equal("ERROR [git.nothing_to_commit]: nothing", await host.Call("git_commit", ("message", "m"), ("paths", new[] { "a.cs", "b.cs" })));
        Assert.Equal("ERROR [git.branch_exists]: exists", await host.Call("git_create_branch", ("name", "feat")));
        Assert.Equal(["src/A.cs", false, null, true, "a.cs+b.cs"], seen);
    }
}

public class GeneratorToolTests
{
    private sealed class RecordingGenerators : ICodeGenerators
    {
        public Error? Fail { get; set; }
        public List<object?[]> Calls { get; } = [];
        private Task<Result<RefactoringPreview>> P(string id, params object?[] args)
        {
            Calls.Add([id, .. args]);
            return Task.FromResult(Fail is null
                ? Result<RefactoringPreview>.Ok(new RefactoringPreview(id, "Generator " + id, [new FileDiff("Foo.cs", "GEN-DIFF-" + id, 2, 0)]))
                : Result<RefactoringPreview>.Fail(Fail));
        }
        public Task<Result<RefactoringPreview>> PreviewImplementInterfaceAsync(SymbolRef type, string interfaceName, bool explicitImplementation, CancellationToken ct) => P("g1", type, interfaceName, explicitImplementation);
        public Task<Result<RefactoringPreview>> PreviewGenerateConstructorAsync(SymbolRef type, IReadOnlyList<string>? members, bool nullChecks, CancellationToken ct) => P("g2", type, members is null ? null : string.Join("+", members), nullChecks);
        public Task<Result<RefactoringPreview>> PreviewAddNullChecksAsync(string path, int? line, string? methodName, string? typeName, CancellationToken ct) => P("g3", path, line, methodName, typeName);
        public Task<Result<RefactoringPreview>> PreviewConvertToPrimaryConstructorAsync(SymbolRef type, CancellationToken ct) => P("g4", type);
    }

    private static (ToolHost Host, RecordingGenerators Port) Make()
    {
        var port = new RecordingGenerators();
        return (new ToolHost(s => s.AddSingleton<ICodeGenerators>(port)), port);
    }

    [Fact]
    public void Generators_are_read_only_previews_applied_with_apply_refactoring()
    {
        using var host = new ToolHost();
        foreach (var name in ToolNames.GeneratorsAll)
        {
            var tool = host.Tools.Single(t => t.Name == name);
            Assert.IsNotType<Microsoft.Extensions.AI.ApprovalRequiredAIFunction>(tool);
            Assert.Contains("apply_refactoring", tool.Description);
            Assert.True(ToolCatalog.Limits.ContainsKey(name), name);
        }
        Assert.Empty(ToolNames.GeneratorsApproval);
    }

    [Fact]
    public async Task Each_generator_tool_maps_its_arguments_and_stores_the_diff_for_approval()
    {
        var (host, port) = Make();
        using var _ = host;
        var position = new SymbolRef("Foo.cs", 3, 14, null);
        var byName = new SymbolRef(null, null, null, "Ns.Foo");

        var g1 = await host.Call("preview_implement_interface", ("path", "Foo.cs"), ("line", 3), ("column", 14), ("interface_name", "IDisposable"), ("explicit_implementation", true));
        var g2 = await host.Call("preview_generate_constructor", ("path", " "), ("line", null), ("column", null), ("qualified_name", "Ns.Foo"), ("members", new[] { "_a", "B" }), ("null_checks", true));
        var g3 = await host.Call("preview_add_null_checks", ("path", "Foo.cs"), ("method_name", "Run"), ("type_name", " "));
        var g4 = await host.Call("preview_convert_to_primary_constructor", ("path", "Foo.cs"), ("line", 3), ("column", 14));

        Assert.Equal(["g1", position, "IDisposable", true], port.Calls[0]);
        Assert.Equal(["g2", byName, "_a+B", true], port.Calls[1]);
        Assert.Equal(["g3", "Foo.cs", null, "Run", null], port.Calls[2]);
        Assert.Equal(["g4", position], port.Calls[3]);

        var cache = host.Services.GetRequiredService<PreviewCache>();
        foreach (var (text, id) in new[] { (g1, "g1"), (g2, "g2"), (g3, "g3"), (g4, "g4") })
        {
            Assert.StartsWith($"Preview id: {id}\nGenerator {id}\nFiles affected: 1", text.ReplaceLineEndings("\n"));
            Assert.Contains("GEN-DIFF-" + id, text);
            Assert.Contains("call apply_refactoring", text);
            Assert.Contains("GEN-DIFF-" + id, cache.Get(id));
        }
    }

    [Fact]
    public async Task Generator_defaults_are_public_members_all_fields_and_no_null_checks()
    {
        var (host, port) = Make();
        using var _ = host;
        await host.Call("preview_implement_interface", ("path", null), ("line", null), ("column", null), ("qualified_name", "Ns.Foo"), ("interface_name", "IDisposable"));
        await host.Call("preview_generate_constructor", ("path", "Foo.cs"), ("line", 3), ("column", 14));
        await host.Call("preview_add_null_checks", ("path", "Foo.cs"), ("line", 12));
        Assert.Equal(false, port.Calls[0][3]);
        Assert.Equal([null, false], port.Calls[1][2..]);
        Assert.Equal(["g3", "Foo.cs", 12, null, null], port.Calls[2]);
    }

    [Theory]
    [InlineData("preview_implement_interface")]
    [InlineData("preview_generate_constructor")]
    [InlineData("preview_add_null_checks")]
    [InlineData("preview_convert_to_primary_constructor")]
    public async Task A_generator_failure_carries_the_limits_of_that_tool_and_stores_no_preview(string tool)
    {
        var (host, port) = Make();
        using var _ = host;
        port.Fail = Error.Of("refactoring.unsupported", "partial type");
        var text = tool == "preview_add_null_checks"
            ? await host.Call(tool, ("path", "Foo.cs"), ("line", 3))
            : tool == "preview_implement_interface"
                ? await host.Call(tool, ("path", "Foo.cs"), ("line", 3), ("column", 14), ("interface_name", "I"))
                : await host.Call(tool, ("path", "Foo.cs"), ("line", 3), ("column", 14));
        Assert.Equal($"ERROR [refactoring.unsupported]: partial type\nLimits of {tool}: {ToolCatalog.Limits[tool]}", text);
        Assert.Single(port.Calls);
        var cache = host.Services.GetRequiredService<PreviewCache>();
        Assert.All(new[] { "g1", "g2", "g3", "g4" }, id => Assert.Null(cache.Get(id)));
    }
}

public class EfToolAdapterTests
{
    private sealed class ScriptedShell(Func<string, (int Exit, string Output)> respond) : IShellRunner
    {
        public List<string> Ran { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct)
        {
            Ran.Add(request.Command);
            var (exit, output) = respond(request.Command);
            return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output, false, false, TimeSpan.Zero)));
        }
    }

    private static ToolHost Make(ScriptedShell shell)
    {
        var host = new ToolHost(s => s.AddSingleton<IShellRunner>(shell));
        host.Policy.Decide = c => c.Contains("migrations add") || c.Contains("database update") || c.Contains("migrations remove") ? CommandDecision.RequireApproval : CommandDecision.Allow;
        return host;
    }

    [Fact]
    public async Task Database_info_passes_project_startup_and_context_and_redacts_the_data_source()
    {
        var shell = new ScriptedShell(_ => (0, "Build succeeded.\nProvider name: Npgsql\nDatabase name: shop\nData source: db.local;Password=hunter2\n"));
        using var host = Make(shell);
        var text = await host.Call("ef_database_info", ("project", "src/Data"), ("startup_project", "src/Web"), ("context", "ShopContext"));
        Assert.Equal("dotnet ef dbcontext info --project src/Data --startup-project src/Web --context ShopContext --no-color", shell.Ran.Single());
        Assert.StartsWith("Provider name: Npgsql\nDatabase name: shop\nData source: db.local;Password=***", text.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("Build succeeded", text);
    }

    [Fact]
    public async Task Database_info_treats_blank_arguments_as_absent_and_reports_a_failed_run()
    {
        var shell = new ScriptedShell(_ => (1, "No DbContext was found in assembly 'Web'."));
        using var host = Make(shell);
        var text = await host.Call("ef_database_info", ("project", " "), ("startup_project", ""), ("context", "  "));
        Assert.Equal("dotnet ef dbcontext info --no-color", shell.Ran.Single());
        Assert.Equal("Reading the DbContext info FAILED (exit code 1).\nNo DbContext was found in assembly 'Web'.", text.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Remove_migration_reports_the_removed_migration_and_a_refusal_of_the_tool()
    {
        var ok = new ScriptedShell(_ => (0, "Removing migration '20240401_AddX'.\nReverting the model snapshot.\nDone."));
        using (var host = Make(ok))
        {
            Assert.Equal("Migration '20240401_AddX' removed.", await host.Call("ef_remove_migration", ("project", "src/Data")));
            Assert.Equal("dotnet ef migrations remove --project src/Data --no-color", ok.Ran.Single());
            Assert.Equal(1, host.Checkpoints.Created);
        }
        var applied = new ScriptedShell(_ => (1, "The migration '20240401_AddX' has already been applied to the database."));
        using (var host = Make(applied))
        {
            var text = await host.Call("ef_remove_migration");
            Assert.StartsWith("Removing the migration FAILED (exit code 1).", text);
            Assert.Contains("already been applied", text);
        }
    }

    [Fact]
    public async Task Script_and_update_report_failures_of_the_tool_itself()
    {
        var shell = new ScriptedShell(c => c.Contains("script") ? (1, "Build failed. Use dotnet build to see the errors.") : c.Contains("dbcontext info") ? (1, "no") : (0, "Done."));
        using var host = Make(shell);
        Assert.StartsWith("Generating the migration script FAILED (exit code 1).\nBuild failed.", (await host.Call("ef_script_migrations", ("from", "Init"))).ReplaceLineEndings("\n"));
        Assert.Equal("dotnet ef migrations script Init --idempotent --no-color", shell.Ran[0]);

        var update = (await host.Call("ef_database_update", ("target", "0"))).ReplaceLineEndings("\n");
        Assert.Equal("DATABASE UPDATE (REVERTING ALL MIGRATIONS)\nTarget migration: 0\nThe database was modified or already up to date (no 'Applying migration' lines reported).", update);
    }

    [Fact]
    public async Task A_read_only_ef_tool_is_refused_when_the_policy_would_need_approval_for_it()
    {
        var shell = new ScriptedShell(_ => (0, ""));
        using var host = new ToolHost(s => s.AddSingleton<IShellRunner>(shell));   // default test policy: everything requires approval
        foreach (var tool in new[] { "ef_list_migrations", "ef_script_migrations", "ef_database_info" })
            Assert.StartsWith("ERROR [command.denied]", await host.Call(tool));
        Assert.Empty(shell.Ran);
    }
}

public class ApprovalPreviewGapTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] items) => items.ToDictionary(i => i.Key, i => i.Value);

    [Fact]
    public void String_arguments_are_read_from_clr_values_and_json_elements()
    {
        var a = Args(("s", "text"), ("null", null), ("json", Json("\"from json\"")), ("jsonNull", Json("null")), ("number", Json("42")), ("flag", Json("true")), ("clr", 7));
        Assert.Equal("text", ToolArgs.Str(a, "s"));
        Assert.Null(ToolArgs.Str(a, "null"));
        Assert.Equal("from json", ToolArgs.Str(a, "json"));
        Assert.Null(ToolArgs.Str(a, "jsonNull"));
        Assert.Equal("42", ToolArgs.Str(a, "number"));
        Assert.Equal("True", ToolArgs.Str(a, "flag"), ignoreCase: true);
        Assert.Equal("7", ToolArgs.Str(a, "clr"));
        Assert.Null(ToolArgs.Str(a, "absent"));
        Assert.Null(ToolArgs.Str(null, "s"));
    }

    [Fact]
    public void Boolean_arguments_are_true_only_for_an_explicit_true()
    {
        var a = Args(("clrTrue", true), ("clrFalse", false), ("jsonTrue", Json("true")), ("jsonFalse", Json("false")), ("text", "TRUE"), ("textNo", "yes"), ("number", 1), ("null", null), ("jsonText", Json("\"true\"")));
        Assert.True(ToolArgs.Bool(a, "clrTrue"));
        Assert.True(ToolArgs.Bool(a, "jsonTrue"));
        Assert.True(ToolArgs.Bool(a, "text"));
        foreach (var key in new[] { "clrFalse", "jsonFalse", "textNo", "number", "null", "jsonText", "absent" }) Assert.False(ToolArgs.Bool(a, key), key);
        Assert.False(ToolArgs.Bool(null, "clrTrue"));
    }

    [Fact]
    public async Task No_preview_is_offered_when_the_call_lacks_what_the_preview_needs()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        Assert.Null(await p.GetDiffAsync("write_file", Args(("path", "a.txt")), default));
        Assert.Null(await p.GetDiffAsync("write_file", Args(("content", "x")), default));
        Assert.Null(await p.GetDiffAsync("write_file", null, default));
        Assert.Null(await p.GetDiffAsync("edit_file", Args(("path", "a.txt"), ("old_text", "a")), default));
        Assert.Null(await p.GetDiffAsync("edit_file", Args(("path", "a.txt"), ("new_text", "b")), default));
        Assert.Null(await p.GetDiffAsync("edit_file", Args(("old_text", "a"), ("new_text", "b")), default));
        foreach (var tool in new[] { "apply_refactoring", "apply_syntax_edit", "apply_project_edit" })
            Assert.Null(await p.GetDiffAsync(tool, Args(("preview_id", null)), default));
        Assert.Null(await p.GetDiffAsync("run_shell", Args(), default));
        Assert.Null(await p.GetDiffAsync("ef_database_update", Args(("target", "0")), default));
    }

    [Fact]
    public async Task A_file_preview_that_cannot_be_computed_shows_the_error_the_tool_would_return()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        Assert.StartsWith("ERROR [validation.invalid]", await p.GetDiffAsync("write_file", Args(("path", " "), ("content", "x")), default));
        Assert.StartsWith("ERROR [validation.invalid]", await p.GetDiffAsync("edit_file", Args(("path", "a.txt"), ("old_text", "same"), ("new_text", "same")), default));
    }

    [Fact]
    public async Task Edit_preview_honours_replace_all_from_a_json_argument()
    {
        var replaceAll = new List<bool>();
        var fs = PortProxy.Create<IFileSystem>((name, args) =>
        {
            if (name != "PreviewEditAsync") throw new NotSupportedException(name);
            replaceAll.Add((bool)args![3]!);
            return Task.FromResult(Result<FileDiff>.Ok(new FileDiff("a.txt", "EDIT-DIFF", 2, 2)));
        });
        using var host = new ToolHost(s => s.AddSingleton(fs));
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        var args = Args(("path", Json("\"a.txt\"")), ("old_text", Json("\"a\"")), ("new_text", Json("\"b\"")), ("replace_all", Json("true")));
        Assert.Equal("EDIT-DIFF", await p.GetDiffAsync("edit_file", args, default));
        args["replace_all"] = Json("false");
        await p.GetDiffAsync("edit_file", args, default);
        args.Remove("replace_all");
        await p.GetDiffAsync("edit_file", args, default);
        Assert.Equal([true, false, false], replaceAll);
    }

    [Fact]
    public async Task Project_edit_and_branch_previews()
    {
        using var host = new ToolHost();
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        await host.Call("preview_edit_project_file", ("path", "a.csproj"), ("operations", new ProjectEditOperation[] { new("set_property", "Nullable", "enable") }));
        Assert.Contains("PROJECT-DIFF", await p.GetDiffAsync("apply_project_edit", Args(("preview_id", "pe-1")), default));
        Assert.Contains("no stored diff", await p.GetDiffAsync("apply_project_edit", Args(("preview_id", "pe-2")), default));
        Assert.Equal("Create branch 'feat/x' and switch to it.", await p.GetDiffAsync("git_create_branch", Args(("name", "feat/x")), default));
    }

    [Fact]
    public async Task Commit_preview_shows_only_what_git_could_answer()
    {
        using var host = new ToolHost(s => s.AddSingleton(PortProxy.Create<IGitService>((name, args) => name switch
        {
            "StatusAsync" => Task.FromResult(Result<GitStatus>.Fail("git.failed", "index locked")),
            "DiffAsync" => Task.FromResult((bool)args![1]! ? Result<string>.Ok(" \n") : Result<string>.Fail("git.failed", "index locked")),
            _ => throw new NotSupportedException(name),
        })));
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        Assert.Equal("Commit message: fix the bug", await p.GetDiffAsync("git_commit", Args(("message", "fix the bug")), default));
    }

    [Fact]
    public async Task Commit_preview_of_a_clean_tree_says_no_changed_files_and_bounds_a_large_diff()
    {
        using var host = new ToolHost(s => s.AddSingleton(PortProxy.Create<IGitService>((name, args) => name switch
        {
            "StatusAsync" => Task.FromResult(Result<GitStatus>.Ok(new GitStatus("main", []))),
            "DiffAsync" => Task.FromResult(Result<string>.Ok((bool)args![1]! ? new string('s', 30_000) : "")),
            _ => throw new NotSupportedException(name),
        })));
        var p = host.Services.GetRequiredService<IApprovalPreviewProvider>();
        var text = await p.GetDiffAsync("git_commit", Args(("message", "m")), default);
        Assert.StartsWith("Commit message: m\n\nNo changed files.\n\nsss", text);
        Assert.Contains("[output truncated: 20000 more characters omitted]", text);
    }

    [Fact]
    public async Task A_preview_that_throws_is_reported_as_unavailable_but_cancellation_is_not_swallowed()
    {
        var broken = new ToolApprovalPreviewProvider(PortProxy.Create<IMediator>((_, _) => throw new InvalidOperationException("workspace not loaded")), new PreviewCache());
        Assert.Equal("(preview unavailable: workspace not loaded)", await broken.GetDiffAsync("write_file", Args(("path", "a.txt"), ("content", "x")), default));
        Assert.Equal("(preview unavailable: workspace not loaded)", await broken.GetDiffAsync("git_commit", Args(("message", "m")), default));
        // previews that need no request still work
        Assert.Equal("ls", await broken.GetDiffAsync("run_shell", Args(("command", "ls")), default));

        var cancelled = new ToolApprovalPreviewProvider(PortProxy.Create<IMediator>((_, _) => throw new OperationCanceledException()), new PreviewCache());
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.GetDiffAsync("edit_file", Args(("path", "a.txt"), ("old_text", "a"), ("new_text", "b")), default));
    }

    private sealed class BuiltInPolicy(CommandDecision decision, bool builtIn) : ICommandPolicy, IBuiltInCommandCheck
    {
        public CommandEvaluation Evaluate(string command) => new(decision, null);
        public bool IsAllowedByBuiltInList(string command) => builtIn;
    }

    [Theory]
    [InlineData(CommandDecision.Allow, true, true)]       // on the built-in read-only list
    [InlineData(CommandDecision.Allow, false, false)]     // allowed only by the user's AllowedCommands: may mutate, so ask
    [InlineData(CommandDecision.RequireApproval, true, false)]
    [InlineData(CommandDecision.Deny, false, true)]       // rejected by the pipeline anyway, no prompt needed
    public void In_plan_mode_only_built_in_allowed_commands_skip_the_prompt(CommandDecision decision, bool builtIn, bool skip)
    {
        var r = new ShellApprovalAutoResolver(new BuiltInPolicy(decision, builtIn));
        Assert.Equal(skip, r.ShouldSkipPromptInPlanMode("run_shell", Args(("command", "git log"))));
        Assert.False(r.ShouldSkipPromptInPlanMode("write_file", Args(("command", "git log"))));
        Assert.False(r.ShouldSkipPromptInPlanMode("run_shell", Args(("command", "  "))));
        Assert.False(r.ShouldSkipPromptInPlanMode("run_shell", null));
        Assert.False(r.ShouldSkipPrompt("run_shell", Args(("command", " "))));
    }

    [Fact]
    public void In_plan_mode_a_policy_without_a_built_in_list_is_trusted_when_it_allows()
    {
        var policy = new FakePolicy { Decide = _ => CommandDecision.Allow };
        Assert.True(new ShellApprovalAutoResolver(policy).ShouldSkipPromptInPlanMode("run_shell", Args(("command", Json("\"ls\"")))));
        policy.Decide = _ => CommandDecision.RequireApproval;
        Assert.False(new ShellApprovalAutoResolver(policy).ShouldSkipPromptInPlanMode("run_shell", Args(("command", "ls"))));
    }
}

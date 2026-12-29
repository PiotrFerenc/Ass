using System.Text.Json;
using Ass.Agent.Tools;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tests;

/// <summary>
/// Every tool is offered to the model, so every tool must answer a bad call with "ERROR [code]: ..." text (never an exception) and
/// without running anything. Arguments are passed as JSON elements, the way a model's tool call arrives.
/// </summary>
public class ToolArgumentValidationTests
{
    /// <summary>Tools that take no argument that could be invalid.</summary>
    private static readonly string[] NothingToValidate = [ToolNames.GitStatus, ToolNames.OpenSpecList];

    public static TheoryData<string, string> InvalidCalls => new()
    {
        // files, shell, git
        { "read_file", """{"path":""}""" },
        { "read_file", """{"path":"a.txt","offset_line":0}""" },
        { "read_file", """{"path":"a.txt","max_lines":-1}""" },
        { "read_files", """{"files":[]}""" },
        { "read_files", """{"files":[null,{"path":" "},{"path":"a.txt","offset_line":0}]}""" },
        { "read_files", $$"""{"files":[{{string.Join(",", Enumerable.Repeat("{\"path\":\"a.txt\"}", 21))}}]}""" },
        { "write_file", """{"path":"  ","content":"x"}""" },
        { "edit_file", """{"path":"a.txt","old_text":"same","new_text":"same"}""" },
        { "edit_file", """{"path":"a.txt","old_text":"","new_text":"x"}""" },
        { "edit_files", """{"edits":[]}""" },
        { "edit_files", """{"edits":[null]}""" },
        { "edit_files", """{"edits":[{"path":"a.txt","old_text":"a","new_text":"b"},{"path":"a.txt","old_text":"same","new_text":"same"}]}""" },
        { "edit_files", """{"edits":[{"path":"a.txt","old_text":"a"}]}""" },
        { "copy_path", """{"source":"","destination":"b"}""" },
        { "copy_path", """{"source":"a","destination":" "}""" },
        { "move_path", """{"source":"a","destination":"b\u0000"}""" },
        { "delete_path", """{"path":" "}""" },
        { "delete_paths", """{"paths":[]}""" },
        { "delete_paths", """{"paths":["a"," "]}""" },
        { "delete_paths", $$"""{"paths":[{{string.Join(",", Enumerable.Range(0, 101).Select(i => $"\"f{i}\""))}}]}""" },
        { "move_paths", """{"items":[]}""" },
        { "move_paths", """{"items":[{"source":"a","destination":"b"},null]}""" },
        { "copy_paths", """{"items":[{"source":"a"}]}""" },
        { "create_directory", """{"path":""}""" },
        { "list_directory", """{"path":"a\u0000"}""" },
        { "preview_move_files", """{"moves":[]}""" },
        { "preview_move_files", """{"moves":[null]}""" },
        { "preview_move_files", """{"moves":[{"path":"","destination":"b.cs"}]}""" },
        { "preview_move_files", """{"moves":[{"path":"a.cs","destination":" "}]}""" },
        { "glob", """{"pattern":""}""" },
        { "grep", """{"pattern":" "}""" },
        { "grep", """{"pattern":"x","max_results":0}""" },
        { "grep", """{"pattern":"x","context_lines":11}""" },
        { "run_shell", """{"command":"   "}""" },
        { "shell_start", """{"command":"   "}""" },
        { "shell_output", """{"id":"p1","wait_seconds":121}""" },
        { "shell_stop", """{"id":" "}""" },
        { "git_diff", """{"path":"a\u0000b"}""" },
        { "git_commit", """{"message":"  "}""" },
        { "git_create_branch", """{"name":"--force"}""" },
        // code intelligence
        { "find_symbols", """{"query":""}""" },
        { "find_symbols", """{"query":" , (int)"}""" },
        { "find_symbols", """{"query":"a,b,c,d,e,f,g,h,i,j,k"}""" },
        { "find_symbols", """{"query":"A","kind":"module"}""" },
        { "find_symbols", """{"query":"A","path":"a\u0000"}""" },
        { "go_to_definition", "{}" },
        { "go_to_definition", """{"path":"a.cs","line":3}""" },
        { "find_references", """{"path":"a.cs","line":0,"column":1}""" },
        { "find_references", """{"qualified_name":"A","within":"a\u0000"}""" },
        { "get_outline", """{"path":""}""" },
        { "get_type_hierarchy", """{"qualified_name":"  "}""" },
        { "get_diagnostics", """{"path":"a\u0000.cs"}""" },
        { "find_implementations", "{}" },
        { "get_call_hierarchy", "{}" },
        { "get_call_hierarchy", """{"qualified_name":"N.A.M","depth":0}""" },
        { "get_symbol_info", """{"line":3,"column":4}""" },
        { "get_type_members", """{"qualified_name":" "}""" },
        // refactorings
        { "preview_rename", """{"renames":[]}""" },
        { "preview_rename", """{"renames":[{"path":"a.cs","line":3,"column":4,"new_name":""}]}""" },
        { "preview_rename", """{"renames":[{"new_name":"X"}]}""" },
        { "preview_extract_method", """{"path":"a.cs","start_line":5,"end_line":2,"method_name":"M"}""" },
        { "preview_extract_method", """{"path":"a.cs","start_line":1,"end_line":2,"method_name":" "}""" },
        { "preview_change_signature", """{"path":null,"line":null,"column":null,"qualified_name":"N.A.M","new_signature":" "}""" },
        { "preview_organize_usings", """{"paths":[]}""" },
        { "preview_organize_usings", """{"paths":["a.cs"," "]}""" },
        { "preview_apply_code_fix", """{"path":"a.cs","diagnostic_id":"","line":1}""" },
        { "preview_apply_code_fix", """{"path":"a.cs","diagnostic_id":"CS0219","line":0}""" },
        { "preview_extract_interface", """{"path":"a.cs","line":3,"column":4,"interface_name":" "}""" },
        { "preview_move_types_to_files", """{"path":"a.cs","type_names":[]}""" },
        { "preview_move_types_to_files", """{"path":"a.cs","type_names":["A","A"]}""" },
        { "preview_rename_file_to_type", """{"path":" "}""" },
        { "preview_generate_test_skeleton", "{}" },
        { "apply_refactoring", """{"preview_ids":[" "]}""" },
        { "apply_refactoring", """{"preview_ids":[]}""" },
        { "apply_refactoring", """{"preview_ids":["a","a"]}""" },
        { "preview_edit_members", """{"edits":[]}""" },
        { "preview_edit_members", """{"edits":[null]}""" },
        { "preview_edit_members", """{"edits":[{"op":"explode","path":"a.cs","member":"M"}]}""" },
        { "preview_edit_members", """{"edits":[{"op":"replace","path":"a.cs","member":"M"}]}""" },
        { "preview_edit_members", """{"edits":[{"op":"insert","path":"a.cs","source":"int x;"}]}""" },
        { "preview_edit_members", """{"edits":[{"op":"remove","path":"a.cs","type":"T"}]}""" },
        { "apply_syntax_edit", """{"preview_id":""}""" },
        { "preview_implement_interface", """{"path":null,"line":null,"column":null,"interface_name":"IDisposable"}""" },
        { "preview_implement_interface", """{"path":"a.cs","line":3,"column":4,"interface_name":""}""" },
        { "preview_generate_constructor", """{"path":null,"line":null,"column":null}""" },
        { "preview_add_null_checks", """{"path":"a.cs"}""" },
        { "preview_add_null_checks", """{"path":"a.cs","line":0}""" },
        { "preview_convert_to_primary_constructor", """{"path":"a.cs","line":null,"column":null}""" },
        // build, tests, format
        { "build_project", """{"project":"../outside"}""" },
        { "build_project", """{"configuration":"Debug;rm"}""" },
        { "run_tests", """{"filters":["Name=A|B"]}""" },
        { "run_tests", """{"filters":["Name=A",""]}""" },
        { "list_tests", """{"project":"/abs/T.csproj"}""" },
        { "run_affected_tests", """{"paths":["src/A.cs"," "]}""" },
        { "preview_format_code", """{"files":[]}""" },
        { "preview_format_code", """{"files":["a.txt"]}""" },
        { "apply_format_code", """{"preview_id":"  "}""" },
        // projects, packages
        { "get_project_info", """{"path":"a\u0000"}""" },
        { "get_dependency_graph", """{"path":"a\u0000"}""" },
        { "preview_edit_project_files", """{"edits":[]}""" },
        { "preview_edit_project_files", """{"edits":[{"paths":[],"operations":[{"op":"remove_package_reference","name":"x"}]}]}""" },
        { "preview_edit_project_files", """{"edits":[{"paths":["a.csproj"],"operations":[]}]}""" },
        { "preview_edit_project_files", """{"edits":[{"paths":["a.csproj"],"operations":[{"op":"explode","name":"x"}]}]}""" },
        { "apply_project_edit", """{"preview_id":""}""" },
        { "nuget_search", """{"query":"a;b"}""" },
        { "nuget_search", """{"query":"json","take":0}""" },
        { "nuget_list_outdated", """{"project":"../x.csproj"}""" },
        { "nuget_add", """{"packages":[]}""" },
        { "nuget_add", """{"packages":[{"project":"README.md","package_id":"Serilog"}]}""" },
        { "nuget_add", """{"packages":[{"project":"a.csproj","package_id":"Seri log"}]}""" },
        { "nuget_add", """{"packages":[{"project":"a.csproj","package_id":"Serilog","version":"4.0.0","prerelease":true}]}""" },
        // knowledge, lessons, openspec, planning
        { "knowledge_search", """{"query":""}""" },
        { "knowledge_read", """{"path":""}""" },
        { "knowledge_list", """{"path":"a\u0000"}""" },
        { "lessons_search", """{"query":" "}""" },
        { "openspec_validate", """{"change_id":"add\u0000x"}""" },
        { "openspec_archive", """{"change_id":""}""" },
        { "plan_verify", "{}" },
        { "plan_verify", """{"files":[" "]}""" },
        { "repo_map", """{"max_chars":10}""" },
        { "search_code", """{"query":" "}""" },
        { "search_code", """{"query":"x","kind":"namespace"}""" },
        { "search_code", """{"query":"x","max_results":0}""" },
        { "delegate", """{"task":" "}""" },
        { "delegate", """{"task":"q","profile":"edit"}""" },
        { "delegate", """{"task":"q","effort":"endless"}""" },
        { "delegate", """{"task":"q","tools":["grep","write_file"]}""" },
        { "delegate_tasks", """{"tasks":[]}""" },
        { "delegate_edits", """{"tasks":[]}""" },
        { "delegate_edits", """{"tasks":[{"task":"q"}]}""" },   // this host has no edit workspaces
        { "delegate_edits", """{"tasks":[{"task":"q","continue_change":"edit-1"},{"task":"r","continue_change":"edit-1"}]}""" },
        { "apply_delegated_edits", """{"change_ids":[]}""" },
        { "apply_delegated_edits", """{"change_ids":[" "]}""" },
        { "delegate_tasks", """{"tasks":[null,{"task":" "},{"task":"q","profile":"edit"}]}""" },
        { "delegate_tasks", $$"""{"tasks":[{{string.Join(",", Enumerable.Repeat("{\"task\":\"q\"}", 9))}}]}""" },
    };

    private static async Task<string> CallJson(ToolHost host, string name, string json)
    {
        var args = new AIFunctionArguments();
        using var doc = JsonDocument.Parse(json);
        foreach (var p in doc.RootElement.EnumerateObject()) args[p.Name] = p.Value.Clone();
        var r = await ((AIFunction)host.Tools.Single(t => t.Name == name)).InvokeAsync(args);
        return r?.ToString() ?? "";
    }

    [Theory]
    [MemberData(nameof(InvalidCalls))]
    public async Task An_invalid_call_is_answered_with_an_error_text_and_runs_nothing(string tool, string json)
    {
        using var host = new ToolHost();
        host.Policy.Decide = _ => Ass.Application.Models.CommandDecision.Allow;
        var text = await CallJson(host, tool, json);
        Assert.Matches(@"^ERROR \[[a-z_]+(\.[a-z_]+)+\]: \S", text);
        Assert.Empty(host.Shell.Ran);
        Assert.Equal(0, host.Checkpoints.Created);
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.Dir.Path));
    }

    [Fact]
    public void Every_tool_with_arguments_has_an_invalid_call_in_the_table()
    {
        var covered = InvalidCalls.Select(r => (string)r[0]).ToHashSet();
        Assert.Empty(ToolNames.All.Except(covered).Except(NothingToValidate));
        Assert.Empty(covered.Except(ToolNames.All));
    }
}

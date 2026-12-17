using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class EfToolTests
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

    private static ToolHost Host(ScriptedShell shell) => new(s => s.AddSingleton<IShellRunner>(shell))
    { };

    private static ToolHost Make(ScriptedShell shell, CommandDecision readOnly = CommandDecision.Allow)
    {
        var host = Host(shell);
        host.Policy.Decide = c => c.Contains("migrations add") || c.Contains("database update") || c.Contains("migrations remove") ? CommandDecision.RequireApproval : readOnly;
        return host;
    }

    [Fact]
    public void Tools_registered_with_expected_approval()
    {
        using var host = new ToolHost();
        foreach (var name in ToolNames.EfAll) Assert.Contains(host.Tools, t => t.Name == name);
        foreach (var name in ToolNames.EfAll)
            Assert.Equal(ToolNames.EfApproval.Contains(name), host.Tools.Single(t => t.Name == name) is ApprovalRequiredAIFunction);
        Assert.Equal(["ef_add_migration", "ef_database_update", "ef_remove_migration"], ToolNames.EfApproval.Order());
        Assert.Contains("MODIFIES THE DATABASE", host.Tools.Single(t => t.Name == "ef_database_update").Description);
    }

    [Fact]
    public async Task List_shows_applied_and_pending()
    {
        var shell = new ScriptedShell(_ => (0, "Build started...\nBuild succeeded.\n20240101000000_Init\n20240201000000_Two (Pending)\n"));
        using var host = Make(shell);
        var text = await host.Call("ef_list_migrations", ("project", "src/Data"));
        Assert.Contains("20240101000000_Init  [applied]", text);
        Assert.Contains("20240201000000_Two  [pending]", text);
        Assert.Equal("dotnet ef migrations list --project src/Data --no-color", shell.Ran.Single());
    }

    [Fact]
    public async Task List_falls_back_to_offline_when_database_unreachable()
    {
        var shell = new ScriptedShell(c => c.Contains("--no-connect") ? (0, "20240101000000_Init\n") : (1, "Unable to connect. Password=hunter2"));
        using var host = Make(shell);
        var text = await host.Call("ef_list_migrations");
        Assert.Contains("[unknown]", text);
        Assert.Contains("unknown (listed from code only)", text);
        Assert.Equal(2, shell.Ran.Count);
    }

    [Fact]
    public async Task Missing_tool_gets_install_hint_and_no_retry()
    {
        var shell = new ScriptedShell(_ => (1, "Could not execute because the specified command or file was not found."));
        using var host = Make(shell);
        var text = await host.Call("ef_list_migrations");
        Assert.Contains("not installed", text);
        Assert.Contains("dotnet tool install --global dotnet-ef", text);
        Assert.Single(shell.Ran);
    }

    [Fact]
    public async Task Script_returns_sql_and_always_idempotent()
    {
        var shell = new ScriptedShell(_ => (0, "Build started...\nBuild succeeded.\nCREATE TABLE [T] (Id int);\n"));
        using var host = Make(shell);
        var text = await host.Call("ef_script_migrations", ("to", "Init"));
        Assert.Contains("CREATE TABLE [T]", text);
        Assert.DoesNotContain("Build started", text);
        Assert.Equal("dotnet ef migrations script 0 Init --idempotent --no-color", shell.Ran.Single());
    }

    [Fact]
    public async Task Add_migration_lists_generated_files_and_rejects_bad_names()
    {
        var shell = new ScriptedShell(_ => (0, "Writing migration to 'src/Data/Migrations/20240401_AddX.cs'.\nWriting model snapshot to 'src/Data/Migrations/Snap.cs'.\nDone."));
        using var host = Make(shell);
        var text = await host.Call("ef_add_migration", ("name", "AddX"));
        Assert.Contains("Migration 'AddX' created", text);
        Assert.Contains("src/Data/Migrations/20240401_AddX.cs", text);
        Assert.StartsWith("dotnet ef migrations add AddX", shell.Ran.Single());

        var bad = await host.Call("ef_add_migration", ("name", "x; rm -rf /"));
        Assert.StartsWith("ERROR [validation.invalid]", bad);
        Assert.Single(shell.Ran);
    }

    [Fact]
    public async Task Denied_by_policy_is_not_run()
    {
        var shell = new ScriptedShell(_ => (0, ""));
        using var host = Host(shell);
        host.Policy.Decide = _ => CommandDecision.Deny;
        var text = await host.Call("ef_database_update");
        Assert.StartsWith("ERROR [command.denied]", text);
        Assert.Empty(shell.Ran);
    }

    [Fact]
    public async Task Database_update_labels_target_and_redacts_secrets()
    {
        var shell = new ScriptedShell(c => c.Contains("dbcontext info")
            ? (0, "Provider name: Npgsql\nDatabase name: shop\nData source: db.local;Password=hunter2")
            : (0, "Applying migration '20240101000000_Init'.\nDone. Password=hunter2"));
        using var host = Make(shell);
        var text = await host.Call("ef_database_update", ("target", "20240101000000_Init"));
        Assert.Contains("DATABASE UPDATE", text);
        Assert.Contains("Database name=shop", text);
        Assert.Contains("Applied 1 migration(s)", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Equal("dotnet ef database update 20240101000000_Init --no-color", shell.Ran.Last());
    }

    [Fact]
    public async Task Failure_output_is_redacted()
    {
        var shell = new ScriptedShell(_ => (1, "Login failed for Server=x;User Id=sa;Password=hunter2;"));
        using var host = Make(shell);
        var text = await host.Call("ef_database_update");
        Assert.Contains("FAILED", text);
        Assert.DoesNotContain("hunter2", text);
    }
}

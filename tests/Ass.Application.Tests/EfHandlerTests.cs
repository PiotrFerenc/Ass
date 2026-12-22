using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Ef;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

/// <summary>The dotnet-ef handlers over a scripted shell: what runs, what is refused, and what each report says when the run fails.</summary>
public class EfHandlerTests
{
    private sealed record Reply(int Exit, string Output, bool TimedOut = false, Error? Fail = null);

    private sealed class Shell(Func<string, Reply> script) : IShellRunner
    {
        public List<ShellRequest> Requests { get; } = [];
        public List<string> Ran => Requests.Select(r => r.Command).ToList();
        public Task<Result<ShellResult>> RunAsync(ShellRequest r, CancellationToken ct)
        {
            Requests.Add(r);
            var reply = script(r.Command);
            return Task.FromResult(reply.Fail is { } e ? Result<ShellResult>.Fail(e)
                : Result<ShellResult>.Ok(new ShellResult(reply.Exit, reply.Output, reply.TimedOut, false, TimeSpan.Zero)));
        }
    }

    private sealed class Policy(Func<string, CommandDecision> decide, string? reason = "by policy") : ICommandPolicy
    {
        public CommandEvaluation Evaluate(string command) => new(decide(command), reason);
    }

    private sealed class Root : IWorkspaceRoot
    {
        public string RootPath => "/ws";
        public Result<string> Resolve(string path) => path.Contains("..") ? Result<string>.Fail("path.outside_root", $"'{path}' is outside the workspace") : Result<string>.Ok(RootPath + "/" + path);
        public string ToRelative(string absolutePath) =>
            absolutePath.StartsWith("/ws/", StringComparison.Ordinal) ? absolutePath["/ws/".Length..] : throw new ArgumentException("outside: " + absolutePath);
    }

    private static readonly ICommandPolicy Allow = new Policy(_ => CommandDecision.Allow);
    /// <summary>Like the real policy: the read-only EF commands are allow-listed, the mutating ones need the user's approval.</summary>
    private static readonly ICommandPolicy ReadOnlyAllowed = new Policy(c =>
        c.Contains("migrations add") || c.Contains("migrations remove") || c.Contains("database update") ? CommandDecision.RequireApproval : CommandDecision.Allow);
    private static readonly ISettingsProvider Settings = new FakeSettings(new AssSettings());
    private static readonly Error ShellDown = Error.Of("shell.failed", "cannot start");

    // ---- shared runner ----

    [Fact]
    public async Task A_project_outside_the_workspace_is_refused_before_anything_runs()
    {
        var shell = new Shell(_ => new Reply(0, ""));
        var project = await new ListMigrationsHandler(new CommandExecutor(shell, Allow, Settings, new Root())).Handle(new ListMigrationsQuery("../other/Data.csproj"), default);
        Assert.Equal("path.outside_root", project.Error!.Code);
        var startup = await new ListMigrationsHandler(new CommandExecutor(shell, Allow, Settings, new Root())).Handle(new ListMigrationsQuery("src/Data", "../Web"), default);
        Assert.Equal("path.outside_root", startup.Error!.Code);
        Assert.Empty(shell.Requests);

        Assert.True((await new ListMigrationsHandler(new CommandExecutor(shell, Allow, Settings, new Root())).Handle(new ListMigrationsQuery("src/Data", "src/Web"), default)).IsSuccess);
        Assert.Equal("dotnet ef migrations list --project src/Data --startup-project src/Web --no-color", shell.Ran.Single());
    }

    [Fact]
    public async Task A_read_only_command_runs_only_when_the_policy_allows_it_outright()
    {
        var shell = new Shell(_ => new Reply(0, ""));
        var approval = new Policy(_ => CommandDecision.RequireApproval);
        Assert.Equal("command.denied", (await new ListMigrationsHandler(new CommandExecutor(shell, approval, Settings)).Handle(new ListMigrationsQuery(), default)).Error!.Code);
        Assert.Equal("command.denied", (await new ScriptMigrationsHandler(new CommandExecutor(shell, approval, Settings)).Handle(new ScriptMigrationsQuery(), default)).Error!.Code);
        var info = await new GetDbContextInfoHandler(new CommandExecutor(shell, approval, Settings)).Handle(new GetDbContextInfoQuery(), default);
        Assert.Equal("command.denied", info.Error!.Code);
        Assert.Equal("by policy", info.Error.Message);
        Assert.Empty(shell.Requests);
    }

    [Fact]
    public async Task An_approved_command_runs_under_require_approval_but_never_when_denied()
    {
        var shell = new Shell(_ => new Reply(0, "Done."));
        Assert.True((await new AddMigrationHandler(new CommandExecutor(shell, ReadOnlyAllowed, Settings)).Handle(new AddMigrationCommand("AddX"), default)).IsSuccess);
        Assert.True((await new RemoveMigrationHandler(new CommandExecutor(shell, ReadOnlyAllowed, Settings)).Handle(new RemoveMigrationCommand(), default)).IsSuccess);
        Assert.Equal(2, shell.Requests.Count);

        var deny = new Policy(_ => CommandDecision.Deny, reason: null);
        var add = await new AddMigrationHandler(new CommandExecutor(shell, deny, Settings)).Handle(new AddMigrationCommand("AddX"), default);
        Assert.Equal("command.denied", add.Error!.Code);
        Assert.Equal("The command is not allowed by policy.", add.Error.Message);
        Assert.Equal("command.denied", (await new RemoveMigrationHandler(new CommandExecutor(shell, deny, Settings)).Handle(new RemoveMigrationCommand(), default)).Error!.Code);
        Assert.Equal("command.denied", (await new UpdateDatabaseHandler(new CommandExecutor(shell, deny, Settings)).Handle(new UpdateDatabaseCommand(), default)).Error!.Code);
        Assert.Equal(2, shell.Requests.Count);
    }

    [Fact]
    public async Task The_configured_shell_timeout_is_used_but_never_more_than_half_an_hour()
    {
        var shell = new Shell(_ => new Reply(0, ""));
        await new GetDbContextInfoHandler(new CommandExecutor(shell, Allow, new FakeSettings(new AssSettings { ShellTimeout = TimeSpan.FromMinutes(7) }))).Handle(new GetDbContextInfoQuery(), default);
        await new GetDbContextInfoHandler(new CommandExecutor(shell, Allow, new FakeSettings(new AssSettings { ShellTimeout = TimeSpan.FromHours(5) }))).Handle(new GetDbContextInfoQuery(), default);
        Assert.Equal(TimeSpan.FromMinutes(7), shell.Requests[0].Timeout);
        Assert.Equal(TimeSpan.FromMinutes(30), shell.Requests[1].Timeout);
        Assert.Null(shell.Requests[0].WorkingDirectory);
    }

    [Fact]
    public async Task A_shell_that_cannot_run_fails_every_handler_with_its_error()
    {
        var shell = new Shell(_ => new Reply(0, "", Fail: ShellDown));
        Assert.Same(ShellDown, (await new ListMigrationsHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new ListMigrationsQuery(), default)).Error);
        Assert.Same(ShellDown, (await new ScriptMigrationsHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new ScriptMigrationsQuery(), default)).Error);
        Assert.Same(ShellDown, (await new GetDbContextInfoHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new GetDbContextInfoQuery(), default)).Error);
        Assert.Same(ShellDown, (await new AddMigrationHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new AddMigrationCommand("AddX"), default)).Error);
        Assert.Same(ShellDown, (await new RemoveMigrationHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new RemoveMigrationCommand(), default)).Error);
        Assert.Same(ShellDown, (await new UpdateDatabaseHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new UpdateDatabaseCommand(), default)).Error);
    }

    // ---- list ----

    [Fact]
    public async Task List_reports_the_first_failure_when_the_offline_listing_fails_too()
    {
        var shell = new Shell(c => c.Contains("--no-connect") ? new Reply(1, "Build failed.") : new Reply(1, "Unable to connect to server"));
        var r = (await new ListMigrationsHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new ListMigrationsQuery(), default)).Value;
        Assert.Equal(2, shell.Requests.Count);
        Assert.False(r.Run.Succeeded);
        Assert.Equal("Unable to connect to server", r.Run.Output);
        Assert.False(r.FellBackToNoConnect);
        Assert.True(r.StateKnown);
        Assert.Empty(r.Migrations);
    }

    [Fact]
    public async Task List_keeps_the_first_failure_when_the_offline_listing_cannot_run()
    {
        var shell = new Shell(c => c.Contains("--no-connect") ? new Reply(0, "", Fail: ShellDown) : new Reply(1, "Unable to connect"));
        var r = await new ListMigrationsHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new ListMigrationsQuery(), default);
        Assert.True(r.IsSuccess);
        Assert.False(r.Value.Run.Succeeded);
        Assert.False(r.Value.FellBackToNoConnect);
    }

    [Fact]
    public async Task List_does_not_retry_offline_after_a_timeout()
    {
        var shell = new Shell(_ => new Reply(0, "20240101000000_Init\n", TimedOut: true));
        var r = (await new ListMigrationsHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new ListMigrationsQuery(), default)).Value;
        Assert.Single(shell.Requests);
        Assert.True(r.Run.TimedOut);
        Assert.False(r.Run.Succeeded);
        Assert.Empty(r.Migrations);   // a killed run's partial output is not presented as the migration list
    }

    // ---- script ----

    [Fact]
    public async Task Script_has_no_sql_when_the_run_failed()
    {
        var shell = new Shell(_ => new Reply(1, "CREATE TABLE [Half] (\nerror: Password=hunter2"));
        var r = (await new ScriptMigrationsHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new ScriptMigrationsQuery("Init", "AddOrders", null, null, "ShopContext"), default)).Value;
        Assert.Equal("dotnet ef migrations script Init AddOrders --idempotent --context ShopContext --no-color", shell.Ran.Single());
        Assert.False(r.Run.Succeeded);
        Assert.Equal(1, r.Run.ExitCode);
        Assert.Equal("", r.Sql);
        Assert.DoesNotContain("hunter2", r.Run.Output);
    }

    [Fact]
    public async Task Script_from_a_migration_to_the_latest_keeps_the_start_and_adds_no_end()
    {
        var shell = new Shell(_ => new Reply(0, "Build started...\nALTER TABLE [T] ADD [X] int;\n"));
        var r = (await new ScriptMigrationsHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new ScriptMigrationsQuery(" Init "), default)).Value;
        Assert.Equal("dotnet ef migrations script Init --idempotent --no-color", shell.Ran.Single());
        Assert.Equal("ALTER TABLE [T] ADD [X] int;", r.Sql);
    }

    // ---- dbcontext info ----

    [Fact]
    public async Task Db_info_returns_the_redacted_key_value_lines()
    {
        var shell = new Shell(_ => new Reply(0, "Build succeeded.\nProvider name: Npgsql.EntityFrameworkCore.PostgreSQL\nDatabase name: shop\nData source: tcp://db.local:5432;Password=hunter2\nOptions: None\n"));
        var r = (await new GetDbContextInfoHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new GetDbContextInfoQuery("src/Data", "src/Web", "ShopContext"), default)).Value;
        Assert.Equal("dotnet ef dbcontext info --project src/Data --startup-project src/Web --context ShopContext --no-color", shell.Ran.Single());
        Assert.True(r.Run.Succeeded);
        Assert.Equal(["Provider name", "Database name", "Data source", "Options"], r.Info.Select(i => i.Key));
        Assert.Equal("shop", r.Info[1].Value);
        Assert.DoesNotContain("hunter2", r.Info[2].Value);
    }

    [Fact]
    public async Task Db_info_is_empty_when_the_run_failed_or_the_tool_is_missing()
    {
        var failed = (await new GetDbContextInfoHandler(new CommandExecutor(new Shell(_ => new Reply(1, "Provider name: Stale\nNo DbContext was found")), Allow, Settings)).Handle(new GetDbContextInfoQuery(), default)).Value;
        Assert.Empty(failed.Info);
        Assert.False(failed.Run.ToolMissing);

        var missing = (await new GetDbContextInfoHandler(new CommandExecutor(new Shell(_ => new Reply(1, "Could not execute because the specified command or file was not found.")), Allow, Settings)).Handle(new GetDbContextInfoQuery(), default)).Value;
        Assert.True(missing.Run.ToolMissing);
        Assert.Empty(missing.Info);
    }

    // ---- add ----

    [Fact]
    public async Task Add_reports_written_files_relative_to_the_workspace()
    {
        const string output = "Writing migration to '/ws/src/Data/Migrations/20240401_AddX.cs'.\nWriting model snapshot to 'src/Data/Migrations/Snap.cs'.\nWriting migration metadata to '/elsewhere/AddX.Designer.cs'.\nDone.";
        var shell = new Shell(_ => new Reply(0, output));
        var r = (await new AddMigrationHandler(new CommandExecutor(shell, Allow, Settings, new Root()), new Root()).Handle(new AddMigrationCommand(" AddX ", "src/Data"), default)).Value;
        Assert.Equal("dotnet ef migrations add AddX --project src/Data --verbose --no-color", shell.Ran.Single());
        Assert.Equal("AddX", r.Name);
        // absolute path under the workspace -> relative; already relative -> kept; one the workspace cannot place -> kept as printed
        Assert.Equal(["src/Data/Migrations/20240401_AddX.cs", "src/Data/Migrations/Snap.cs", "/elsewhere/AddX.Designer.cs"], r.Files);
    }

    [Fact]
    public async Task Add_without_a_workspace_keeps_the_paths_as_printed()
    {
        var shell = new Shell(_ => new Reply(0, "Writing migration to '/ws/src/M/1_A.cs'.\nDone."));
        var r = (await new AddMigrationHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new AddMigrationCommand("A"), default)).Value;
        Assert.Equal(["/ws/src/M/1_A.cs"], r.Files);
    }

    [Fact]
    public async Task Add_lists_no_files_when_the_run_failed()
    {
        var shell = new Shell(_ => new Reply(1, "Writing migration to '/ws/src/M/1_A.cs'.\nBuild failed."));
        var r = (await new AddMigrationHandler(new CommandExecutor(shell, Allow, Settings, new Root()), new Root()).Handle(new AddMigrationCommand("A"), default)).Value;
        Assert.False(r.Run.Succeeded);
        Assert.Empty(r.Files);
        Assert.Equal("A", r.Name);
    }

    // ---- remove ----

    [Fact]
    public async Task Remove_names_the_removed_migration_and_never_forces()
    {
        var shell = new Shell(_ => new Reply(0, "Removing migration '20240401_AddX'.\nReverting the model snapshot.\nDone."));
        var r = (await new RemoveMigrationHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new RemoveMigrationCommand("src/Data", null, "ShopContext"), default)).Value;
        Assert.Equal("dotnet ef migrations remove --project src/Data --context ShopContext --no-color", shell.Ran.Single());
        Assert.DoesNotContain("--force", shell.Ran.Single());
        Assert.True(r.Run.Succeeded);
        Assert.Equal("20240401_AddX", r.RemovedMigration);
    }

    [Fact]
    public async Task Remove_of_an_applied_migration_is_a_failed_run_without_a_removed_name()
    {
        var shell = new Shell(_ => new Reply(1, "The migration '20240401_AddX' has already been applied to the database. Revert it and try again."));
        var r = (await new RemoveMigrationHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new RemoveMigrationCommand(), default)).Value;
        Assert.False(r.Run.Succeeded);
        Assert.Null(r.RemovedMigration);
        Assert.Contains("already been applied", r.Run.Output);
    }

    // ---- update ----

    [Fact]
    public async Task Update_names_the_database_first_and_then_applies()
    {
        var shell = new Shell(c => c.Contains("dbcontext info")
            ? new Reply(0, "Provider name: Npgsql\nDatabase name: shop\n")
            : new Reply(0, "Applying migration '1_Init'.\nApplying migration '2_Two'.\nDone."));
        var r = (await new UpdateDatabaseHandler(new CommandExecutor(shell, ReadOnlyAllowed, Settings)).Handle(new UpdateDatabaseCommand(" 2_Two ", "src/Data"), default)).Value;
        Assert.Equal(["dotnet ef dbcontext info --project src/Data --no-color", "dotnet ef database update 2_Two --project src/Data --no-color"], shell.Ran);
        Assert.Equal("2_Two", r.Target);
        Assert.Equal(["Provider name", "Database name"], r.Database.Select(d => d.Key));
        Assert.Equal(["1_Init", "2_Two"], r.Applied);
    }

    [Fact]
    public async Task Update_still_runs_when_the_database_cannot_be_identified()
    {
        // info fails (exit code), then is refused by the policy, then cannot run at all: the update itself is never skipped for that
        foreach (var (policy, info) in new (ICommandPolicy, Reply)[]
        {
            (ReadOnlyAllowed, new Reply(1, "Provider name: Stale")),
            (new Policy(_ => CommandDecision.RequireApproval), new Reply(0, "Provider name: NeverAsked")),
            (ReadOnlyAllowed, new Reply(0, "", Fail: ShellDown)),
        })
        {
            var shell = new Shell(c => c.Contains("dbcontext info") ? info : new Reply(0, "Done."));
            var r = (await new UpdateDatabaseHandler(new CommandExecutor(shell, policy, Settings)).Handle(new UpdateDatabaseCommand(), default)).Value;
            Assert.Equal("dotnet ef database update --no-color", shell.Ran[^1]);
            Assert.Empty(r.Database);
            Assert.Equal("(latest migration)", r.Target);
            Assert.Empty(r.Applied);
            Assert.True(r.Run.Succeeded);
        }
    }

    [Fact]
    public async Task Update_failure_is_reported_with_the_migrations_applied_before_it()
    {
        var shell = new Shell(c => c.Contains("dbcontext info") ? new Reply(0, "Database name: shop")
            : new Reply(1, "Applying migration '1_Init'.\nApplying migration '2_Two'.\nFailed executing DbCommand; Password=hunter2"));
        var r = (await new UpdateDatabaseHandler(new CommandExecutor(shell, Allow, Settings)).Handle(new UpdateDatabaseCommand("0"), default)).Value;
        Assert.False(r.Run.Succeeded);
        Assert.Equal("0", r.Target);
        Assert.Equal(["1_Init", "2_Two"], r.Applied);
        Assert.DoesNotContain("hunter2", r.Run.Output);
    }

    // ---- validation through the pipeline ----

    [Fact]
    public async Task Invalid_arguments_are_rejected_for_every_request_before_the_shell()
    {
        var h = new TestHost();
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new ListMigrationsQuery("../x"))).Error!.Code);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new ScriptMigrationsQuery("a b"))).Error!.Code);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new ScriptMigrationsQuery(null, "--output"))).Error!.Code);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new GetDbContextInfoQuery(null, null, "Ctx; ls"))).Error!.Code);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new AddMigrationCommand("Ok", "/abs"))).Error!.Code);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new RemoveMigrationCommand(null, "../startup"))).Error!.Code);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new UpdateDatabaseCommand("--connection x"))).Error!.Code);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new UpdateDatabaseCommand("0", null, null, "1Ctx"))).Error!.Code);
        Assert.Equal(0, h.Shell.Runs);
        Assert.Equal(0, h.Checkpoints.Created);
    }

    [Fact]
    public void Validation_messages_name_the_offending_argument()
    {
        Assert.Contains("'startup_project'", new RemoveMigrationCommand(null, "../x").Validate()!.Message);
        Assert.Contains("'project'", new RemoveMigrationCommand("../x").Validate()!.Message);
        Assert.Contains("'context'", new GetDbContextInfoQuery(null, null, "a b").Validate()!.Message);
        Assert.Contains("'From'", new ScriptMigrationsQuery("a b").Validate()!.Message);
        Assert.Contains("'Target'", new UpdateDatabaseCommand("a b").Validate()!.Message);
        Assert.Null(new UpdateDatabaseCommand("0", "src/Data", "src/Web", "App.ShopContext").Validate());
        Assert.Null(new GetDbContextInfoQuery().Validate());
        Assert.Null(new RemoveMigrationCommand().Validate());
    }

    [Fact]
    public void Command_lines_of_the_remaining_subcommands()
    {
        Assert.Equal("dotnet ef migrations remove --no-color", EfCommands.Remove(null, " ", null));
        Assert.Equal("dotnet ef dbcontext info --startup-project src/W --no-color", EfCommands.DbInfo(null, " src/W ", null));
        Assert.Equal("dotnet ef database update --context C --no-color", EfCommands.Update(" ", null, null, "C"));
        Assert.Equal("dotnet ef migrations script A B --idempotent --no-color", EfCommands.Script("A", "B", null, null, null));
        Assert.Equal("dotnet ef migrations list --no-color", EfCommands.List(null, null, null, false));
    }
}

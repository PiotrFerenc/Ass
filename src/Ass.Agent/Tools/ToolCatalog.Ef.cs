using System.ComponentModel;
using Ass.Application.Features.Ef;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private const string EfProj = "Project containing the DbContext/migrations (.csproj or directory, relative to the workspace root). Default: the current directory's project.";
    private const string EfStartup = "Startup project (.csproj or directory) used to configure the DbContext. Default: same as project.";
    private const string EfCtx = "DbContext class name, only needed when there are several.";

    private IEnumerable<AIFunction> EfTools() =>
    [
        Fn(ToolNames.EfListMigrations, "Lists EF Core migrations ('dotnet ef migrations list', read-only, no approval) with applied/pending state when the database is reachable (otherwise only the migrations in code). Reports when the dotnet-ef tool is not installed, with an install hint (never installed automatically).", EfListMigrations),
        Fn(ToolNames.EfScriptMigrations, "Generates the idempotent SQL script of EF Core migrations ('dotnet ef migrations script [from] [to] --idempotent', read-only, no approval) and returns the SQL (bounded) so it can be reviewed BEFORE ef_database_update. from/to are migration names or 0 (empty database).", EfScriptMigrations),
        Fn(ToolNames.EfDatabaseInfo, "Shows which database an EF Core DbContext targets (provider, database name, data source; credentials redacted) via 'dotnet ef dbcontext info'. Read-only, no approval. Use it before ef_database_update.", EfDatabaseInfo),
        Fn(ToolNames.EfAddMigration, "Creates a new EF Core migration ('dotnet ef migrations add <name>'): writes migration and snapshot files into the workspace and returns the generated files. Requires user approval. name must be a C# identifier (letters, digits, '_').", EfAddMigration),
        Fn(ToolNames.EfRemoveMigration, "Removes the LAST EF Core migration's files ('dotnet ef migrations remove', never --force: fails if it is already applied to the database). Requires user approval.", EfRemoveMigration),
        Fn(ToolNames.EfDatabaseUpdate, "MODIFIES THE DATABASE: applies EF Core migrations ('dotnet ef database update [target]'), up to target (a migration name; 0 reverts ALL migrations and can destroy data). Requires user approval. Review ef_script_migrations and ef_database_info first. Never drops the database.", EfDatabaseUpdate),
    ];

    private async Task<string> EfListMigrations([Description(EfProj)] string? project = null, [Description(EfStartup)] string? startup_project = null,
        [Description(EfCtx)] string? context = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ListMigrationsQuery(Blank(project), Blank(startup_project), Blank(context)), ct), EfToolOutput.List);

    private async Task<string> EfScriptMigrations([Description("Start migration (name or 0). Default: 0 (everything).")] string? from = null,
        [Description("End migration (name). Default: the latest.")] string? to = null, [Description(EfProj)] string? project = null,
        [Description(EfStartup)] string? startup_project = null, [Description(EfCtx)] string? context = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ScriptMigrationsQuery(Blank(from), Blank(to), Blank(project), Blank(startup_project), Blank(context)), ct), EfToolOutput.Script);

    private async Task<string> EfDatabaseInfo([Description(EfProj)] string? project = null, [Description(EfStartup)] string? startup_project = null,
        [Description(EfCtx)] string? context = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetDbContextInfoQuery(Blank(project), Blank(startup_project), Blank(context)), ct), EfToolOutput.Info);

    private async Task<string> EfAddMigration([Description("Migration name: a C# identifier, e.g. AddOrderTotal.")] string name,
        [Description(EfProj)] string? project = null, [Description(EfStartup)] string? startup_project = null,
        [Description(EfCtx)] string? context = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new AddMigrationCommand(name, Blank(project), Blank(startup_project), Blank(context)), ct), EfToolOutput.Add);

    private async Task<string> EfRemoveMigration([Description(EfProj)] string? project = null, [Description(EfStartup)] string? startup_project = null,
        [Description(EfCtx)] string? context = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new RemoveMigrationCommand(Blank(project), Blank(startup_project), Blank(context)), ct), EfToolOutput.Remove);

    private async Task<string> EfDatabaseUpdate([Description("Target migration name, or 0 to revert all. Default: the latest migration.")] string? target = null,
        [Description(EfProj)] string? project = null, [Description(EfStartup)] string? startup_project = null,
        [Description(EfCtx)] string? context = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new UpdateDatabaseCommand(Blank(target), Blank(project), Blank(startup_project), Blank(context)), ct), EfToolOutput.Update);
}

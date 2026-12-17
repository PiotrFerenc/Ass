namespace Ass.Agent.Tools;

public static partial class ToolNames
{
    public const string EfListMigrations = "ef_list_migrations", EfAddMigration = "ef_add_migration", EfScriptMigrations = "ef_script_migrations",
        EfDatabaseInfo = "ef_database_info", EfDatabaseUpdate = "ef_database_update", EfRemoveMigration = "ef_remove_migration";

    public static IReadOnlyList<string> EfAll =>
        [EfListMigrations, EfAddMigration, EfScriptMigrations, EfDatabaseInfo, EfDatabaseUpdate, EfRemoveMigration];

    // Expression-bodied on purpose: static initialisers of partial files run in an unspecified order relative to ToolNames.All.
    /// <summary>EF tools that change files or the database and always need user approval.</summary>
    public static IReadOnlyList<string> EfApproval => [EfAddMigration, EfDatabaseUpdate, EfRemoveMigration];
}

using System.Text;
using Ass.Application.Features.Ef;

namespace Ass.Agent.Tools;

/// <summary>Renders EF reports as compact model-friendly text (redacted, bounded).</summary>
internal static class EfToolOutput
{
    private const int TailChars = 2500;

    public static string List(EfMigrationList r)
    {
        var sb = new StringBuilder();
        if (Failure(sb, r.Run, "Listing migrations")) return Done(sb);
        if (r.Migrations.Count == 0) sb.AppendLine("No migrations found.");
        else
        {
            sb.AppendLine($"{r.Migrations.Count} migration(s):");
            foreach (var m in r.Migrations) sb.AppendLine($"{m.Id}  [{(m.Applied is null ? "unknown" : m.Applied.Value ? "applied" : "pending")}]");
        }
        if (r.FellBackToNoConnect) sb.AppendLine("Note: the database could not be reached, so applied/pending state is unknown (listed from code only).");
        return Done(sb);
    }

    public static string Script(EfScriptReport r)
    {
        var sb = new StringBuilder();
        if (Failure(sb, r.Run, "Generating the migration script")) return Done(sb);
        if (string.IsNullOrWhiteSpace(r.Sql)) sb.AppendLine("The script is empty (no migrations in the selected range).");
        else { sb.AppendLine("Idempotent SQL script (review before ef_database_update):"); sb.AppendLine(r.Sql); }
        return Done(sb);
    }

    public static string Info(EfDbInfoReport r)
    {
        var sb = new StringBuilder();
        if (Failure(sb, r.Run, "Reading the DbContext info")) return Done(sb);
        if (r.Info.Count == 0) sb.AppendLine("No database info reported.");
        foreach (var kv in r.Info) sb.AppendLine($"{kv.Key}: {kv.Value}");
        return Done(sb);
    }

    public static string Add(EfAddReport r)
    {
        var sb = new StringBuilder();
        if (Failure(sb, r.Run, "Adding the migration")) return Done(sb);
        sb.AppendLine($"Migration '{r.Name}' created.");
        if (r.Files.Count > 0) { sb.AppendLine("Generated/updated files:"); foreach (var f in r.Files) sb.AppendLine("  " + f); }
        else sb.AppendLine("(the file list was not reported; check git_status)");
        sb.AppendLine("Review the generated code, then use ef_script_migrations before ef_database_update.");
        return Done(sb);
    }

    public static string Remove(EfRemoveReport r)
    {
        var sb = new StringBuilder();
        if (Failure(sb, r.Run, "Removing the migration")) return Done(sb);
        sb.AppendLine(r.RemovedMigration is null ? "Last migration removed." : $"Migration '{r.RemovedMigration}' removed.");
        return Done(sb);
    }

    public static string Update(EfUpdateReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DATABASE UPDATE" + (r.Target == "0" ? " (REVERTING ALL MIGRATIONS)" : ""));
        sb.AppendLine("Target migration: " + r.Target);
        if (r.Database.Count > 0) sb.AppendLine("Target database: " + string.Join(", ", r.Database.Select(kv => $"{kv.Key}={kv.Value}")));
        if (Failure(sb, r.Run, "Updating the database")) return Done(sb);
        if (r.Applied.Count > 0) { sb.AppendLine($"Applied {r.Applied.Count} migration(s):"); foreach (var a in r.Applied) sb.AppendLine("  " + a); }
        else sb.AppendLine("The database was modified or already up to date (no 'Applying migration' lines reported).");
        return Done(sb);
    }

    /// <summary>Appends a diagnosis and returns true when the run failed.</summary>
    private static bool Failure(StringBuilder sb, EfRun run, string what)
    {
        if (run.Succeeded) return false;
        if (run.TimedOut) sb.AppendLine($"{what} timed out and was killed.");
        else if (run.ToolMissing) sb.AppendLine($"The dotnet-ef tool is not installed. {EfOutputParser.InstallHint}");
        else
        {
            sb.AppendLine($"{what} FAILED (exit code {run.ExitCode}).");
            var t = run.Output.Trim();
            if (t.Length > 0) sb.AppendLine(t.Length <= TailChars ? t : "..." + t[^TailChars..]);
        }
        return true;
    }

    private static string Done(StringBuilder sb) => ToolOutput.Bound(EfOutputParser.Redact(sb.ToString().TrimEnd()));
}

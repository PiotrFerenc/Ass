using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Ef;

/// <summary>Outcome of one <c>dotnet ef</c> invocation. Output is redacted; ToolMissing = dotnet-ef is not installed.</summary>
public sealed record EfRun(bool Succeeded, int ExitCode, bool TimedOut, bool ToolMissing, string Output);

public sealed record EfMigrationList(EfRun Run, IReadOnlyList<EfMigrationEntry> Migrations, bool StateKnown, bool FellBackToNoConnect);
public sealed record EfAddReport(EfRun Run, string Name, IReadOnlyList<string> Files);
public sealed record EfScriptReport(EfRun Run, string Sql);
public sealed record EfUpdateReport(EfRun Run, string Target, IReadOnlyList<KeyValuePair<string, string>> Database, IReadOnlyList<string> Applied);
public sealed record EfRemoveReport(EfRun Run, string? RemovedMigration);
public sealed record EfDbInfoReport(EfRun Run, IReadOnlyList<KeyValuePair<string, string>> Info);

/// <summary>Read-only: <c>dotnet ef migrations list</c> (applied/pending when the database is reachable).</summary>
public sealed record ListMigrationsQuery(string? Project = null, string? StartupProject = null, string? Context = null)
    : IRequest<Result<EfMigrationList>>, IValidatableRequest
{
    public Error? Validate() => EfCommands.ValidateCommon(Project, StartupProject, Context);
}

/// <summary>Read-only: <c>dotnet ef migrations script [from] [to] --idempotent</c> (SQL goes to the result, never to a file).</summary>
public sealed record ScriptMigrationsQuery(string? From = null, string? To = null, string? Project = null, string? StartupProject = null, string? Context = null)
    : IRequest<Result<EfScriptReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(EfCommands.ValidateCommon(Project, StartupProject, Context),
        EfCommands.ValidateMigrationRef(From, nameof(From)), EfCommands.ValidateMigrationRef(To, nameof(To)));
}

/// <summary>Read-only: <c>dotnet ef dbcontext info</c> - provider, database name and data source (secrets redacted).</summary>
public sealed record GetDbContextInfoQuery(string? Project = null, string? StartupProject = null, string? Context = null)
    : IRequest<Result<EfDbInfoReport>>, IValidatableRequest
{
    public Error? Validate() => EfCommands.ValidateCommon(Project, StartupProject, Context);
}

/// <summary>Creates migration files (<c>dotnet ef migrations add</c>). Requires approval in the agent layer.</summary>
public sealed record AddMigrationCommand(string Name, string? Project = null, string? StartupProject = null, string? Context = null)
    : IRequest<Result<EfAddReport>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(EfCommands.ValidateMigrationName(Name), EfCommands.ValidateCommon(Project, StartupProject, Context));
}

/// <summary>Deletes the last migration's files (<c>dotnet ef migrations remove</c>, never --force). Requires approval.</summary>
public sealed record RemoveMigrationCommand(string? Project = null, string? StartupProject = null, string? Context = null)
    : IRequest<Result<EfRemoveReport>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => EfCommands.ValidateCommon(Project, StartupProject, Context);
}

/// <summary>MODIFIES THE DATABASE (<c>dotnet ef database update [target]</c>). Requires approval; target "0" reverts every migration.</summary>
public sealed record UpdateDatabaseCommand(string? Target = null, string? Project = null, string? StartupProject = null, string? Context = null)
    : IRequest<Result<EfUpdateReport>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(EfCommands.ValidateMigrationRef(Target, nameof(Target)), EfCommands.ValidateCommon(Project, StartupProject, Context));
}

/// <summary>Command line construction and argument validation. Only fixed subcommands are produced; values are restricted to safe characters.</summary>
public static class EfCommands
{
    private static readonly Regex NameChars = new(@"^[A-Za-z_][A-Za-z0-9_]{0,99}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RefChars = new(@"^(?:0|[A-Za-z0-9_]{1,150})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ContextChars = new(@"^[A-Za-z_][A-Za-z0-9_.]{0,150}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static Error? ValidateCommon(string? project, string? startup, string? context) => Guard.First(
        BuildCommands.ValidateProject(project) is { } p ? Error.Of(Guard.InvalidCode, p.Message.Replace("'project'", "'project'")) : null,
        BuildCommands.ValidateProject(startup) is { } s ? Error.Of(Guard.InvalidCode, s.Message.Replace("'project'", "'startup_project'")) : null,
        string.IsNullOrWhiteSpace(context) || ContextChars.IsMatch(context.Trim()) ? null
            : Error.Of(Guard.InvalidCode, "'context' must be a DbContext class name (letters, digits, '_' and '.')."));

    public static Error? ValidateMigrationName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && NameChars.IsMatch(name.Trim()) ? null
            : Error.Of(Guard.InvalidCode, "'name' must be a C# identifier: start with a letter or '_', then letters, digits or '_' (max 100 characters), e.g. AddOrderTotal.");

    /// <summary>A migration id/name or "0" (the initial empty state). Optional.</summary>
    public static Error? ValidateMigrationRef(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) || RefChars.IsMatch(value.Trim()) ? null
            : Error.Of(Guard.InvalidCode, $"'{name}' must be a migration name/id (letters, digits, '_') or 0.");

    private static string Opts(string? project, string? startup, string? context)
    {
        var s = "";
        if (!string.IsNullOrWhiteSpace(project)) s += " --project " + project.Trim();
        if (!string.IsNullOrWhiteSpace(startup)) s += " --startup-project " + startup.Trim();
        if (!string.IsNullOrWhiteSpace(context)) s += " --context " + context.Trim();
        return s;
    }

    public static string List(string? project, string? startup, string? context, bool noConnect) =>
        "dotnet ef migrations list" + Opts(project, startup, context) + (noConnect ? " --no-connect" : "") + " --no-color";

    public static string Script(string? from, string? to, string? project, string? startup, string? context)
    {
        var f = string.IsNullOrWhiteSpace(from) ? null : from.Trim();
        var t = string.IsNullOrWhiteSpace(to) ? null : to.Trim();
        if (t is not null && f is null) f = "0";
        return "dotnet ef migrations script" + (f is null ? "" : " " + f) + (t is null ? "" : " " + t) + " --idempotent" + Opts(project, startup, context) + " --no-color";
    }

    public static string DbInfo(string? project, string? startup, string? context) =>
        "dotnet ef dbcontext info" + Opts(project, startup, context) + " --no-color";

    public static string Add(string name, string? project, string? startup, string? context) =>
        "dotnet ef migrations add " + name.Trim() + Opts(project, startup, context) + " --verbose --no-color";

    public static string Remove(string? project, string? startup, string? context) =>
        "dotnet ef migrations remove" + Opts(project, startup, context) + " --no-color";

    public static string Update(string? target, string? project, string? startup, string? context) =>
        "dotnet ef database update" + (string.IsNullOrWhiteSpace(target) ? "" : " " + target.Trim()) + Opts(project, startup, context) + " --no-color";
}

internal static class EfRunner
{
    private const int MaxOutputBytes = 1024 * 1024;
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(30);

    /// <param name="requireAllow">Read-only commands must be auto-allowed by the policy; approved (mutating) commands only must not be denied.</param>
    public static async Task<Result<EfRun>> Run(string command, string? project, string? startup, bool requireAllow, IShellRunner runner,
        ICommandPolicy policy, ISettingsProvider settingsProvider, IWorkspaceRoot? workspace, CancellationToken ct)
    {
        if (workspace is not null)
            foreach (var p in new[] { project, startup })
                if (!string.IsNullOrWhiteSpace(p) && workspace.Resolve(p.Trim()) is { IsFailure: true } bad) return Result<EfRun>.Fail(bad.Error!);

        var evaluation = policy.Evaluate(command);
        if (evaluation.Decision == CommandDecision.Deny || (requireAllow && evaluation.Decision != CommandDecision.Allow))
            return Result<EfRun>.Fail("command.denied", evaluation.Reason ?? "The command is not allowed by policy.");

        var settings = await settingsProvider.LoadAsync(ct);
        var timeout = settings.ShellTimeout > MaxTimeout ? MaxTimeout : settings.ShellTimeout;
        var r = await runner.RunAsync(new ShellRequest(command, null, timeout, MaxOutputBytes), ct);
        if (r.IsFailure) return Result<EfRun>.Fail(r.Error!);
        var s = r.Value;
        var ok = s.ExitCode == 0 && !s.TimedOut;
        // Only a failed run can mean "tool not installed"; a successful one is not scanned for those phrases.
        return Result<EfRun>.Ok(new EfRun(ok, s.ExitCode, s.TimedOut, !ok && EfOutputParser.IsToolMissing(s.Output), EfOutputParser.Redact(s.Output)));
    }
}

internal sealed class ListMigrationsHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<ListMigrationsQuery, Result<EfMigrationList>>
{
    public async ValueTask<Result<EfMigrationList>> Handle(ListMigrationsQuery r, CancellationToken ct)
    {
        var run = await EfRunner.Run(EfCommands.List(r.Project, r.StartupProject, r.Context, false), r.Project, r.StartupProject, true, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<EfMigrationList>.Fail(run.Error!);
        var fellBack = false;
        var known = true;
        // Typically a connection failure: the pending/applied state cannot be determined, but the migrations in code can still be listed.
        if (!run.Value.Succeeded && !run.Value.ToolMissing && !run.Value.TimedOut)
        {
            var offline = await EfRunner.Run(EfCommands.List(r.Project, r.StartupProject, r.Context, true), r.Project, r.StartupProject, true, runner, policy, settings, workspace, ct);
            if (offline.IsSuccess && offline.Value.Succeeded) { run = offline; fellBack = true; known = false; }
        }
        var items = run.Value.Succeeded ? EfOutputParser.ParseMigrations(run.Value.Output, known) : [];
        return Result<EfMigrationList>.Ok(new EfMigrationList(run.Value, items, known, fellBack));
    }
}

internal sealed class ScriptMigrationsHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<ScriptMigrationsQuery, Result<EfScriptReport>>
{
    public async ValueTask<Result<EfScriptReport>> Handle(ScriptMigrationsQuery r, CancellationToken ct)
    {
        var run = await EfRunner.Run(EfCommands.Script(r.From, r.To, r.Project, r.StartupProject, r.Context), r.Project, r.StartupProject, true, runner, policy, settings, workspace, ct);
        return run.IsFailure ? Result<EfScriptReport>.Fail(run.Error!)
            : Result<EfScriptReport>.Ok(new EfScriptReport(run.Value, run.Value.Succeeded ? EfOutputParser.ExtractSql(run.Value.Output) : ""));
    }
}

internal sealed class GetDbContextInfoHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<GetDbContextInfoQuery, Result<EfDbInfoReport>>
{
    public async ValueTask<Result<EfDbInfoReport>> Handle(GetDbContextInfoQuery r, CancellationToken ct)
    {
        var run = await EfRunner.Run(EfCommands.DbInfo(r.Project, r.StartupProject, r.Context), r.Project, r.StartupProject, true, runner, policy, settings, workspace, ct);
        return run.IsFailure ? Result<EfDbInfoReport>.Fail(run.Error!)
            : Result<EfDbInfoReport>.Ok(new EfDbInfoReport(run.Value, run.Value.Succeeded ? EfOutputParser.ParseDbInfo(run.Value.Output) : []));
    }
}

internal sealed class AddMigrationHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<AddMigrationCommand, Result<EfAddReport>>
{
    public async ValueTask<Result<EfAddReport>> Handle(AddMigrationCommand r, CancellationToken ct)
    {
        var run = await EfRunner.Run(EfCommands.Add(r.Name, r.Project, r.StartupProject, r.Context), r.Project, r.StartupProject, false, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<EfAddReport>.Fail(run.Error!);
        var files = run.Value.Succeeded
            ? EfOutputParser.ParseWrittenFiles(run.Value.Output).Select(f => workspace is null ? f : SafeRelative(workspace, f)).ToList() : [];
        return Result<EfAddReport>.Ok(new EfAddReport(run.Value, r.Name.Trim(), files));
    }

    private static string SafeRelative(IWorkspaceRoot ws, string path)
    {
        try { return Path.IsPathRooted(path) ? ws.ToRelative(path) : path; } catch (Exception) { return path; }
    }
}

internal sealed class RemoveMigrationHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<RemoveMigrationCommand, Result<EfRemoveReport>>
{
    public async ValueTask<Result<EfRemoveReport>> Handle(RemoveMigrationCommand r, CancellationToken ct)
    {
        var run = await EfRunner.Run(EfCommands.Remove(r.Project, r.StartupProject, r.Context), r.Project, r.StartupProject, false, runner, policy, settings, workspace, ct);
        return run.IsFailure ? Result<EfRemoveReport>.Fail(run.Error!)
            : Result<EfRemoveReport>.Ok(new EfRemoveReport(run.Value, EfOutputParser.ParseRemoved(run.Value.Output)));
    }
}

internal sealed class UpdateDatabaseHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<UpdateDatabaseCommand, Result<EfUpdateReport>>
{
    public async ValueTask<Result<EfUpdateReport>> Handle(UpdateDatabaseCommand r, CancellationToken ct)
    {
        // Best effort: identify the target database (redacted) so the report says exactly what was modified.
        IReadOnlyList<KeyValuePair<string, string>> info = [];
        var infoRun = await EfRunner.Run(EfCommands.DbInfo(r.Project, r.StartupProject, r.Context), r.Project, r.StartupProject, true, runner, policy, settings, workspace, ct);
        if (infoRun.IsSuccess && infoRun.Value.Succeeded) info = EfOutputParser.ParseDbInfo(infoRun.Value.Output);

        var run = await EfRunner.Run(EfCommands.Update(r.Target, r.Project, r.StartupProject, r.Context), r.Project, r.StartupProject, false, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<EfUpdateReport>.Fail(run.Error!);
        var target = string.IsNullOrWhiteSpace(r.Target) ? "(latest migration)" : r.Target.Trim();
        return Result<EfUpdateReport>.Ok(new EfUpdateReport(run.Value, target, info, EfOutputParser.ParseApplied(run.Value.Output)));
    }
}

using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Shell;

/// <summary>Starts a command that keeps running. Policy (deny) is enforced by CommandPolicyBehavior; approval by the agent layer.</summary>
public sealed record StartBackgroundCommand(string Command, string? WorkingDirectory = null)
    : IRequest<Result<BackgroundOutput>>, IMutatingRequest, IShellCommandRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Command, nameof(Command)), Guard.NoNul(WorkingDirectory, nameof(WorkingDirectory)));
}

/// <summary>Output since the last read. Waits until there is some, until it contains <paramref name="Until"/>, or until the process ends.</summary>
public sealed record ReadBackgroundQuery(string Id, TimeSpan Wait, string? Until = null) : IRequest<Result<BackgroundOutput>>, IValidatableRequest
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);
    public Error? Validate() => Guard.First(Guard.NotBlank(Id, nameof(Id)),
        Wait < TimeSpan.Zero || Wait > MaxWait ? Error.Of(Guard.InvalidCode, $"'Wait' must be between 0 and {(int)MaxWait.TotalSeconds} seconds.") : null);
}

public sealed record ListBackgroundQuery : IRequest<Result<IReadOnlyList<BackgroundProcess>>>;

public sealed record StopBackgroundCommand(string Id) : IRequest<Result<BackgroundOutput>>, IValidatableRequest
{
    public Error? Validate() => Guard.NotBlank(Id, nameof(Id));
}

internal sealed class StartBackgroundCommandHandler(IBackgroundShell shell) : IRequestHandler<StartBackgroundCommand, Result<BackgroundOutput>>
{
    /// <summary>Long enough to see a command that fails at once.</summary>
    private static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(1);

    public async ValueTask<Result<BackgroundOutput>> Handle(StartBackgroundCommand r, CancellationToken ct)
    {
        var started = shell.Start(r.Command, r.WorkingDirectory);
        return started.IsFailure ? Result<BackgroundOutput>.Fail(started.Error!) : await shell.ReadAsync(started.Value.Id, FirstLook, null, ct);
    }
}

internal sealed class ReadBackgroundQueryHandler(IBackgroundShell shell) : IRequestHandler<ReadBackgroundQuery, Result<BackgroundOutput>>
{
    public async ValueTask<Result<BackgroundOutput>> Handle(ReadBackgroundQuery r, CancellationToken ct) => await shell.ReadAsync(r.Id, r.Wait, r.Until, ct);
}

internal sealed class ListBackgroundQueryHandler(IBackgroundShell shell) : IRequestHandler<ListBackgroundQuery, Result<IReadOnlyList<BackgroundProcess>>>
{
    public ValueTask<Result<IReadOnlyList<BackgroundProcess>>> Handle(ListBackgroundQuery r, CancellationToken ct) =>
        new(Result<IReadOnlyList<BackgroundProcess>>.Ok(shell.List()));
}

internal sealed class StopBackgroundCommandHandler(IBackgroundShell shell) : IRequestHandler<StopBackgroundCommand, Result<BackgroundOutput>>
{
    public async ValueTask<Result<BackgroundOutput>> Handle(StopBackgroundCommand r, CancellationToken ct) => await shell.StopAsync(r.Id, ct);
}

using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Shell;

/// <summary>Runs a shell command. Policy (deny) is enforced by CommandPolicyBehavior; approval by the agent layer.</summary>
public sealed record RunShellCommand(string Command, string? WorkingDirectory = null, TimeSpan? Timeout = null, int? MaxOutputBytes = null)
    : IRequest<Result<ShellResult>>, IMutatingRequest, IShellCommandRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Command, nameof(Command)), Guard.NoNul(WorkingDirectory, nameof(WorkingDirectory)),
        MaxOutputBytes is { } m && m <= 0 ? Error.Of(Guard.InvalidCode, "'MaxOutputBytes' must be positive.") : null,
        Timeout is { } t && t <= TimeSpan.Zero ? Error.Of(Guard.InvalidCode, "'Timeout' must be positive.") : null);
}

internal sealed class RunShellCommandHandler(CommandExecutor commands) : IRequestHandler<RunShellCommand, Result<ShellResult>>
{
    /// <summary>About what the agent is shown of one result; a longer output is saved so that it can read the rest.</summary>
    private const int SaveOutputOver = 12_000;

    public async ValueTask<Result<ShellResult>> Handle(RunShellCommand r, CancellationToken ct)
    {
        // The model may ask for another timeout or output cap; without one the user's settings apply.
        var run = await commands.RunAsync(new CommandSpec(r.Command)
        {
            Approved = true, WorkingDirectory = r.WorkingDirectory, Timeout = r.Timeout, MaxOutputBytes = r.MaxOutputBytes, SaveOutputOver = SaveOutputOver,
        }, ct);
        return run.IsFailure ? Result<ShellResult>.Fail(run.Error!) : run.Value.Shell;
    }
}

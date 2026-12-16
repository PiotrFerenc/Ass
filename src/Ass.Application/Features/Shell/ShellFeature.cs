using Ass.Application.Abstractions;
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

internal sealed class RunShellCommandHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settingsProvider) : IRequestHandler<RunShellCommand, Result<ShellResult>>
{
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(30);

    public async ValueTask<Result<ShellResult>> Handle(RunShellCommand r, CancellationToken ct)
    {
        // Defence in depth: the behavior already checks, but the handler must never run a denied command.
        var evaluation = policy.Evaluate(r.Command);
        if (evaluation.Decision == CommandDecision.Deny)
            return Result<ShellResult>.Fail("command.denied", evaluation.Reason ?? "Command is denied by policy.");

        // Ass:ShellTimeout / Ass:ShellMaxOutputBytes are the defaults; the model may ask for another timeout, but never an unbounded one.
        var settings = await settingsProvider.LoadAsync(ct);
        var timeout = r.Timeout ?? settings.ShellTimeout;
        if (timeout > MaxTimeout) timeout = MaxTimeout;
        var cap = r.MaxOutputBytes ?? settings.ShellMaxOutputBytes;
        return await runner.RunAsync(new ShellRequest(r.Command, r.WorkingDirectory, timeout, cap), ct);
    }
}

using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Behaviors;

/// <summary>Denies shell commands rejected by <see cref="ICommandPolicy"/> (code "command.denied").
/// RequireApproval is enforced by the agent layer before the request is sent.</summary>
internal sealed class CommandPolicyBehavior<TMessage, TResponse>(ICommandPolicy policy) : IPipelineBehavior<TMessage, TResponse>
    where TMessage : IMessage
{
    public ValueTask<TResponse> Handle(TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken)
    {
        if (message is IShellCommandRequest shell)
        {
            var evaluation = policy.Evaluate(shell.Command);
            if (evaluation.Decision == CommandDecision.Deny)
                return ValueTask.FromResult(ResultFactory.Fail<TResponse>(
                    Error.Of("command.denied", evaluation.Reason ?? "Command is denied by policy.")));
        }
        return next(message, cancellationToken);
    }
}

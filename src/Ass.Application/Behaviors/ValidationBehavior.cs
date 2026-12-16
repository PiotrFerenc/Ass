using Ass.Application.Common;
using Mediator;

namespace Ass.Application.Behaviors;

/// <summary>Rejects invalid requests (<see cref="IValidatableRequest"/>) before the handler runs.</summary>
internal sealed class ValidationBehavior<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse> where TMessage : IMessage
{
    public ValueTask<TResponse> Handle(TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken)
    {
        if (message is IValidatableRequest v && v.Validate() is { } error)
            return ValueTask.FromResult(ResultFactory.Fail<TResponse>(error));
        return next(message, cancellationToken);
    }
}

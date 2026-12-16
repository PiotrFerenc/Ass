using Ass.Application.Abstractions;
using Ass.Application.Common;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Ass.Application.Behaviors;

/// <summary>Takes a checkpoint once per agent turn before the first mutating request. Never blocks: failures are logged.</summary>
internal sealed class CheckpointBehavior<TMessage, TResponse>(
    ITurnContext turn, ICheckpointService checkpoints, ILogger<CheckpointBehavior<TMessage, TResponse>> logger)
    : IPipelineBehavior<TMessage, TResponse> where TMessage : IMessage
{
    public async ValueTask<TResponse> Handle(TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken)
    {
        if (message is IMutatingRequest && !turn.CheckpointTaken)
        {
            turn.MarkCheckpointTaken(); // attempted once per turn, even on failure (avoids repeated warnings)
            try
            {
                var result = await checkpoints.CreateAsync($"turn-{turn.TurnId}", cancellationToken);
                if (result.IsFailure)
                    logger.LogWarning("Checkpoint for turn {TurnId} not created: {ErrorCode}", turn.TurnId, result.Error!.Code);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Checkpoint for turn {TurnId} failed", turn.TurnId);
            }
        }
        return await next(message, cancellationToken);
    }
}

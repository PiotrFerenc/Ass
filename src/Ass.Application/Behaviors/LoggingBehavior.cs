using System.Diagnostics;
using Ass.Application.Common;
using Ass.Domain.Common;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Ass.Application.Behaviors;

/// <summary>Logs request name, duration and outcome code. Never logs arguments or file contents at Information.
/// Unexpected exceptions become an "internal.error" failure so the agent loop never crashes.</summary>
internal sealed class LoggingBehavior<TMessage, TResponse>(ILogger<LoggingBehavior<TMessage, TResponse>> logger)
    : IPipelineBehavior<TMessage, TResponse> where TMessage : IMessage
{
    public async ValueTask<TResponse> Handle(TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken)
    {
        var name = typeof(TMessage).Name;
        var sw = Stopwatch.StartNew();
        try
        {
            var response = await next(message, cancellationToken);
            var error = ResultFactory.ErrorOf(response);
            if (error is null) logger.LogInformation("{Request} succeeded in {ElapsedMs} ms", name, sw.ElapsedMilliseconds);
            else logger.LogWarning("{Request} failed with {ErrorCode} in {ElapsedMs} ms", name, error.Code, sw.ElapsedMilliseconds);
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("{Request} cancelled after {ElapsedMs} ms", name, sw.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Request} threw after {ElapsedMs} ms", name, sw.ElapsedMilliseconds);
            return ResultFactory.Fail<TResponse>(Error.Of("internal.error", $"{name} failed: {ex.GetType().Name}"));
        }
    }
}

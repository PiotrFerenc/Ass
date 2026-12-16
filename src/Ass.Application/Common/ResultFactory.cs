using System.Collections.Concurrent;
using System.Reflection;
using Ass.Domain.Common;

namespace Ass.Application.Common;

/// <summary>Builds a failed Result / Result&lt;T&gt; for a generic pipeline response type.</summary>
internal static class ResultFactory
{
    private static readonly ConcurrentDictionary<Type, MethodInfo> Cache = new();

    public static TResponse Fail<TResponse>(Error error)
    {
        if (typeof(TResponse) == typeof(Result)) return (TResponse)(object)Result.Fail(error);
        var method = Cache.GetOrAdd(typeof(TResponse), static t =>
        {
            if (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(Result<>))
                throw new InvalidOperationException($"Response type {t} is not a Result.");
            return t.GetMethod(nameof(Result<int>.Fail), [typeof(Error)])!;
        });
        return (TResponse)method.Invoke(null, [error])!;
    }

    public static Error? ErrorOf<TResponse>(TResponse response) => response switch
    {
        Result r => r.Error,
        null => null,
        _ => typeof(TResponse).GetProperty(nameof(Result<int>.Error))?.GetValue(response) as Error,
    };
}

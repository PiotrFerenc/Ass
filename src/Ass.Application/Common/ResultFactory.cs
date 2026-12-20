using System.Collections.Concurrent;
using System.Linq.Expressions;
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
        _ => ErrorAccessor<TResponse>.Get?.Invoke(response),
    };

    /// <summary>Getter of the "Error" property of a response type, compiled once per type instead of reflected on every request.</summary>
    private static class ErrorAccessor<TResponse>
    {
        public static readonly Func<TResponse, Error?>? Get = Build();

        private static Func<TResponse, Error?>? Build()
        {
            var property = typeof(TResponse).GetProperty(nameof(Result<int>.Error));
            if (property is null || property.GetMethod is null || property.GetMethod.IsStatic || property.GetIndexParameters().Length > 0) return null;
            var response = Expression.Parameter(typeof(TResponse), "response");
            return Expression.Lambda<Func<TResponse, Error?>>(Expression.TypeAs(Expression.Property(response, property), typeof(Error)), response).Compile();
        }
    }
}

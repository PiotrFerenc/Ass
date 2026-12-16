namespace Ass.Domain.Common;

/// <summary>Stable, machine-readable error. Code is dot-separated (e.g. "path.outside_root").</summary>
public sealed record Error(string Code, string Message)
{
    public static Error Of(string code, string message) => new(code, message);
    public override string ToString() => $"{Code}: {Message}";
}

public readonly record struct Result(Error? Error)
{
    public bool IsSuccess => Error is null;
    public bool IsFailure => Error is not null;
    public static Result Ok() => new((Error?)null);
    public static Result Fail(Error error) => new(error);
    public static Result Fail(string code, string message) => new(Error.Of(code, message));
}

public readonly record struct Result<T>
{
    private readonly T? _value;
    public Error? Error { get; }
    public bool IsSuccess => Error is null;
    public bool IsFailure => Error is not null;
    public T Value => IsSuccess ? _value! : throw new InvalidOperationException($"Result is a failure: {Error}");

    private Result(T? value, Error? error) { _value = value; Error = error; }
    public static Result<T> Ok(T value) => new(value, null);
    public static Result<T> Fail(Error error) => new(default, error);
    public static Result<T> Fail(string code, string message) => new(default, Error.Of(code, message));
    public static implicit operator Result<T>(T value) => Ok(value);
    public Result<TOut> Map<TOut>(Func<T, TOut> f) => IsSuccess ? Result<TOut>.Ok(f(Value)) : Result<TOut>.Fail(Error!);
}

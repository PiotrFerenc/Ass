using Ass.Domain.Common;

namespace Ass.Application.Common;

/// <summary>Tiny argument guards returning an <see cref="Error"/> (code "validation.invalid") instead of throwing.</summary>
public static class Guard
{
    public const string InvalidCode = "validation.invalid";

    public static Error? NotBlank(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? Error.Of(InvalidCode, $"'{name}' must not be empty.") : null;

    public static Error? NoNul(string? value, string name) =>
        value is not null && value.Contains('\0') ? Error.Of(InvalidCode, $"'{name}' contains an invalid character.") : null;

    public static Error? Positive(int? value, string name) =>
        value is <= 0 ? Error.Of(InvalidCode, $"'{name}' must be greater than zero.") : null;

    /// <summary>A list argument must be present, not empty and at most <paramref name="max"/> long.</summary>
    public static Error? List<T>(IReadOnlyList<T>? value, string name, int max) => value switch
    {
        null or { Count: 0 } => Error.Of(InvalidCode, $"'{name}' must not be empty."),
        { Count: var n } when n > max => Error.Of(InvalidCode, $"'{name}' has {n} entries, at most {max} are allowed; split the list."),
        _ => null,
    };

    /// <summary>Returns the first non-null error.</summary>
    public static Error? First(params Error?[] errors) => errors.FirstOrDefault(e => e is not null);

    public static Error? Path(string? value, string name) => First(NotBlank(value, name), NoNul(value, name));
}

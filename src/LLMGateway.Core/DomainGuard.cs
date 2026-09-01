namespace LLMGateway.Core;

internal static class DomainGuard
{
    public static string Required(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty value is required.", parameterName);
        }

        return value.Trim();
    }

    public static Uri? OptionalUri(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("The endpoint must be an absolute URI.", parameterName);
        }

        return uri;
    }

    public static IReadOnlyList<T> CopyList<T>(IEnumerable<T>? values, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(values, parameterName);
        var list = values.ToArray();
        return Array.AsReadOnly(list);
    }

    public static IReadOnlySet<T> CopySet<T>(IEnumerable<T>? values, string parameterName)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(values, parameterName);
        return new HashSet<T>(values);
    }
}

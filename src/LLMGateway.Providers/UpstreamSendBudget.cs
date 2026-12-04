namespace LLMGateway.Providers;

/// <summary>Tracks a bounded per-request upstream send budget across transport and auth retries.</summary>
public sealed class UpstreamSendBudget(int maximumAttempts)
{
    public int Attempts { get; private set; }

    public bool HasRemaining => Attempts < maximumAttempts;

    public bool TryBegin(out int attemptIndex)
    {
        if (!HasRemaining)
        {
            attemptIndex = Attempts;
            return false;
        }

        attemptIndex = ++Attempts;
        return true;
    }
}

/// <summary>Shared low-level transport error classification and backoff helpers.</summary>
public static class UpstreamTransportRetryHelper
{
    public static bool IsResponseEnded(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException requestException &&
                requestException.HttpRequestError == HttpRequestError.ResponseEnded)
            {
                return true;
            }

            if (current is HttpIOException ioException &&
                ioException.HttpRequestError == HttpRequestError.ResponseEnded)
            {
                return true;
            }
        }

        return false;
    }

    public static string GetHttpRequestFailureReason(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is HttpRequestException requestException
            ? requestException.HttpRequestError.ToString()
            : exception.GetType().Name;
    }

    public static TimeSpan GetResponseEndedRetryDelay(int attemptIndex)
        => TimeSpan.FromSeconds(Math.Clamp(attemptIndex, 1, 2));
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Server.Logging;

/// <summary>Event kinds are chosen by gateway code, never taken from request or exception text.</summary>
public enum GatewayLogEvent
{
    ApplicationFailure,
    BackendStartupFailure,
    BackendShutdownFailure,
    UnhandledException,
    UnhandledRequest,
    RequestFailed,
    ComponentWarning,
    ComponentError
}

/// <summary>Safe projection shared by the backend logger and the desktop emergency logger.</summary>
public static class GatewayLogPrivacy
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string? ExceptionType(Exception? exception)
    {
        if (exception is null) return null;
        var name = exception.GetType().Name;
        return name.Length is > 0 and <= 96 &&
               name.All(static c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
            ? name
            : "Exception";
    }

    public static string FormatException(GatewayLogEvent kind, Exception? exception, string? component = null)
        => Serialize(new(
            DateTimeOffset.UtcNow,
            Name(kind),
            "error",
            "application_failure",
            ExceptionType(exception),
            Component: SafeComponent(component)));

    private static string? SafeComponent(string? component)
        => component is { Length: > 0 and <= 96 } &&
           component.All(static character =>
               character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '.')
            ? component
            : null;

    internal static string Serialize(GatewayLogEntry record) => JsonSerializer.Serialize(record, JsonOptions);

    internal static string Name(GatewayLogEvent kind) => kind switch
    {
        GatewayLogEvent.BackendStartupFailure => "backend_startup_failure",
        GatewayLogEvent.BackendShutdownFailure => "backend_shutdown_failure",
        GatewayLogEvent.UnhandledException => "unhandled_exception",
        GatewayLogEvent.UnhandledRequest => "request_exception",
        GatewayLogEvent.RequestFailed => "request_failed",
        GatewayLogEvent.ComponentWarning => "component_warning",
        GatewayLogEvent.ComponentError => "component_error",
        _ => "application_failure"
    };
}

internal sealed record GatewayLogEntry(
    DateTimeOffset TimestampUtc,
    string Event,
    string Level,
    string ErrorCode,
    string? ExceptionType = null,
    string? RequestId = null,
    int? StatusCode = null,
    long? ElapsedMs = null,
    string? Component = null,
    int? ComponentEventId = null);

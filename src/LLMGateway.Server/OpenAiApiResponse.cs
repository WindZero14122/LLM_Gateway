using System.Text.Json.Serialization;

namespace LLMGateway.Server;

/// <summary>Minimal OpenAI-compatible error envelope.</summary>
public sealed record OpenAiApiError(
    string Message,
    string Type,
    string? Param,
    string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, object?>? Details = null);

public sealed record OpenAiApiErrorResponse(OpenAiApiError Error)
{
    public static OpenAiApiErrorResponse Create(
        string message,
        string code,
        string type = "invalid_request_error",
        string? param = null,
        IReadOnlyDictionary<string, object?>? details = null)
        => new(new OpenAiApiError(message, type, param, code, details));
}

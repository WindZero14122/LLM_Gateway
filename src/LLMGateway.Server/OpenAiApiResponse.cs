namespace LLMGateway.Server;

/// <summary>Minimal OpenAI-compatible error envelope.</summary>
public sealed record OpenAiApiError(string Message, string Type, string? Param, string Code);

public sealed record OpenAiApiErrorResponse(OpenAiApiError Error)
{
    public static OpenAiApiErrorResponse Create(string message, string code, string type = "invalid_request_error", string? param = null)
        => new(new OpenAiApiError(message, type, param, code));
}

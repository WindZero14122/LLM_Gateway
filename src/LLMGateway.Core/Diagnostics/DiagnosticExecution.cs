using System.Text;

namespace LLMGateway.Core.Diagnostics;

/// <summary>Flows with the execution context through adapters, synthetic HttpContexts and concurrent candidates.</summary>
public static class DiagnosticExecution
{
    private static readonly AsyncLocal<IDiagnosticObserver?> Slot = new();
    public static IDiagnosticObserver? Current { get => Slot.Value; set => Slot.Value = value; }
}

public interface IDiagnosticObserver
{
    void CaptureRequest(string json, string stage);
    Action<int, long, string?, string?>? BeginAttempt(string kind, string endpoint, string? model, string? protocol, string json);
    Action<int, long, string?, string?>? BeginAttempt(string kind, string endpoint, string? model, string? protocol, ReadOnlyMemory<byte> utf8Json)
        => BeginAttempt(kind, endpoint, model, protocol, Encoding.UTF8.GetString(utf8Json.Span));
}

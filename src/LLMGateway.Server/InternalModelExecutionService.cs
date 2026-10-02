using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Server;

public sealed record InternalModelExecutionResult(int StatusCode, string Body)
{
    public bool IsSuccessStatusCode => StatusCode is >= 200 and < 300;
}

/// <summary>Trusted process-local entry point for explicitly reusable exposed models.</summary>
public sealed class InternalModelExecutionService(GatewayCatalog catalog, IServiceProvider services)
{
    public const int MaximumBodyBytes = 20 * 1024 * 1024;

    private readonly GatewayCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly IServiceProvider _services = services ?? throw new ArgumentNullException(nameof(services));

    public async Task<InternalModelExecutionResult> ExecuteAsync(
        string rawJson,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        cancellationToken.ThrowIfCancellationRequested();

        var requestBytes = Encoding.UTF8.GetByteCount(rawJson);
        if (requestBytes > MaximumBodyBytes)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, "request_too_large", "Request body exceeds the 20 MiB gateway limit.");
        }

        string modelId;
        bool streaming;
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(modelId = model.GetString()!))
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_request", "A model is required.");
            }

            streaming = root.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request", "Request body must be valid JSON.");
        }

        var exposed = _catalog.FindEnabledByPublicModelId(modelId);
        var isInternal = exposed is not null && _catalog.GetInternalModels().Any(model =>
            string.Equals(model.PublicModelId, exposed.PublicModelId, StringComparison.OrdinalIgnoreCase));
        if (!isInternal)
        {
            if (exposed?.IsRace == true && exposed.RaceConfig is { EnableInternalReuse: false })
            {
                return Error(StatusCodes.Status403Forbidden, "internal_reuse_disabled", "Internal reuse is disabled for this race model.");
            }

            return Error(StatusCodes.Status404NotFound, "internal_model_not_found", "No enabled internally available model exists for the requested ID.");
        }

        var approvedModel = exposed!;
        if (approvedModel.IsRace && approvedModel.RaceConfig is not { EnableInternalReuse: true })
        {
            return Error(StatusCodes.Status403Forbidden, "internal_reuse_disabled", "Internal reuse is disabled for this race model.");
        }

        if (streaming)
        {
            return Error(StatusCodes.Status400BadRequest, "streaming_not_supported", "Internal model execution accepts non-streaming requests only.");
        }

        using var body = new MemoryStream(requestBytes);
        await using var responseBody = new BoundedResponseStream(MaximumBodyBytes);
        await body.WriteAsync(Encoding.UTF8.GetBytes(rawJson), cancellationToken).ConfigureAwait(false);
        body.Position = 0;
        var context = new DefaultHttpContext
        {
            RequestServices = _services,
            RequestAborted = cancellationToken,
            TraceIdentifier = requestId,
            Response = { Body = responseBody }
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = requestBytes;
        context.Request.Body = body;

        try
        {
            // Resolve after constructing the service to avoid a catalog/proxy/race constructor cycle.
            var proxy = _services.GetRequiredService<ChatCompletionProxy>();
            await proxy.ForwardAsync(context).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new InternalModelExecutionResult(context.Response.StatusCode, Encoding.UTF8.GetString(responseBody.ToArray()));
        }
        catch (ResponseTooLargeException)
        {
            return Error(StatusCodes.Status502BadGateway, "response_too_large", "Response body exceeds the 20 MiB gateway limit.");
        }
    }

    private static InternalModelExecutionResult Error(int status, string code, string message)
        => new(status, JsonSerializer.Serialize(new { error = new { message, type = "gateway_error", code } }));

    private sealed class BoundedResponseStream(long maximumBytes) : MemoryStream
    {
        private void CheckLength(int count)
        {
            if (count < 0 || Position + count > maximumBytes)
            {
                throw new ResponseTooLargeException();
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            CheckLength(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            CheckLength(buffer.Length);
            base.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            CheckLength(count);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            CheckLength(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override void SetLength(long value)
        {
            if (value > maximumBytes) throw new ResponseTooLargeException();
            base.SetLength(value);
        }
    }

    private sealed class ResponseTooLargeException : Exception { }
}

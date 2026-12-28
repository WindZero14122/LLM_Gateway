using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;

namespace LLMGateway.Server.Media;

internal sealed record ImageGenerationResult(int Status, string? Error = null, string? ImageUrl = null,
    long? ImageCount = null, long? Width = null, long? Height = null);

internal sealed class BailianImageGenerationService(
    GatewayRuntimeConfiguration runtime,
    IHttpClientFactory clients,
    IUsageLedger ledger,
    IProviderCredentialDispatchValidator dispatchValidator,
    ILogger<BailianImageGenerationService> logger)
{
    internal const string HttpClientName = "BailianTokenPlanImageGeneration";
    internal readonly SemaphoreSlim Admission = new(2, 2);

    internal async Task<ImageGenerationResult> GenerateAsync(string providerId, string prompt, string size,
        CancellationToken cancellationToken, string? providerModelId = null)
    {
        var snapshot = runtime.CurrentSnapshot;
        if (!snapshot.Providers.TryGetValue(providerId, out var provider) ||
            !BailianNativeModelResolver.IsProviderAvailable(provider))
            return new(422, "bailian_token_plan_provider_required");

        var native = BailianNativeModelCatalog.ImageGeneration;
        if (!BailianNativeModelResolver.TryResolve(snapshot, provider, native, providerModelId, out var model))
            return new(422, "bailian_image_generation_model_unavailable");

        ProviderCredentialSelection credential;
        try
        {
            credential = runtime.SelectProviderCredential(provider.Id);
            if (!BailianMediaProvider.HasFixedEndpoint(provider.Kind, credential.EndpointBinding) ||
                !BailianMediaProvider.AcceptsApiKey(provider.Kind, credential.ApiKey))
                return new(503, "bailian_token_plan_key_required");
        }
        catch (Exception e) when (e is CryptographicException or ProviderCredentialUnavailableException or FormatException or ArgumentException)
        {
            return new(503, "bailian_token_plan_key_required");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(provider.TimeoutSeconds ?? 120, 1, 600)));
        using var request = new HttpRequestMessage(HttpMethod.Post,
            native.TokenPlanEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model = native.UpstreamModelId,
                input = new
                {
                    messages = new[] { new { role = "user", content = new[] { new { text = prompt } } } }
                },
                parameters = new { size, n = 1 }
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var invalidCode = await dispatchValidator.ValidateAsync(provider.Kind, provider.Id, credential.CredentialId,
            credential.ApiKey, provider.BaseUrl, provider.Protocol ?? UpstreamProtocol.ChatCompletions,
            credential.CredentialRevision, timeout.Token).ConfigureAwait(false);
        if (invalidCode is not null) return new(503, invalidCode);
        if (!await runtime.IsCurrentForNativeMediaDispatchAsync(snapshot, provider, native, timeout.Token).ConfigureAwait(false))
            return new(422, "bailian_image_generation_model_unavailable");
        timeout.Token.ThrowIfCancellationRequested();
        using var client = clients.CreateClient(HttpClientName);
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        var usage = UsageTokens.Unknown;
        var result = new ImageGenerationResult(502, "bailian_image_generation_upstream_failed");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return result = new(429, "bailian_token_plan_rate_or_credit_limit");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return result = new(502, "bailian_token_plan_upstream_auth_rejected");
            if (!response.IsSuccessStatusCode) return result;

            var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, timeout.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            usage = GetUsage(document.RootElement);
            return result = ParseResult(document.RootElement);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return result = cancellationToken.IsCancellationRequested
                ? new(499, "request_cancelled") : new(504, "bailian_image_generation_timeout");
        }
        catch (Exception e) when (e is IOException or HttpRequestException or JsonException or UpstreamResponseTooLargeException)
        {
            return result;
        }
        finally
        {
            var status = result.Status;
            var elapsed = timer.ElapsedMilliseconds;
            try
            {
                var attempt = new UsageAttempt(provider.Id, (model?.Id)!, native.UpstreamModelId, status,
                    status == 200, status == 499, usage, null, elapsed,
                    FailureReason: result.Error, ProviderCredentialId: credential.CredentialId);
                await ledger.RecordAsync(new UsageRecord(Guid.NewGuid().ToString("N"), started,
                    native.UpstreamModelId, false, status, elapsed, [attempt],
                    status == 200 ? LogicalRequestStatus.Succeeded : status == 499
                        ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed,
                    DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogWarning("Bailian image generation usage recording failed ({ErrorType}).", e.GetType().Name);
            }
        }
    }

    private static ImageGenerationResult ParseResult(JsonElement root)
    {
        var invalid = new ImageGenerationResult(502, "bailian_image_generation_invalid_response");
        if (!TryGet(root, "output", JsonValueKind.Object, out var output) ||
            !TryGet(output, "choices", JsonValueKind.Array, out var choices) || choices.GetArrayLength() != 1 ||
            !TryGet(choices[0], "message", JsonValueKind.Object, out var message) ||
            !TryGet(message, "content", JsonValueKind.Array, out var content) ||
            content.GetArrayLength() is 0 or > 16)
            return invalid;

        string? url = null;
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return invalid;
            if (!item.TryGetProperty("image", out var value)) continue;
            if (url is not null || value.ValueKind != JsonValueKind.String ||
                BailianAssetUrl.Read(value.GetString()) is not { } candidate)
                return invalid;
            url = candidate;
        }
        if (url is null) return invalid;

        // Do not fetch, cache, or log this URL, or substitute requested dimensions for reported ones.
        if (!TryGet(root, "usage", JsonValueKind.Object, out var usage)) return new(200, ImageUrl: url);
        return new(200, ImageUrl: url, ImageCount: ReadNonnegative(usage, "image_count"),
            Width: ReadNonnegative(usage, "width"), Height: ReadNonnegative(usage, "height"));
    }

    private static long? ReadNonnegative(JsonElement source, string name)
        => TryGet(source, name, JsonValueKind.Number, out var field) &&
            field.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static UsageTokens GetUsage(JsonElement root)
    {
        if (!TryGet(root, "usage", JsonValueKind.Object, out var usage)) return UsageTokens.Unknown;
        return new UsageTokens(ReadNonnegative(usage, "input_tokens"), null, null, ReadNonnegative(usage, "output_tokens"), null, ReadNonnegative(usage, "total_tokens"));
    }

    private static bool TryGet(JsonElement source, string name, JsonValueKind kind, out JsonElement result)
    {
        result = default;
        return source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out result) && result.ValueKind == kind;
    }
}

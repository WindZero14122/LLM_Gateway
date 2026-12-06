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

internal sealed record SynthesisResult(int Status, string? Error = null, string? AudioUrl = null,
    long? ExpiresAt = null, long? Characters = null);

internal sealed class BailianSynthesisService(
    GatewayRuntimeConfiguration runtime,
    IHttpClientFactory clients,
    IUsageLedger ledger,
    IProviderCredentialDispatchValidator dispatchValidator,
    ILogger<BailianSynthesisService> logger)
{
    internal const string HttpClientName = "BailianTokenPlanSynthesis";
    internal readonly SemaphoreSlim Admission = new(2, 2);

    internal async Task<SynthesisResult> SynthesizeAsync(string providerId, string text, string voice, string format,
        CancellationToken cancellationToken)
    {
        var snapshot = runtime.CurrentSnapshot;
        if (!snapshot.Providers.TryGetValue(providerId, out var provider) || !provider.Enabled ||
            provider.Kind != ProviderKind.BailianTokenPlan ||
            !BailianMediaProvider.HasFixedEndpoint(provider.Kind, provider.BaseUrl) ||
            provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
            return new(422, "bailian_token_plan_provider_required");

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
        using var client = clients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.SynthesisPath)
        {
            Content = JsonContent.Create(new
            {
                model = BailianMediaProvider.SynthesisModel,
                input = new { text, voice, format, sample_rate = 22050 }
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var invalidCode = await dispatchValidator.ValidateAsync(provider.Kind, provider.Id, credential.CredentialId,
            credential.ApiKey, provider.BaseUrl, provider.Protocol ?? UpstreamProtocol.ChatCompletions,
            credential.CredentialRevision, timeout.Token).ConfigureAwait(false);
        if (invalidCode is not null) return new(503, invalidCode);
        timeout.Token.ThrowIfCancellationRequested();
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        var usage = UsageTokens.Unknown;
        var result = new SynthesisResult(502, "bailian_synthesis_upstream_failed");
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
                ? new(499, "request_cancelled") : new(504, "bailian_synthesis_timeout");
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
                var attempt = new UsageAttempt(provider.Id, null, BailianMediaProvider.SynthesisModel, status,
                    status == 200, status == 499, usage, null, elapsed,
                    FailureReason: result.Error, ProviderCredentialId: credential.CredentialId);
                await ledger.RecordAsync(new UsageRecord(Guid.NewGuid().ToString("N"), started,
                    BailianMediaProvider.SynthesisModel, false, status, elapsed, [attempt],
                    status == 200 ? LogicalRequestStatus.Succeeded : status == 499
                        ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed,
                    DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogWarning("Bailian synthesis usage recording failed ({ErrorType}).", e.GetType().Name);
            }
        }
    }

    private static SynthesisResult ParseResult(JsonElement root)
    {
        if (!TryGet(root, "output", JsonValueKind.Object, out var output) ||
            !TryGet(output, "audio", JsonValueKind.Object, out var audio) ||
            !TryGet(audio, "url", JsonValueKind.String, out var value) ||
            value.GetString() is not { Length: > 0 and <= 8192 } url ||
            url.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return new(502, "bailian_synthesis_invalid_response");

        // Return this short-lived URL only to the authenticated requester. Never fetch it or log it here.
        var characters = TryGet(root, "usage", JsonValueKind.Object, out var usage)
            ? ReadNonnegative(usage, "characters") : null;
        return new(200, AudioUrl: url, ExpiresAt: ReadNonnegative(audio, "expires_at"), Characters: characters);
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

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

internal sealed record TranscriptWord(int start_ms, int end_ms, string text, string punctuation);
internal sealed record TranscriptionResult(int Status, string? Error = null, string? Text = null, TranscriptWord[]? Words = null);

internal sealed class BailianTranscriptionService(
    GatewayRuntimeConfiguration runtime,
    IHttpClientFactory clients,
    IUsageLedger ledger,
    IProviderCredentialDispatchValidator dispatchValidator,
    ILogger<BailianTranscriptionService> logger)
{
    internal const string HttpClientName = "BailianTokenPlanTranscription";
    // Bound concurrent uploads and reader allocations before buffering the request.
    internal readonly SemaphoreSlim Admission = new(2, 2);

    internal async Task<TranscriptionResult> TranscribeAsync(string providerId, byte[] wave,
        int durationMs, CancellationToken cancellationToken)
    {
        var snapshot = runtime.CurrentSnapshot;
        if (!snapshot.Providers.TryGetValue(providerId, out var provider) || !provider.Enabled ||
            provider.Kind != ProviderKind.BailianTokenPlan ||
            !BailianMediaProvider.HasFixedEndpoint(provider.Kind, provider.BaseUrl) ||
            provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
            return new(422, "bailian_token_plan_provider_required");

        if (!snapshot.NativeMediaModels.TryGetValue(BailianMediaProvider.TranscriptionModelId(provider.Id), out var model) ||
            !model.Enabled || model.ProviderId != provider.Id || model.PrimaryModelType != ModelType.SpeechRecognition ||
            model.UpstreamModelId != BailianMediaProvider.TranscriptionModel ||
            GatewayConfigurationJson.DeserializeCapabilities(model.CapabilitiesJson).GetState(Capability.Audio) == CapabilityState.Unsupported)
            return new(422, "bailian_transcription_model_unavailable");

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
            BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.TranscriptionPath)
        {
            Content = JsonContent.Create(new
            {
                model = BailianMediaProvider.TranscriptionModel,
                input = new
                {
                    messages = new[] { new { role = "user", content = new[]
                    {
                        new { type = "input_audio", input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(wave) } }
                    } } }
                },
                parameters = new { format = "wav", sample_rate = 16000 }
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
        var result = new TranscriptionResult(502, "bailian_transcription_upstream_failed");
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
            return result = ParseResult(document.RootElement, durationMs);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return result = cancellationToken.IsCancellationRequested
                ? new(499, "request_cancelled") : new(504, "bailian_transcription_timeout");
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
                var attempt = new UsageAttempt(provider.Id, model.Id, model.UpstreamModelId, status,
                    status == 200, status == 499, usage, null, elapsed,
                    FailureReason: result.Error, ProviderCredentialId: credential.CredentialId);
                await ledger.RecordAsync(new UsageRecord(Guid.NewGuid().ToString("N"), started,
                    model.UpstreamModelId, false, status, elapsed, [attempt],
                    status == 200 ? LogicalRequestStatus.Succeeded : status == 499
                        ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed,
                    DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogWarning("Bailian transcription usage recording failed ({ErrorType}).", e.GetType().Name);
            }
        }
    }

    private static TranscriptionResult ParseResult(JsonElement root, int durationMs)
    {
        var invalid = new TranscriptionResult(502, "bailian_transcription_invalid_response");
        if (!TryGet(root, "output", JsonValueKind.Object, out var output) ||
            !TryGet(output, "text", JsonValueKind.String, out var textValue))
            return invalid;
        var text = textValue.GetString()!;
        if (text.Length > 100_000) return invalid;
        if (text.Length == 0) return new(200, Text: text, Words: []);
        var words = new List<TranscriptWord>();
        if (TryGet(output, "sentences", JsonValueKind.Array, out var sentences) && sentences.GetArrayLength() > 0)
        {
            foreach (var sentence in sentences.EnumerateArray())
                if (!ReadWords(sentence, durationMs, words)) return invalid;
        }
        else if (!TryGet(output, "sentence", JsonValueKind.Object, out var sentence) ||
                 !ReadWords(sentence, durationMs, words)) return invalid;
        return words.Count > 0 ? new(200, Text: text, Words: words.ToArray()) : invalid;
    }

    private static bool ReadWords(JsonElement sentence, int duration, List<TranscriptWord> words)
    {
        if (!TryGet(sentence, "words", JsonValueKind.Array, out var items)) return false;
        foreach (var item in items.EnumerateArray())
        {
            if (words.Count >= 10_000 ||
                !TryGet(item, "text", JsonValueKind.String, out var word) ||
                !TryGet(item, "begin_time", JsonValueKind.Number, out var begin) || !begin.TryGetInt32(out var start) ||
                !TryGet(item, "end_time", JsonValueKind.Number, out var endValue) || !endValue.TryGetInt32(out var end) ||
                start < 0 || end <= start || end > duration || words.Count > 0 && start < words[^1].start_ms)
                return false;
            var punctuation = TryGet(item, "punctuation", JsonValueKind.String, out var p) ? p.GetString()! : "";
            var text = word.GetString()!;
            if (text.Length is 0 or > 1000 || punctuation.Length > 32) return false;
            words.Add(new(start, end, text, punctuation));
        }
        return true;
    }

    private static UsageTokens GetUsage(JsonElement root)
    {
        if (!TryGet(root, "usage", JsonValueKind.Object, out var usage)) return UsageTokens.Unknown;
        long? Read(string name) => TryGet(usage, name, JsonValueKind.Number, out var element) &&
            element.TryGetInt64(out var value) && value >= 0 ? value : null;
        return new UsageTokens(Read("input_tokens"), null, null, Read("output_tokens"), null, Read("total_tokens"));
    }

    private static bool TryGet(JsonElement source, string name, JsonValueKind kind, out JsonElement result)
    {
        result = default;
        return source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out result) && result.ValueKind == kind;
    }
}

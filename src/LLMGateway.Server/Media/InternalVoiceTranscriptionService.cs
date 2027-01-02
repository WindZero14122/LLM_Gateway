using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server.Media;

public sealed record InternalVoiceTranscriptionResult(bool Succeeded, string? Text = null, string? ErrorMessage = null);

public sealed class InternalVoiceTranscriptionService
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private readonly SemaphoreSlim _capacity = new(2, 2);
    private readonly GatewayRuntimeSnapshotStore _snapshots;
    private readonly ProviderCredentialSelector _credentials;
    private readonly IProviderCredentialDispatchValidator _dispatchValidator;
    private readonly IProviderHttpClientResolver _clients;
    private readonly TestConcurrencyGate _gate;
    private readonly IUsageLedger _ledger;
    private readonly BailianTranscriptionService _bailianTranscription;

    internal InternalVoiceTranscriptionService(
        GatewayRuntimeSnapshotStore snapshots,
        ProviderCredentialSelector credentials,
        IProviderCredentialDispatchValidator dispatchValidator,
        IProviderHttpClientResolver clients,
        TestConcurrencyGate gate,
        IUsageLedger ledger,
        BailianTranscriptionService bailianTranscription)
    {
        _snapshots = snapshots;
        _credentials = credentials;
        _dispatchValidator = dispatchValidator;
        _clients = clients;
        _gate = gate;
        _ledger = ledger;
        _bailianTranscription = bailianTranscription;
    }

    private sealed record DirectAsrRoute(
        string PublicModelId,
        Provider Provider,
        ProviderModel Model,
        string UpstreamModelId,
        UpstreamProtocol Protocol,
        Uri Endpoint);

    public async Task<InternalVoiceTranscriptionResult> TranscribeAsync(
        string? configuredModelId,
        byte[] waveBytes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuredModelId))
            return new(false, ErrorMessage: "尚未配置语音输入 ASR 模型，请先前往「路由」页选择。");

        int durationMs;
        try
        {
            durationMs = BailianWaveInput.ReadDurationMilliseconds(waveBytes);
        }
        catch (FormatException)
        {
            return new(false, ErrorMessage: "录音音频格式无效或为空，请重新录制。");
        }

        var modelKey = configuredModelId.Trim();
        var runtimeSnapshot = _snapshots.Current;

        if (TryResolveBailianNative(runtimeSnapshot, modelKey, out var nativeProviderId, out var nativeModelId))
            return await TranscribeBailianNativeAsync(nativeProviderId!, nativeModelId!, waveBytes, durationMs, cancellationToken)
                .ConfigureAwait(false);

        if (ResolveDirectRoute(runtimeSnapshot.Catalog, modelKey) is not { } route)
            return new(false, ErrorMessage: $"已配置的语音输入模型“{modelKey}”不可用或不是已启用的 ASR 模型，请前往「路由」页重新选择。");

        return await TranscribeDirectAsync(route, waveBytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task<InternalVoiceTranscriptionResult> TranscribeBailianNativeAsync(
        string providerId,
        string providerModelId,
        byte[] waveBytes,
        int durationMs,
        CancellationToken cancellationToken)
    {
        if (!_bailianTranscription.Admission.Wait(0))
            return new(false, ErrorMessage: "当前语音转写正忙，请稍后重试。");

        try
        {
            var result = await _bailianTranscription
                .TranscribeAsync(providerId, waveBytes, durationMs, cancellationToken, providerModelId)
                .ConfigureAwait(false);

            if (result.Status is >= 200 and < 300)
                return new(true, Text: result.Text?.Trim() ?? string.Empty);

            return new(false, ErrorMessage: MapErrorMessage(result.Status, result.Error));
        }
        finally
        {
            _bailianTranscription.Admission.Release();
        }
    }

    private async Task<InternalVoiceTranscriptionResult> TranscribeDirectAsync(
        DirectAsrRoute route,
        byte[] waveBytes,
        CancellationToken cancellationToken)
    {
        if (!_capacity.Wait(0))
            return new(false, ErrorMessage: "当前语音转写正忙，请稍后重试。");

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(route.Provider.TimeoutSeconds ?? 90, 1, 300)));
            var token = deadline.Token;

            var status = 502;
            string? errorCode = "asr_upstream_failed";
            var watch = Stopwatch.StartNew();
            var started = DateTimeOffset.UtcNow;
            var attempted = false;
            ProviderCredentialSelection? credential = null;

            try
            {
                var admission = _gate.TryAcquireAsync(route.Provider.Id, route.Provider.TestConcurrency, 8, token);
                if (admission is null)
                {
                    status = 429;
                    errorCode = "provider_queue_full";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }

                using var permit = await admission.ConfigureAwait(false);
                credential = _credentials.Select(route.Provider);
                if (credential.ApiKey.StartsWith("sk-sp-", StringComparison.Ordinal) ||
                    !ProviderCredentialEndpoint.Matches(route.Provider.BaseUrl, credential.EndpointBinding))
                {
                    status = 503;
                    errorCode = "media_provider_key_unavailable";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }

                var invalid = await _dispatchValidator.ValidateAsync(
                    route.Provider.Kind,
                    route.Provider.Id,
                    credential.CredentialId,
                    credential.ApiKey,
                    route.Provider.BaseUrl,
                    route.Provider.Protocol,
                    credential.CredentialRevision,
                    token).ConfigureAwait(false);
                if (invalid is not null)
                {
                    status = 503;
                    errorCode = invalid;
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }

                using var client = _clients.AcquireClient(route.Provider.NetworkOptions, ProviderHttpPurpose.SpecialTextInference);
                using var request = CreateRequest(route, waveBytes);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                token.ThrowIfCancellationRequested();
                attempted = true;
                using var response = await client.Client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                status = (int)response.StatusCode;
                if (response.StatusCode == HttpStatusCode.PaymentRequired)
                {
                    errorCode = "asr_insufficient_balance";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    errorCode = "asr_rate_limited";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    errorCode = "asr_auth_rejected";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }
                if (!response.IsSuccessStatusCode)
                {
                    errorCode = "asr_upstream_rejected";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }
                if (response.Content.Headers.ContentEncoding.Count > 0)
                {
                    status = 502;
                    errorCode = "asr_invalid_response";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var bodyBytes = await ReadBoundedAsync(stream, MaximumResponseBytes, token).ConfigureAwait(false);
                var bodyText = Encoding.UTF8.GetString(bodyBytes);
                var mediaType = response.Content.Headers.ContentType?.MediaType;

                if (!TryExtractTranscriptText(route.Protocol, mediaType, bodyText, out var text))
                {
                    status = 502;
                    errorCode = "asr_invalid_response";
                    return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
                }

                errorCode = null;
                return new(true, Text: text);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                status = 499;
                errorCode = "request_cancelled";
                return new(false, ErrorMessage: "已取消语音转写。");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                status = 504;
                errorCode = "asr_timeout";
                return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
            }
            catch (Exception exception) when (exception is ProviderCredentialUnavailableException or CryptographicException)
            {
                status = 503;
                errorCode = "media_provider_key_unavailable";
                return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                status = 502;
                errorCode = "asr_upstream_failed";
                return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
            }
            catch (Exception)
            {
                status = 500;
                errorCode = "asr_internal_error";
                return new(false, ErrorMessage: MapErrorMessage(status, errorCode));
            }
            finally
            {
                if (attempted && credential is not null)
                {
                    try
                    {
                        var elapsed = watch.ElapsedMilliseconds;
                        var success = status is >= 200 and < 300;
                        await _ledger.RecordAsync(new UsageRecord(
                            Guid.NewGuid().ToString("N"),
                            started,
                            route.PublicModelId,
                            false,
                            status,
                            elapsed,
                            [new UsageAttempt(
                                route.Provider.Id,
                                route.Model.Id,
                                route.UpstreamModelId,
                                status,
                                success,
                                status == 499,
                                UsageTokens.Unknown,
                                null,
                                elapsed,
                                FailureReason: errorCode,
                                ProviderCredentialId: credential.CredentialId)],
                            success
                                ? LogicalRequestStatus.Succeeded
                                : status == 499
                                    ? LogicalRequestStatus.Cancelled
                                    : LogicalRequestStatus.Failed,
                            DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort usage tracking.
                    }
                }
            }
        }
        finally
        {
            _capacity.Release();
        }
    }

    private static bool TryResolveBailianNative(
        GatewayRuntimeSnapshot snapshot,
        string requestedModelId,
        out string? providerId,
        out string? providerModelId)
    {
        providerId = null;
        providerModelId = null;
        foreach (var provider in snapshot.Providers.Values)
        {
            if (!BailianNativeModelResolver.IsProviderAvailable(provider))
                continue;
            if (BailianNativeModelResolver.TryResolve(
                    snapshot,
                    provider,
                    BailianNativeModelCatalog.Transcription,
                    requestedModelId,
                    out var model))
            {
                providerId = provider.Id;
                providerModelId = model?.Id ?? requestedModelId;
                return true;
            }
        }

        return false;
    }

    private static DirectAsrRoute? ResolveDirectRoute(GatewayCatalogSnapshot catalog, string publicModelId)
    {
        if (publicModelId is not { Length: > 0 and <= 128 } || publicModelId.Any(char.IsControl))
            return null;

        var exposed = catalog.GetEnabledModels()
            .FirstOrDefault(item => string.Equals(item.PublicModelId, publicModelId, StringComparison.OrdinalIgnoreCase))
            ?? catalog.GetInternalModels()
                .FirstOrDefault(item => string.Equals(item.PublicModelId, publicModelId, StringComparison.OrdinalIgnoreCase));
        if (exposed?.DirectMapping is not { IsEnabled: true } direct)
            return null;

        if (catalog.FindById(direct.ProviderModelId) is not { IsEnabled: true } model ||
            (model.PrimaryModelType != ModelType.SpeechRecognition && !model.ModelTypes.Contains(ModelType.SpeechRecognition)))
            return null;

        if (catalog.FindProviderById(model.ProviderId) is not { IsEnabled: true } provider ||
            !SpecialModelEndpointPolicy.SupportsApiKeyDispatch(provider.Kind))
            return null;

        var protocol = model.ProtocolOverride ?? UpstreamProtocol.OpenAiTranscriptions;
        Uri? endpoint;
        if (protocol is UpstreamProtocol.BailianTranscriptions or UpstreamProtocol.BailianAudio3Transcriptions or UpstreamProtocol.BailianAudio4Transcriptions or UpstreamProtocol.MiMoTranscriptions)
        {
            if (VendorModelProtocols.Find(protocol) is not { } vendor ||
                !VendorModelProtocols.TryResolve(vendor, provider.BaseUrl, out endpoint))
                return null;
        }
        else if (protocol == UpstreamProtocol.OpenAiTranscriptions)
        {
            if (!CompatibleModelProtocolPolicy.TryResolve(ModelType.SpeechRecognition, provider.BaseUrl, out endpoint))
                return null;
        }
        else
        {
            return null;
        }

        return new DirectAsrRoute(
            exposed.PublicModelId,
            provider,
            model,
            direct.ResolveModelId(model),
            protocol,
            endpoint!);
    }

    private static ByteArrayContent CreateJsonContent(object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static HttpRequestMessage CreateRequest(DirectAsrRoute route, byte[] waveBytes)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route.Endpoint);
        var defaults = route.Model.DefaultParameters;
        if (route.Protocol is UpstreamProtocol.BailianAudio3Transcriptions or UpstreamProtocol.BailianAudio4Transcriptions)
        {
            var parameters = new Dictionary<string, object>
            {
                ["format"] = defaults?.Format ?? "wav",
                ["sample_rate"] = defaults?.SampleRate ?? 16000
            };
            if (defaults?.LanguageHints is { Count: > 0 } hints)
                parameters["language_hints"] = hints;
            if (route.Protocol == UpstreamProtocol.BailianAudio4Transcriptions)
            {
                if (!string.IsNullOrWhiteSpace(defaults?.Language))
                    parameters["language"] = defaults.Language;
                if (defaults?.EnableItn is { } enableItn)
                    parameters["enable_itn"] = enableItn;
                if (defaults?.EnableDiarization is { } enableDiarization)
                    parameters["enable_diarization"] = enableDiarization;
            }

            request.Content = CreateJsonContent(new
            {
                model = route.UpstreamModelId,
                input = new
                {
                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = new[]
                            {
                                new
                                {
                                    type = "input_audio",
                                    input_audio = new
                                    {
                                        data = "data:audio/wav;base64," + Convert.ToBase64String(waveBytes)
                                    }
                                }
                            }
                        }
                    }
                },
                parameters
            });
            return request;
        }

        if (route.Protocol == UpstreamProtocol.BailianTranscriptions)
        {
            var asrOptions = new Dictionary<string, object>
            {
                ["enable_itn"] = defaults?.EnableItn ?? true
            };
            if (!string.IsNullOrWhiteSpace(defaults?.Language))
                asrOptions["language"] = defaults.Language;

            request.Content = CreateJsonContent(new
            {
                model = route.UpstreamModelId,
                input = new
                {
                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = new[]
                            {
                                new { audio = "data:audio/wav;base64," + Convert.ToBase64String(waveBytes) }
                            }
                        }
                    }
                },
                parameters = new
                {
                    asr_options = asrOptions
                }
            });
            return request;
        }

        if (route.Protocol == UpstreamProtocol.MiMoTranscriptions)
        {
            var body = new Dictionary<string, object>
            {
                ["model"] = route.UpstreamModelId,
                ["stream"] = false,
                ["messages"] = new[]
                {
                    new
                    {
                        role = "user",
                        content = new[]
                        {
                            new
                            {
                                type = "input_audio",
                                input_audio = new
                                {
                                    data = "data:audio/wav;base64," + Convert.ToBase64String(waveBytes)
                                }
                            }
                        }
                    }
                }
            };
            if (!string.IsNullOrWhiteSpace(defaults?.Language))
                body["asr_options"] = new { language = defaults.Language };

            request.Content = CreateJsonContent(body);
            return request;
        }

        var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(route.UpstreamModelId, Encoding.UTF8), "model");
        multipart.Add(new StringContent("json", Encoding.UTF8), "response_format");
        var audio = new ByteArrayContent(waveBytes);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        multipart.Add(audio, "file", "voice.wav");
        request.Content = multipart;
        return request;
    }

    internal static bool TryExtractTranscriptText(
        UpstreamProtocol protocol,
        string? mediaType,
        string body,
        out string text)
    {
        text = string.Empty;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        if (protocol == UpstreamProtocol.OpenAiTranscriptions &&
            mediaType is not null &&
            mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            text = body.Trim();
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 24 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (protocol == UpstreamProtocol.OpenAiTranscriptions)
            {
                if (root.TryGetProperty("text", out var textNode) && textNode.ValueKind == JsonValueKind.String)
                {
                    text = textNode.GetString()?.Trim() ?? string.Empty;
                    return true;
                }
                return false;
            }

            if (protocol is UpstreamProtocol.BailianTranscriptions or UpstreamProtocol.BailianAudio3Transcriptions or UpstreamProtocol.BailianAudio4Transcriptions)
            {
                if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object)
                {
                    if (TryReadChoiceContent(output, out text))
                        return true;
                    if (output.TryGetProperty("text", out var outputText) && outputText.ValueKind == JsonValueKind.String)
                    {
                        text = outputText.GetString()?.Trim() ?? string.Empty;
                        return true;
                    }
                }
                return false;
            }

            if (protocol == UpstreamProtocol.MiMoTranscriptions)
                return TryReadChoiceContent(root, out text);

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadChoiceContent(JsonElement container, out string text)
    {
        text = string.Empty;
        if (!container.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
            return false;

        var first = choices[0];
        if (!first.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var content))
            return false;

        if (content.ValueKind == JsonValueKind.String)
        {
            text = content.GetString()?.Trim() ?? string.Empty;
            return true;
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("text", out var part) &&
                    part.ValueKind == JsonValueKind.String)
                {
                    sb.Append(part.GetString());
                }
            }
            text = sb.ToString().Trim();
            return true;
        }

        return false;
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return buffer.ToArray();
            if (buffer.Length + read > maxBytes)
                throw new IOException("ASR response exceeded size limit.");
            buffer.Write(chunk, 0, read);
        }
    }

    internal static string MapErrorMessage(int status, string? code) => status switch
    {
        402 => "ASR 供应商账户余额不足或额度已耗尽（HTTP 402），请检查供应商余额或套餐配置。",
        401 or 403 => "ASR 供应商鉴权失败，请检查该供应商的 API Key 配置。",
        429 => "ASR 服务触发限流或并发已满，请稍后重试。",
        499 => "已取消语音转写。",
        503 => "ASR 供应商凭证不可用，请检查供应商密钥配置。",
        504 => "ASR 语音转写超时，请检查网络或稍后重试。",
        422 when !string.Equals(code, "asr_upstream_rejected", StringComparison.Ordinal)
            => "当前配置的 ASR 模型不可用，请前往「路由」页重新选择。",
        _ => code switch
        {
            "asr_insufficient_balance" => "ASR 供应商账户余额不足或额度已耗尽（HTTP 402），请检查供应商余额或套餐配置。",
            "bailian_token_plan_upstream_auth_rejected" or "asr_auth_rejected" => "ASR 供应商鉴权失败，请检查该供应商的 API Key 配置。",
            "bailian_token_plan_rate_or_credit_limit" or "asr_rate_limited" => "ASR 服务触发限流或额度不足，请稍后重试。",
            "bailian_transcription_invalid_response" or "asr_invalid_response" => "ASR 上游返回了无法解析的响应格式。",
            "asr_upstream_rejected" when status == 400 => "ASR 上游拒绝了请求（HTTP 400），请确认所选协议与模型系列匹配及模型 ID 正确。",
            "asr_upstream_rejected" when status == 404 => "ASR 上游接口或模型不存在（HTTP 404），请检查供应商地址、协议选择与模型 ID。",
            "asr_upstream_rejected" => $"ASR 上游返回错误（HTTP {status}），请检查模型配置或稍后重试。",
            _ => "语音转写失败，请检查 ASR 模型配置和网络连接后重试。"
        }
    };
}

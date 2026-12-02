using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server;

public interface IInspirationPriorityDecisionService
{
    Task<InspirationPriorityDecisionSettings> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task<InspirationPriorityDecisionResult> ExecuteAsync(
        InspirationPriorityDecisionSettings settings,
        InspirationPriorityDecisionInput input,
        string requestId,
        CancellationToken cancellationToken = default);
}

public sealed class InspirationPriorityDecisionService : IInspirationPriorityDecisionService
{
    private const string OpenAiEndpoint = "https://api.openai.com/v1/decisions";
    private const string TypeSafeEndpoint = "https://api.typesafe.ai/v1/systemone";
    private const int MaximumResponseBytes = 1024 * 1024;
    private readonly HttpClient _httpClient;
    private readonly IStoredGatewayConfigurationRepository _configurationRepository;
    private readonly IReversibleSecretProtector _secretProtector;
    private readonly IUsageLedger _usageLedger;
    private readonly TimeSpan _requestTimeout;
    private readonly SystemOneDecisionService? _systemOne;
    private readonly GatewayCatalog? _catalog;

    public InspirationPriorityDecisionService(
        HttpClient httpClient,
        IStoredGatewayConfigurationRepository configurationRepository,
        IReversibleSecretProtector secretProtector,
        IUsageLedger usageLedger,
        TimeSpan? requestTimeout = null,
        SystemOneDecisionService? systemOne = null,
        GatewayCatalog? catalog = null)
    {
        _httpClient = httpClient;
        _configurationRepository = configurationRepository;
        _secretProtector = secretProtector;
        _usageLedger = usageLedger;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        _systemOne = systemOne;
        _catalog = catalog;
        if (_requestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
    }

    public async Task<InspirationPriorityDecisionSettings> GetSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        var json = await _configurationRepository.GetAppSettingAsync(
            InspirationPriorityDecisionSettings.SettingKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
            return InspirationPriorityDecisionSettings.Default;

        try
        {
            var settings = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(json);
            if (settings is null || !Enum.IsDefined(settings.Engine))
                throw new InvalidDataException("灵感优先级决策设置内容无效。");
            return settings.Normalize();
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("灵感优先级决策设置无法解析；请在设置页重新保存。", exception);
        }
    }

    public async Task<InspirationPriorityDecisionResult> ExecuteAsync(
        InspirationPriorityDecisionSettings settings,
        InspirationPriorityDecisionInput input,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        settings = settings.Normalize();
        if (settings.Engine == InspirationPriorityDecisionEngine.BailianSystemOne)
        {
            if (settings.BailianModelId is not { } id || _catalog?.FindById(id) is not { IsEnabled: true } selected || _systemOne is null)
                throw new InvalidOperationException("百炼判断模型未配置或已停用，请在设置页重新选择。");
            var payload = InspirationPriorityDecisionRequestBuilder.BuildBailianJson(selected.ModelId, input);
            var outcome = await _systemOne.ExecuteInternalAsync(id, payload, requestId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!outcome.IsSuccess)
                throw new HttpRequestException($"百炼优先级判断失败（HTTP {outcome.StatusCode}，{outcome.ErrorCode}）。");
            return InspirationPriorityDecisionRequestBuilder.ParseBailianResponse(outcome.Body!, selected.ModelId);
        }
        var (endpoint, model, protectedKey, engine, requestJson) = settings.Engine switch
        {
            InspirationPriorityDecisionEngine.OpenAiDecisions =>
                (OpenAiEndpoint, settings.OpenAiModel, settings.OpenAiApiKeyProtected, "openai_decisions",
                    InspirationPriorityDecisionRequestBuilder.BuildOpenAiJson(settings.OpenAiModel, input)),
            InspirationPriorityDecisionEngine.TypeSafeSystemOne =>
                (TypeSafeEndpoint, settings.TypeSafeModel, settings.TypeSafeApiKeyProtected, "typesafe_system_one",
                    InspirationPriorityDecisionRequestBuilder.BuildTypeSafeJson(settings.TypeSafeModel, input)),
            _ => throw new InvalidOperationException("当前优先级引擎未配置原生决策 API。")
        };

        if (string.IsNullOrWhiteSpace(protectedKey))
            throw new InvalidOperationException(settings.Engine == InspirationPriorityDecisionEngine.OpenAiDecisions
                ? "尚未配置 OpenAI Decisions API Key。"
                : "尚未配置 TypeSafe API Key。");

        var apiKey = _secretProtector.Unprotect(protectedKey);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("已保存的优先级决策 API Key 为空，请在设置页更新。");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");
        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        HttpResponseMessage? response = null;
        var statusCode = 0;
        InspirationPriorityDecisionResult? result = null;
        long? inputTokens = null;
        long? outputTokens = null;
        using var deadlineCancellation = new CancellationTokenSource(_requestTimeout);
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, deadlineCancellation.Token);
        try
        {
            response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, requestCancellation.Token).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            var responseJson = await ReadBoundedAsync(response.Content, requestCancellation.Token).ConfigureAwait(false);
            (inputTokens, outputTokens) = InspirationPriorityDecisionRequestBuilder.ParseReportedUsage(responseJson);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"优先级决策服务返回 HTTP {statusCode}。");

            result = settings.Engine == InspirationPriorityDecisionEngine.OpenAiDecisions
                ? InspirationPriorityDecisionRequestBuilder.ParseOpenAiResponse(responseJson, model)
                : InspirationPriorityDecisionRequestBuilder.ParseTypeSafeResponse(responseJson, model);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            statusCode = 499;
            throw;
        }
        catch (OperationCanceledException exception) when (deadlineCancellation.IsCancellationRequested)
        {
            statusCode = 504;
            throw new TimeoutException("优先级决策服务请求超过截止时间。", exception);
        }
        catch
        {
            if (statusCode == 0 || statusCode is >= 200 and < 300 && result is null)
                statusCode = 502;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            try
            {
                var finalStatus = statusCode == 0 ? 502 : statusCode;
                var wasCancelled = finalStatus == 499;
                var actualModel = result?.Model ?? model;
                var usageTokens = new UsageTokens(inputTokens, null, null,
                    outputTokens, null,
                    inputTokens is { } measuredInput && outputTokens is { } measuredOutput
                        ? measuredInput + measuredOutput
                        : null);
                await _usageLedger.RecordAsync(new UsageRecord(
                    requestId,
                    startedAt,
                    $"inspiration-priority-{engine}",
                    false,
                    finalStatus,
                    stopwatch.ElapsedMilliseconds,
                    [
                        new UsageAttempt(
                            $"native-decision-{engine}",
                            actualModel,
                            actualModel,
                            finalStatus,
                            result is not null,
                            wasCancelled,
                            usageTokens,
                            null,
                            stopwatch.ElapsedMilliseconds,
                            FailureReason: result is null ? "priority_decision_failed" : null)
                    ],
                    result is not null
                        ? LogicalRequestStatus.Succeeded
                        : wasCancelled
                            ? LogicalRequestStatus.Cancelled
                            : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Usage accounting is best-effort and must not mask the decision result.
            }
            response?.Dispose();
        }
    }

    private static async Task<string> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("优先级决策服务响应超过 1 MiB 限制。");
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (destination.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("优先级决策服务响应超过 1 MiB 限制。");
            destination.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(destination.GetBuffer(), 0, checked((int)destination.Length));
    }
}

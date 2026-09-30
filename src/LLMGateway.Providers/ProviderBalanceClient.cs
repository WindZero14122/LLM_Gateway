using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LLMGateway.Providers;

public enum ProviderBalanceKind
{
    DeepSeek,
    Moonshot,
    SiliconFlow,
    OpenRouter,
    MiniMax
}

public sealed record ProviderBalanceValue(string Label, decimal Amount, string Currency = "");

public sealed record ProviderBalanceSnapshot(
    DateTimeOffset FetchedAtUtc,
    IReadOnlyList<ProviderBalanceValue> Values,
    string? StatusText = null);

public sealed class ProviderBalanceQueryException(string code, string message) : Exception(message)
{
    public string Code { get; } = string.IsNullOrWhiteSpace(code)
        ? throw new ArgumentException("An error code is required.", nameof(code))
        : code;
}

/// <summary>
/// Reads account-balance data only from vendor-documented, fixed HTTPS endpoints.
/// A configured compatible Base URL is used only to identify the vendor; it is
/// never used as the destination for a credential-bearing balance request.
/// </summary>
public sealed class ProviderBalanceClient(HttpClient httpClient)
{
    private const int MaximumResponseBytes = 64 * 1024;
    private const int MaximumCustomEndpointLength = 2048;
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    public static bool TryValidateCustomEndpoint(string? endpoint, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > MaximumCustomEndpointLength ||
            !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps || !parsed.IsDefaultPort ||
            !string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Fragment) ||
            parsed.HostNameType != UriHostNameType.Dns ||
            parsed.IsLoopback || string.Equals(parsed.DnsSafeHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
            parsed.DnsSafeHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            parsed.DnsSafeHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static bool TryResolve(string? baseUrl, out ProviderBalanceKind kind)
    {
        kind = default;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        kind = uri.IdnHost.ToLowerInvariant() switch
        {
            "api.deepseek.com" => ProviderBalanceKind.DeepSeek,
            "api.moonshot.cn" or "api.moonshot.ai" => ProviderBalanceKind.Moonshot,
            "api.siliconflow.com" or "api.siliconflow.cn" => ProviderBalanceKind.SiliconFlow,
            "openrouter.ai" => ProviderBalanceKind.OpenRouter,
            "api.minimax.io" or "api.minimaxi.com" => ProviderBalanceKind.MiniMax,
            _ => (ProviderBalanceKind)(-1)
        };

        return Enum.IsDefined(kind);
    }

    public static string GetSupportHint(string? baseUrl)
    {
        if (!TryResolve(baseUrl, out var kind))
        {
            return "未找到该供应商可验证的官方账户余额查询接口。";
        }

        return kind switch
        {
            ProviderBalanceKind.OpenRouter => "OpenRouter 余额查询需要 Management Key。",
            ProviderBalanceKind.MiniMax => "MiniMax 仅支持 sk-api- 开头的 Secret API Key 查询账户余额。",
            _ => "从供应商官方接口读取；与网关本地用量估算分开。"
        };
    }

    public async Task<ProviderBalanceSnapshot> GetBalanceAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken = default,
        string? customEndpointUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ProviderBalanceKind? kind = null;
        Uri uri;
        if (!string.IsNullOrWhiteSpace(customEndpointUrl))
        {
            if (!TryValidateCustomEndpoint(customEndpointUrl, out var customUri))
            {
                throw new ProviderBalanceQueryException("provider_balance_custom_endpoint_invalid", "The custom balance endpoint must be an HTTPS URL on the standard port without credentials or a fragment.");
            }

            uri = customUri!;
        }
        else
        {
            if (!TryResolve(baseUrl, out var resolvedKind))
            {
                throw new ProviderBalanceQueryException("provider_balance_unsupported", "No documented balance endpoint is available for this provider.");
            }

            kind = resolvedKind;
            if (resolvedKind == ProviderBalanceKind.MiniMax && !apiKey.StartsWith("sk-api-", StringComparison.Ordinal))
            {
                throw new ProviderBalanceQueryException("provider_balance_minimax_secret_key_required", "MiniMax account-balance queries require a Secret API Key.");
            }

            uri = BuildOfficialEndpoint(resolvedKind, new Uri(baseUrl, UriKind.Absolute).IdnHost);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var code = kind == ProviderBalanceKind.OpenRouter
                ? "provider_balance_management_key_required"
                : "provider_balance_auth_failed";
            throw new ProviderBalanceQueryException(code, "The provider rejected the balance-query credential.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderBalanceQueryException("provider_balance_upstream_error", $"The provider returned HTTP {(int)response.StatusCode}.");
        }

        var body = await ReadBoundedBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
        return kind is { } officialKind
            ? Parse(officialKind, body, DateTimeOffset.UtcNow)
            : ParseCommonBalanceFields(body, DateTimeOffset.UtcNow);
    }

    public static ProviderBalanceSnapshot ParseCommonBalanceFields(string body, DateTimeOffset fetchedAtUtc)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException();
            }

            var fields = new (string Name, string Label)[]
            {
                ("available_balance", "可用余额"), ("availableBalance", "可用余额"),
                ("available", "可用余额"),
                ("remaining_balance", "剩余余额"), ("remainingBalance", "剩余余额"),
                ("remaining", "剩余余额"),
                ("balance", "账户余额"), ("total_balance", "总余额"), ("totalBalance", "总余额"),
                ("credits", "余额"), ("credit", "余额"), ("amount", "余额"),
                ("quota", "额度"), ("total", "总额")
            };
            var values = new List<ProviderBalanceValue>();
            var seenLabels = new HashSet<string>(StringComparer.Ordinal);
            var currency = TryFindString(document.RootElement, "currency", 0, out var detectedCurrency)
                ? detectedCurrency
                : string.Empty;
            foreach (var (name, label) in fields)
            {
                if (TryFindNumericValue(document.RootElement, name, 0, out var amount) && seenLabels.Add(label))
                {
                    values.Add(new ProviderBalanceValue(label, amount, currency));
                }
            }

            if (values.Count == 0)
            {
                throw new JsonException();
            }

            return new ProviderBalanceSnapshot(fetchedAtUtc, values);
        }
        catch (JsonException)
        {
            throw new ProviderBalanceQueryException("provider_balance_response_invalid", "The custom endpoint response did not contain a recognized balance field.");
        }
    }

    private static bool TryFindNumericValue(JsonElement element, string propertyName, int depth, out decimal value)
    {
        value = 0;
        if (depth > 6 || element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (element.TryGetProperty(propertyName, out var property) && TryReadDecimal(property, out value))
        {
            return true;
        }

        foreach (var child in element.EnumerateObject())
        {
            if (child.Value.ValueKind == JsonValueKind.Object && TryFindNumericValue(child.Value, propertyName, depth + 1, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindString(JsonElement element, string propertyName, int depth, out string value)
    {
        value = string.Empty;
        if (depth > 6 || element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
        {
            value = property.GetString()!.Trim();
            return true;
        }

        foreach (var child in element.EnumerateObject())
        {
            if (child.Value.ValueKind == JsonValueKind.Object && TryFindString(child.Value, propertyName, depth + 1, out value))
            {
                return true;
            }
        }

        return false;
    }

    public static ProviderBalanceSnapshot Parse(ProviderBalanceKind kind, string body, DateTimeOffset fetchedAtUtc)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException();
            }

            return kind switch
            {
                ProviderBalanceKind.DeepSeek => ParseDeepSeek(root, fetchedAtUtc),
                ProviderBalanceKind.Moonshot => ParseMoonshot(root, fetchedAtUtc),
                ProviderBalanceKind.SiliconFlow => ParseSiliconFlow(root, fetchedAtUtc),
                ProviderBalanceKind.OpenRouter => ParseOpenRouter(root, fetchedAtUtc),
                ProviderBalanceKind.MiniMax => ParseMiniMax(root, fetchedAtUtc),
                _ => throw new ProviderBalanceQueryException("provider_balance_response_invalid", "The provider returned an unsupported balance format.")
            };
        }
        catch (JsonException)
        {
            throw new ProviderBalanceQueryException("provider_balance_response_invalid", "The provider returned an invalid balance response.");
        }
    }

    private static Uri BuildOfficialEndpoint(ProviderBalanceKind kind, string configuredHost)
    {
        var host = configuredHost.ToLowerInvariant();
        var path = kind switch
        {
            ProviderBalanceKind.DeepSeek => "/user/balance",
            ProviderBalanceKind.Moonshot => "/v1/users/me/balance",
            ProviderBalanceKind.SiliconFlow => "/v1/user/info",
            ProviderBalanceKind.OpenRouter => "/api/v1/credits",
            ProviderBalanceKind.MiniMax => "/account/query_balance",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var endpointHost = kind == ProviderBalanceKind.OpenRouter ? "openrouter.ai" : host;
        return new UriBuilder(Uri.UriSchemeHttps, endpointHost) { Path = path }.Uri;
    }

    private static ProviderBalanceSnapshot ParseDeepSeek(JsonElement root, DateTimeOffset fetchedAtUtc)
    {
        var values = new List<ProviderBalanceValue>();
        if (root.TryGetProperty("balance_infos", out var infos) && infos.ValueKind == JsonValueKind.Array)
        {
            foreach (var info in infos.EnumerateArray())
            {
                if (info.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var currency = ReadString(info, "currency") ?? string.Empty;
                AddValue(values, info, "total_balance", "可用余额", currency);
                AddValue(values, info, "granted_balance", "赠送余额", currency);
                AddValue(values, info, "topped_up_balance", "充值余额", currency);
            }
        }

        var status = TryReadBoolean(root, "is_available", out var available)
            ? available ? "API 调用可用" : "API 余额不足，调用不可用"
            : null;
        return RequireValues(values, fetchedAtUtc, status);
    }

    private static ProviderBalanceSnapshot ParseMoonshot(JsonElement root, DateTimeOffset fetchedAtUtc)
    {
        if (TryReadInt32(root, "code", out var code) && code != 0 ||
            TryReadBoolean(root, "status", out var status) && !status)
        {
            throw new ProviderBalanceQueryException("provider_balance_upstream_error", "The provider returned a balance-query error.");
        }

        var data = GetObject(root, "data");
        var values = new List<ProviderBalanceValue>();
        AddValue(values, data, "available_balance", "可用余额", "CNY");
        AddValue(values, data, "voucher_balance", "代金券余额", "CNY");
        AddValue(values, data, "cash_balance", "现金余额", "CNY");
        return RequireValues(values, fetchedAtUtc);
    }

    private static ProviderBalanceSnapshot ParseSiliconFlow(JsonElement root, DateTimeOffset fetchedAtUtc)
    {
        var data = GetObject(root, "data");
        var values = new List<ProviderBalanceValue>();
        AddValue(values, data, "balance", "账户余额");
        AddValue(values, data, "chargeBalance", "充值余额");
        AddValue(values, data, "totalBalance", "总余额");
        return RequireValues(values, fetchedAtUtc);
    }

    private static ProviderBalanceSnapshot ParseOpenRouter(JsonElement root, DateTimeOffset fetchedAtUtc)
    {
        var data = GetObject(root, "data");
        if (!TryReadDecimal(data, "total_credits", out var totalCredits) ||
            !TryReadDecimal(data, "total_usage", out var totalUsage))
        {
            throw new JsonException();
        }

        return new ProviderBalanceSnapshot(
            fetchedAtUtc,
            [
                new("可用余额", totalCredits - totalUsage, "Credits"),
                new("购买总额", totalCredits, "Credits"),
                new("累计使用", totalUsage, "Credits")
            ]);
    }

    private static ProviderBalanceSnapshot ParseMiniMax(JsonElement root, DateTimeOffset fetchedAtUtc)
    {
        var baseResponse = GetObject(root, "base_resp");
        if (TryReadInt32(baseResponse, "status_code", out var statusCode) && statusCode != 0)
        {
            throw new ProviderBalanceQueryException("provider_balance_upstream_error", "MiniMax rejected the account-balance query.");
        }

        var values = new List<ProviderBalanceValue>();
        AddValue(values, root, "available_amount", "可用余额");
        AddValue(values, root, "cash_balance", "现金余额");
        AddValue(values, root, "voucher_balance", "代金券余额");
        AddValue(values, root, "credit_balance", "授信余额");
        AddValue(values, root, "owed_amount", "欠费金额");
        return RequireValues(values, fetchedAtUtc);
    }

    private static ProviderBalanceSnapshot RequireValues(
        List<ProviderBalanceValue> values,
        DateTimeOffset fetchedAtUtc,
        string? statusText = null)
    {
        if (values.Count == 0 && string.IsNullOrWhiteSpace(statusText))
        {
            throw new JsonException();
        }

        return new ProviderBalanceSnapshot(fetchedAtUtc, values, statusText);
    }

    private static void AddValue(
        ICollection<ProviderBalanceValue> values,
        JsonElement source,
        string propertyName,
        string label,
        string currency = "")
    {
        if (TryReadDecimal(source, propertyName, out var value))
        {
            values.Add(new ProviderBalanceValue(label, value, currency));
        }
    }

    private static JsonElement GetObject(JsonElement source, string propertyName)
        => source.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : default;

    private static string? ReadString(JsonElement source, string propertyName)
        => source.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryReadDecimal(JsonElement source, string propertyName, out decimal value)
    {
        value = default;
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(propertyName, out var element))
        {
            return false;
        }

        return TryReadDecimal(element, out value);
    }

    private static bool TryReadDecimal(JsonElement element, out decimal value)
    {
        value = default;

        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetDecimal(out value);
        }

        return element.ValueKind == JsonValueKind.String &&
               decimal.TryParse(element.GetString(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadBoolean(JsonElement source, string propertyName, out bool value)
    {
        value = default;
        if (source.ValueKind != JsonValueKind.Object ||
            !source.TryGetProperty(propertyName, out var element) ||
            element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = element.GetBoolean();
        return true;
    }

    private static bool TryReadInt32(JsonElement source, string propertyName, out int value)
    {
        value = default;
        return source.ValueKind == JsonValueKind.Object &&
               source.TryGetProperty(propertyName, out var element) &&
               element.ValueKind == JsonValueKind.Number &&
               element.TryGetInt32(out value);
    }

    private static async Task<string> ReadBoundedBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
        {
            throw new ProviderBalanceQueryException("provider_balance_response_too_large", "The provider balance response exceeded the expected size.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaximumResponseBytes)
            {
                throw new ProviderBalanceQueryException("provider_balance_response_too_large", "The provider balance response exceeded the expected size.");
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }
}

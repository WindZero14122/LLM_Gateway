using System.Net.Http;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Text.Json;

namespace LLMGateway.Providers;

public sealed record ProviderTransportDiagnostic(
    string FailureKind,
    int? HttpStatus,
    string Detail,
    string? DiagnosticCode = null,
    string? ErrorType = null,
    string? HttpRequestError = null,
    IReadOnlyList<string>? ExceptionTypes = null,
    IReadOnlyList<int>? HResults = null);

public static class ProviderTransportFailureClassifier
{
    private static readonly TimeSpan DirectResponsesTlsRetryDelay = TimeSpan.FromMilliseconds(250);

    public static ProviderTransportDiagnostic Classify(Exception ex, CancellationToken callerToken = default)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var chain = GetExceptionChain(ex);
        var errorName = chain.OfType<HttpRequestException>().Select(static item => item.HttpRequestError.ToString()).FirstOrDefault();
        var kind = errorName switch
        {
            "NameResolutionError" => "dns",
            "ProxyTunnelError" => "proxy_tunnel",
            "SecureConnectionError" => "tls",
            "ConnectionError" => "connect",
            "ResponseEnded" => "connect",
            _ => ClassifyFallback(chain, callerToken)
        };

        return new ProviderTransportDiagnostic(
            kind,
            null,
            DetailFor(kind),
            HttpRequestError: SafeEnumName(errorName),
            ExceptionTypes: chain.Select(static item => item.GetType().Name).Distinct(StringComparer.Ordinal).Take(6).ToArray(),
            HResults: chain.Select(static item => item.HResult).Distinct().Take(6).ToArray());
    }

    public static ProviderTransportDiagnostic FromHttp(int statusCode, string? body)
    {
        var diagnosticCode = default(string);
        var errorType = default(string);
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                    {
                        diagnosticCode = AllowedCode(code.GetString());
                    }
                    if (error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                    {
                        errorType = AllowedType(type.GetString());
                    }
                }
            }
            catch (JsonException)
            {
                // Error bodies are untrusted diagnostics and are deliberately not retained.
            }
        }

        var success = statusCode is >= 200 and <= 299;
        var kind = success ? "none" : "http_error";
        return new ProviderTransportDiagnostic(kind, statusCode, DetailFor(kind), diagnosticCode, errorType);
    }

    public static bool ShouldRetryDirectResponsesTls(Exception exception, int attemptIndex)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return attemptIndex == 1 && IsDirectResponsesTlsSocketReset(exception);
    }

    public static string DescribeDirectResponsesFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return IsDirectResponsesTlsSocketReset(exception)
            ? "tls_socket_reset"
            : HasSecureConnectionError(exception) && HasAuthenticationError(exception)
                ? "tls_authentication_failed"
                : HasSecureConnectionError(exception)
                    ? "tls_unclassified"
                    : CommandCodeRequestPolicy.GetTransportFailureReason(exception);
    }

    public static TimeSpan GetDirectResponsesTlsRetryDelay() => DirectResponsesTlsRetryDelay;

    private static bool IsDirectResponsesTlsSocketReset(Exception exception)
    {
        if (exception is not HttpRequestException { StatusCode: null } root ||
            root.HttpRequestError != HttpRequestError.SecureConnectionError)
        {
            return false;
        }

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException or OperationCanceledException) return false;
            if (current is SocketException socket && IsTransientSocketError(socket.SocketErrorCode)) return true;
        }

        return false;
    }

    private static bool HasSecureConnectionError(Exception exception)
        => exception is HttpRequestException { StatusCode: null } root &&
           root.HttpRequestError == HttpRequestError.SecureConnectionError;

    private static bool HasAuthenticationError(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException) return true;
        }

        return false;
    }

    private static bool IsTransientSocketError(SocketError error)
        => error is SocketError.ConnectionReset or SocketError.ConnectionAborted or
            SocketError.NetworkReset or SocketError.TimedOut or SocketError.TryAgain;

    private static string ClassifyFallback(IReadOnlyList<Exception> chain, CancellationToken callerToken)
    {
        if (chain.Any(static item => item is OperationCanceledException))
        {
            return callerToken.IsCancellationRequested ? "cancelled" : "timeout";
        }
        if (chain.Any(static item => item is SocketException socket && socket.SocketErrorCode == SocketError.HostNotFound))
        {
            return "dns";
        }
        if (chain.Any(static item => item is AuthenticationException))
        {
            return "tls";
        }
        if (chain.Any(static item => item is HttpRequestException) && chain.Any(static item => item is IOException) &&
            chain.Any(static item => ContainsTlsHandshakeHint(item.Message)))
        {
            return "tls";
        }
        if (chain.Any(static item => item is SocketException))
        {
            return "connect";
        }
        return "unknown";
    }

    private static IReadOnlyList<Exception> GetExceptionChain(Exception ex)
    {
        var result = new List<Exception>(6);
        for (var current = ex; current is not null && result.Count < 6; current = current.InnerException!)
        {
            result.Add(current);
        }
        return result;
    }

    private static string? SafeEnumName(string? value)
        => value is not null && value.Length <= 48 && value.All(static character => char.IsAsciiLetterOrDigit(character)) ? value : null;

    private static string? AllowedCode(string? value)
    {
        string[] allowed =
        [
            "invalid_request_error", "invalid_model", "model_not_found", "unsupported_model",
            "authentication_error", "invalid_api_key", "permission_error", "insufficient_quota",
            "rate_limit_error", "server_error", "api_error", "service_unavailable",
            "context_length_exceeded", "content_policy_violation", "unsupported_parameter",
            "unsupported_value", "missing_required_parameter", "tool_call_failed",
            "cmd_zdr_no_providers", "cmd_zdr_provider_unsupported"
        ];
        return allowed.Contains(value, StringComparer.OrdinalIgnoreCase) ? value : null;
    }

    private static string? AllowedType(string? value)
    {
        string[] allowed =
        [
            "invalid_request_error", "authentication_error", "permission_error", "rate_limit_error",
            "server_error", "api_error", "insufficient_quota", "service_unavailable"
        ];
        return allowed.Contains(value, StringComparer.OrdinalIgnoreCase) ? value : null;
    }

    private static bool ContainsTlsHandshakeHint(string message)
        => message.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
           message.Contains("TLS", StringComparison.OrdinalIgnoreCase) ||
           message.Contains("handshake", StringComparison.OrdinalIgnoreCase) ||
           message.Contains("secure channel", StringComparison.OrdinalIgnoreCase) ||
           message.Contains("secure connection", StringComparison.OrdinalIgnoreCase);

    private static string DetailFor(string kind) => kind switch
    {
        "none" => "上游 HTTP 请求成功。",
        "dns" => "DNS 解析失败，未能找到上游主机。",
        "connect" => "无法连接到上游服务器。",
        "proxy_tunnel" => "代理隧道建立失败。",
        "tls" => "TLS 握手未完成，连接被提前关闭。",
        "timeout" => "请求等待超时。",
        "cancelled" => "请求已由调用方取消。",
        "http_error" => "上游返回了 HTTP 错误响应。",
        "protocol_parse" => "无法解析上游协议响应。",
        _ => "网络请求失败，原因无法分类。"
    };
}

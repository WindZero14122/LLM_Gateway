using System.Text.Json;
using System.Text;
using LLMGateway.Infrastructure;

namespace LLMGateway.Server;

/// <summary>
/// Appends request/response bodies as JSON lines to
/// the gateway data directory's request-bodies.log. Only active when the
/// "详细请求记录" switch in App settings is on (设计指标 §49); it is meant for
/// temporary protocol debugging, never persisted to the usage ledger.
/// </summary>
internal static class DetailedBodyLogger
{
    private const long MaxLoggedBodyBytes = 256_000; // 256 KB
    private const long MaxLogFileBytes = 32 * 1024 * 1024;

    public static async Task WriteAsync(
        string publicModelId,
        string providerId,
        string upstreamModelId,
        string requestJson,
        int statusCode,
        bool isStreaming,
        string? responseBody,
        CancellationToken cancellationToken = default,
        IDataDirectoryProvider? dataDirectories = null)
    {
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                at = DateTimeOffset.UtcNow,
                publicModelId,
                providerId,
                upstreamModelId,
                statusCode,
                isStreaming,
                request = Truncate(RedactVideoDataUrls(requestJson)),
                response = string.IsNullOrWhiteSpace(responseBody) ? null : Truncate(RedactVideoDataUrls(responseBody))
            });
            await RollingFileLogger.AppendLineAsync(
                dataDirectories ?? GatewayDataDirectories.Default,
                "request-bodies.log",
                line,
                MaxLogFileBytes,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 正文记录是调试辅助，失败不影响请求。
        }
    }

    private static string Truncate(string value)
        => value.Length <= MaxLoggedBodyBytes ? value : value[..(int)MaxLoggedBodyBytes] + "\n…[truncated]";

    internal static string RedactVideoDataUrls(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                WriteRedacted(writer, document.RootElement);
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (JsonException)
        {
            // A partial or malformed payload cannot be reliably inspected. Never
            // fall back to logging its raw bytes, which may contain media or keys.
            return "[body omitted: invalid JSON]";
        }
    }

    private static bool IsCredentialField(string name)
        => name.Length <= 64 &&
            string.Concat(name.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant() is
                "authorization" or "proxyauthorization" or "cookie" or "setcookie" or "apikey" or "xapikey" or
                "accesstoken" or "refreshtoken" or "idtoken" or "oauthtoken" or "clientsecret" or "password";

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement element, bool videoContext = false, bool inlineData = false)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            videoContext |= element.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() is "video_url" or "input_video";
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (IsCredentialField(property.Name))
                {
                    writer.WriteStringValue("[redacted credential field]");
                }
                else if (inlineData && property.Name == "data")
                {
                    writer.WriteStringValue("[redacted inline media]");
                }
                else
                {
                    WriteRedacted(writer, property.Value,
                        videoContext || property.Name is "video_url" or "input_video",
                        property.Name is "inlineData" or "inline_data");
                }
            }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray()) WriteRedacted(writer, item, videoContext, inlineData);
            writer.WriteEndArray();
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString()!;
            if (text.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("data:;base64,", StringComparison.OrdinalIgnoreCase) ||
                (videoContext && text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
            {
                writer.WriteStringValue("[redacted video data URL]");
            }
            else if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
                (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)))
            {
                var safeUri = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri;
                writer.WriteStringValue(safeUri.AbsoluteUri + "[redacted URL credentials/query/fragment]");
            }
            else
            {
                writer.WriteStringValue(text);
            }
        }
        else
        {
            element.WriteTo(writer);
        }
    }
}

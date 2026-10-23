using System.Text.Json;
using System.Text;
using LLMGateway.Infrastructure;

namespace LLMGateway.Server;

/// <summary>
/// Appends request/response bodies as JSON lines to
/// %LOCALAPPDATA%\LLMGateway\request-bodies.log. Only active when the
/// "详细请求记录" switch in App settings is on (设计指标 §49); it is meant for
/// temporary protocol debugging, never persisted to the usage ledger.
/// </summary>
internal static class DetailedBodyLogger
{
    private const long MaxLoggedBodyBytes = 1_000_000;
    private const long MaxLogFileBytes = 32 * 1024 * 1024;

    public static async Task WriteAsync(
        string publicModelId,
        string providerId,
        string upstreamModelId,
        string requestJson,
        int statusCode,
        bool isStreaming,
        string? responseBody,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var directory = new LocalAppDataDirectoryProvider().DirectoryPath;
            var path = Path.Combine(directory, "request-bodies.log");
            RotateIfOversized(path);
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
            await File.AppendAllTextAsync(path, line + Environment.NewLine, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 正文记录是调试辅助，失败不影响请求。
        }
    }

    /// <summary>超过上限时滚动为 .old（只保留一代），避免长期开启占满磁盘。</summary>
    private static void RotateIfOversized(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < MaxLogFileBytes)
        {
            return;
        }

        var oldPath = path + ".old";
        if (File.Exists(oldPath))
        {
            File.Delete(oldPath);
        }

        File.Move(path, oldPath);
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
                if (inlineData && property.Name == "data")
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

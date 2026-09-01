using System.Text.Json;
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
                request = Truncate(requestJson),
                response = string.IsNullOrWhiteSpace(responseBody) ? null : Truncate(responseBody)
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
}

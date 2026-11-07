using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core.ProjectContext;

namespace LLMGateway.Infrastructure.ProjectContext;

public sealed record DocumentReadResult(
    bool Success,
    string? ErrorCode,
    string? ErrorMessage,
    int Revision,
    string ContentSha256,
    int PageIndex,
    int TotalBytes,
    string Content,
    bool IsComplete,
    string? NextPageToken);

public static class ProjectDocumentReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task<DocumentReadResult> ReadRepositoryDocumentAsync(
        string workspaceRoot,
        string relativePath,
        string? pageToken,
        CancellationToken cancellationToken = default)
    {
        var access = ProjectPathPolicy.ResolveForRead(workspaceRoot, relativePath);
        if (!access.Allowed)
        {
            return new DocumentReadResult(
                false,
                ProjectContextErrorCodes.AccessDenied,
                access.Message ?? "Path access denied.",
                0, string.Empty, 0, 0, string.Empty, true, null);
        }

        var fullPath = access.FullPath!;
        if (!File.Exists(fullPath))
        {
            return new DocumentReadResult(
                false,
                ProjectContextErrorCodes.DocumentUnavailable,
                $"Document file not found at {relativePath}.",
                0, string.Empty, 0, 0, string.Empty, true, null);
        }

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length > ProjectContextConstants.MaxDocumentTotalBytes)
        {
            return new DocumentReadResult(
                false,
                ProjectContextErrorCodes.DocumentTooLarge,
                $"Document exceeds maximum supported size of {ProjectContextConstants.MaxDocumentTotalBytes} bytes.",
                0, string.Empty, 0, 0, string.Empty, true, null);
        }

        byte[] allBytes;
        try
        {
            allBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new DocumentReadResult(
                false,
                ProjectContextErrorCodes.DocumentUnavailable,
                $"Failed to read document file: {ex.Message}",
                0, string.Empty, 0, 0, string.Empty, true, null);
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(allBytes)).ToLowerInvariant();
        return SlicePages(allBytes, sha256, 1, pageToken);
    }

    public static DocumentReadResult ReadGatewayTextDocument(
        string textContent,
        int revision,
        string? pageToken)
    {
        var bytes = Encoding.UTF8.GetBytes(textContent ?? string.Empty);
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return SlicePages(bytes, sha256, revision, pageToken);
    }

    private static DocumentReadResult SlicePages(
        byte[] bytes,
        string sha256,
        int revision,
        string? pageToken)
    {
        var offset = 0;
        var pageIndex = 0;

        if (!string.IsNullOrWhiteSpace(pageToken))
        {
            if (!TryParsePageToken(pageToken, out var tokenSha, out var tokenOffset, out var tokenPageIndex))
            {
                return new DocumentReadResult(
                    false,
                    ProjectContextErrorCodes.InvalidArgument,
                    "Invalid page token format.",
                    revision, sha256, 0, bytes.Length, string.Empty, true, null);
            }

            if (!string.Equals(tokenSha, sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new DocumentReadResult(
                    false,
                    ProjectContextErrorCodes.DocumentChanged,
                    "Document content changed during pagination.",
                    revision, sha256, 0, bytes.Length, string.Empty, true, null);
            }

            offset = tokenOffset;
            pageIndex = tokenPageIndex;
        }

        if (offset >= bytes.Length && bytes.Length > 0)
        {
            return new DocumentReadResult(
                true, null, null, revision, sha256, pageIndex, bytes.Length, string.Empty, true, null);
        }

        var remaining = bytes.Length - offset;
        var pageSize = Math.Min(remaining, ProjectContextConstants.MaxDocumentPageBytes);
        var chunk = new byte[pageSize];
        Buffer.BlockCopy(bytes, offset, chunk, 0, pageSize);

        var contentText = Encoding.UTF8.GetString(chunk);
        var nextOffset = offset + pageSize;
        var isComplete = nextOffset >= bytes.Length;
        var nextPageToken = isComplete ? null : BuildPageToken(sha256, nextOffset, pageIndex + 1);

        return new DocumentReadResult(
            true, null, null, revision, sha256, pageIndex, bytes.Length, contentText, isComplete, nextPageToken);
    }

    public static string BuildPageToken(string sha256, int offset, int pageIndex)
    {
        var raw = $"{sha256}:{offset}:{pageIndex}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    public static bool TryParsePageToken(string token, out string sha256, out int offset, out int pageIndex)
    {
        sha256 = string.Empty;
        offset = 0;
        pageIndex = 0;
        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(token));
            var parts = raw.Split(':');
            if (parts.Length != 3) return false;
            sha256 = parts[0];
            if (!int.TryParse(parts[1], out offset)) return false;
            if (!int.TryParse(parts[2], out pageIndex)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }
}

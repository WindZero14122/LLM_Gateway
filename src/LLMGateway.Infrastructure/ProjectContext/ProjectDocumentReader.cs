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

public sealed record DocumentHashResult(
    bool Success,
    string? ErrorCode,
    string? ErrorMessage,
    string ContentSha256);

public static class ProjectDocumentReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const int FileReadBufferSize = 16 * 1024;

    public static async Task<DocumentReadResult> ReadRepositoryDocumentAsync(
        string workspaceRoot,
        string relativePath,
        string? pageToken,
        CancellationToken cancellationToken = default)
    {
        if (ProjectDocumentPolicy.IsSensitiveRepositoryPath(relativePath))
        {
            return new DocumentReadResult(
                false,
                ProjectContextErrorCodes.AccessDenied,
                "Document path is excluded by project document policy.",
                0, string.Empty, 0, 0, string.Empty, true, null);
        }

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

        byte[] allBytes;
        try
        {
            var boundedRead = await ReadBoundedFileAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (boundedRead.TooLarge)
                return DocumentTooLargeResult();
            allBytes = boundedRead.Content!;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new DocumentReadResult(
                false,
                ProjectContextErrorCodes.DocumentUnavailable,
                "Failed to read the repository document.",
                0, string.Empty, 0, 0, string.Empty, true, null);
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(allBytes)).ToLowerInvariant();
        return SlicePages(allBytes, sha256, 1, pageToken);
    }

    public static async Task<DocumentHashResult> HashRepositoryDocumentAsync(
        string workspaceRoot,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (ProjectDocumentPolicy.IsSensitiveRepositoryPath(relativePath))
            return HashFailure(ProjectContextErrorCodes.AccessDenied, "Document path is excluded by project document policy.");

        var access = ProjectPathPolicy.ResolveForRead(workspaceRoot, relativePath);
        if (!access.Allowed)
            return HashFailure(ProjectContextErrorCodes.AccessDenied, access.Message ?? "Path access denied.");

        var fullPath = access.FullPath!;
        if (!File.Exists(fullPath))
            return HashFailure(ProjectContextErrorCodes.DocumentUnavailable, "Document file is unavailable.");

        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileReadBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > ProjectContextConstants.MaxDocumentTotalBytes)
                return HashFailure(ProjectContextErrorCodes.DocumentTooLarge, TooLargeMessage);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[FileReadBufferSize];
            var totalBytes = 0;
            while (true)
            {
                var remaining = ProjectContextConstants.MaxDocumentTotalBytes - totalBytes;
                var readSize = Math.Min(buffer.Length, remaining + 1);
                var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, readSize), cancellationToken).ConfigureAwait(false);
                if (bytesRead == 0)
                    break;
                if (bytesRead > remaining)
                    return HashFailure(ProjectContextErrorCodes.DocumentTooLarge, TooLargeMessage);

                hash.AppendData(buffer, 0, bytesRead);
                totalBytes += bytesRead;
            }

            return new DocumentHashResult(true, null, null, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return HashFailure(ProjectContextErrorCodes.DocumentUnavailable, "Failed to read the repository document.");
        }
    }

    public static DocumentHashResult HashGatewayTextDocument(string? textContent)
    {
        if (!TryEncodeGatewayText(textContent ?? string.Empty, out var bytes))
            return HashFailure(ProjectContextErrorCodes.DocumentTooLarge, TooLargeMessage);

        return new DocumentHashResult(true, null, null, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    public static DocumentReadResult ReadGatewayTextDocument(
        string textContent,
        int revision,
        string? pageToken)
    {
        if (!TryEncodeGatewayText(textContent ?? string.Empty, out var bytes))
            return DocumentTooLargeResult(revision);

        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return SlicePages(bytes, sha256, revision, pageToken);
    }

    private static async Task<BoundedFileReadResult> ReadBoundedFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var initialLength = stream.Length;
        if (initialLength > ProjectContextConstants.MaxDocumentTotalBytes)
            return new BoundedFileReadResult(null, true);

        using var content = new MemoryStream((int)initialLength);
        var buffer = new byte[FileReadBufferSize];
        var totalBytes = 0;
        while (true)
        {
            var remaining = ProjectContextConstants.MaxDocumentTotalBytes - totalBytes;
            var readSize = Math.Min(buffer.Length, remaining + 1);
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, readSize), cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
                break;
            if (bytesRead > remaining)
                return new BoundedFileReadResult(null, true);

            await content.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            totalBytes += bytesRead;
        }

        return new BoundedFileReadResult(content.ToArray(), false);
    }

    private static bool TryEncodeGatewayText(string textContent, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (textContent.Length > ProjectContextConstants.MaxDocumentTotalBytes)
            return false;

        var byteCount = Encoding.UTF8.GetByteCount(textContent);
        if (byteCount > ProjectContextConstants.MaxDocumentTotalBytes)
            return false;

        bytes = Encoding.UTF8.GetBytes(textContent);
        return true;
    }

    private static DocumentReadResult DocumentTooLargeResult(int revision = 0) =>
        new(false, ProjectContextErrorCodes.DocumentTooLarge, TooLargeMessage,
            revision, string.Empty, 0, 0, string.Empty, true, null);

    private static DocumentHashResult HashFailure(string errorCode, string errorMessage) =>
        new(false, errorCode, errorMessage, string.Empty);

    private static string TooLargeMessage =>
        $"Document exceeds maximum supported size of {ProjectContextConstants.MaxDocumentTotalBytes} bytes.";

    private sealed record BoundedFileReadResult(byte[]? Content, bool TooLarge);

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

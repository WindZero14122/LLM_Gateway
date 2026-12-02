using System.Security.Cryptography;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;

namespace LLMGateway.Tests;

public sealed class ProjectDocumentReaderTests : IDisposable
{
    private readonly string _workspaceRoot = Path.Combine(
        Path.GetTempPath(), "LLMGateway.ProjectDocumentReaderTests", Guid.NewGuid().ToString("N"));

    public ProjectDocumentReaderTests() => Directory.CreateDirectory(_workspaceRoot);

    [Fact]
    public async Task Sensitive_repository_documents_are_denied_by_reads_and_hashes()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, ".env"), "SYNTHETIC_SETTING=value");

        var read = await ProjectDocumentReader.ReadRepositoryDocumentAsync(_workspaceRoot, ".env", null);
        var hash = await ProjectDocumentReader.HashRepositoryDocumentAsync(_workspaceRoot, ".env");

        Assert.False(read.Success);
        Assert.Equal(ProjectContextErrorCodes.AccessDenied, read.ErrorCode);
        Assert.False(hash.Success);
        Assert.Equal(ProjectContextErrorCodes.AccessDenied, hash.ErrorCode);
        Assert.Empty(read.Content);
        Assert.Empty(hash.ContentSha256);
    }

    [Fact]
    public async Task Repository_and_gateway_text_documents_over_one_mib_are_rejected()
    {
        var oversizedBytes = new byte[ProjectContextConstants.MaxDocumentTotalBytes + 1];
        var oversizedPath = Path.Combine(_workspaceRoot, "ordinary-large-document.txt");
        await File.WriteAllBytesAsync(oversizedPath, oversizedBytes);

        var read = await ProjectDocumentReader.ReadRepositoryDocumentAsync(_workspaceRoot, "ordinary-large-document.txt", null);
        var hash = await ProjectDocumentReader.HashRepositoryDocumentAsync(_workspaceRoot, "ordinary-large-document.txt");
        var oversizedText = new string('x', ProjectContextConstants.MaxDocumentTotalBytes + 1);
        var textRead = ProjectDocumentReader.ReadGatewayTextDocument(oversizedText, 1, null);
        var textHash = ProjectDocumentReader.HashGatewayTextDocument(oversizedText);

        Assert.False(read.Success);
        Assert.Equal(ProjectContextErrorCodes.DocumentTooLarge, read.ErrorCode);
        Assert.False(hash.Success);
        Assert.Equal(ProjectContextErrorCodes.DocumentTooLarge, hash.ErrorCode);
        Assert.Equal(ProjectContextErrorCodes.DocumentTooLarge, textRead.ErrorCode);
        Assert.Equal(ProjectContextErrorCodes.DocumentTooLarge, textHash.ErrorCode);
        Assert.Empty(read.Content);
        Assert.Empty(hash.ContentSha256);
    }

    [Fact]
    public async Task Repository_document_at_the_size_limit_remains_readable_and_hashable()
    {
        var bytes = Enumerable.Repeat((byte)'x', ProjectContextConstants.MaxDocumentTotalBytes).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_workspaceRoot, "limit-sized.txt"), bytes);

        var read = await ProjectDocumentReader.ReadRepositoryDocumentAsync(_workspaceRoot, "limit-sized.txt", null);
        var hash = await ProjectDocumentReader.HashRepositoryDocumentAsync(_workspaceRoot, "limit-sized.txt");

        Assert.True(read.Success);
        Assert.Equal(ProjectContextConstants.MaxDocumentTotalBytes, read.TotalBytes);
        Assert.Equal(ProjectContextConstants.MaxDocumentPageBytes, read.Content.Length);
        Assert.True(hash.Success);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), hash.ContentSha256);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_workspaceRoot))
                Directory.Delete(_workspaceRoot, recursive: true);
        }
        catch
        {
            // Best effort cleanup
        }
    }
}

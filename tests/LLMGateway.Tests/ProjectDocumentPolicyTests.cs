using LLMGateway.Core.ProjectContext;

namespace LLMGateway.Tests;

public sealed class ProjectDocumentPolicyTests
{
    [Theory]
    [InlineData(".git/config")]
    [InlineData(".env")]
    [InlineData(".env.")]
    [InlineData(".env ")]
    [InlineData("config/.env.production")]
    [InlineData("config/.env.production... ")]
    [InlineData("certs/server.crt")]
    [InlineData("certs. /server.crt")]
    [InlineData("keys/private.pem")]
    [InlineData("keys/private.key")]
    [InlineData("data/project.sqlite")]
    [InlineData(".ssh/id_ed25519")]
    [InlineData(@".AWS\credentials")]
    public void Sensitive_repository_paths_are_detected(string path)
    {
        Assert.True(ProjectDocumentPolicy.IsSensitiveRepositoryPath(path));
    }

    [Theory]
    [InlineData("AGENTS.md")]
    [InlineData("docs/architecture.md")]
    [InlineData("src/Project.cs")]
    [InlineData(".env.example")]
    public void Ordinary_repository_documents_remain_allowed(string path)
    {
        Assert.False(ProjectDocumentPolicy.IsSensitiveRepositoryPath(path));
    }

    [Fact]
    public void Exposure_policy_filters_sensitive_repository_documents_only()
    {
        var now = DateTime.UtcNow;
        var repositoryFile = new ContextDocument(
            "doc", "project", "Configuration", DocumentSourceKind.RepositoryFile, ".env", null,
            DocumentReadMode.Always, [], [], [], 1, false, now, now);
        var gatewayText = repositoryFile with { SourceKind = DocumentSourceKind.GatewayText, RelativePath = null };
        var gatewayTextWithStalePath = gatewayText with { RelativePath = ".env" };

        Assert.False(ProjectDocumentPolicy.IsAllowedForExposure(repositoryFile));
        Assert.True(ProjectDocumentPolicy.IsAllowedForExposure(gatewayText));
        Assert.False(ProjectDocumentPolicy.IsAllowedForExposure(gatewayTextWithStalePath));
    }
}

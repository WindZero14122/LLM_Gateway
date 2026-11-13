using LLMGateway.Core;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexInternalModelRouteResolverTests
{
    [Theory]
    [InlineData(null, null, CodexInternalRouteStatus.Available)]
    [InlineData("chatgpt-1", "subject-1", CodexInternalRouteStatus.Available)]
    [InlineData("another-account", "subject-1", CodexInternalRouteStatus.ClientIdentityMismatch)]
    [InlineData("chatgpt-1", "another-subject", CodexInternalRouteStatus.ClientIdentityMismatch)]
    public async Task Title_route_preserves_exact_model_and_account_isolation(
        string? accountId,
        string? subjectId,
        CodexInternalRouteStatus expected)
    {
        var catalog = CreateCatalog(("codex-provider", true));
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(
            new OAuthAccount("stored-account", "codex-provider", OAuthProviderKind.Codex,
                "Codex account", null, "subject-1", true, OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null,
                """{"chatgptAccountId":"chatgpt-1"}"""),
            credentialAvailable: true));
        var token = accountId is null
            ? null
            : new CodexClientToken(accountId, subjectId, null, DateTimeOffset.UtcNow.AddMinutes(5));

        var result = await resolver.ResolveThreadTitleAsync(catalog, token);

        Assert.Equal(expected, result.Status);
        if (expected == CodexInternalRouteStatus.Available)
        {
            Assert.Equal("gpt-5.6-luna", result.Route!.ProviderModel.ModelId);
            Assert.Equal("stored-account", result.Route.AccountId);
            Assert.Equal("codex-provider", result.Route.Provider.Id);
        }
        else
        {
            Assert.Null(result.Route);
        }

        Assert.DoesNotContain(catalog.GetEnabledModels(), model => model.PublicModelId == "gpt-5.6-luna");
    }

    [Fact]
    public async Task Title_route_rejects_ambiguous_or_missing_credentials()
    {
        var unresolvedCatalog = CreateCatalog(("codex-provider", true));
        var ambiguousCatalog = CreateCatalog(("codex-one", true), ("codex-two", true));
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(null, false));

        var unavailable = await resolver.ResolveThreadTitleAsync(unresolvedCatalog, null);
        var ambiguous = await resolver.ResolveThreadTitleAsync(ambiguousCatalog, null);

        Assert.Equal(CodexInternalRouteStatus.AccountUnavailable, unavailable.Status);
        Assert.Null(unavailable.Route);
        Assert.Equal(CodexInternalRouteStatus.Ambiguous, ambiguous.Status);
        Assert.Null(ambiguous.Route);
    }

    [Fact]
    public async Task Title_route_never_uses_non_codex_or_disabled_provider()
    {
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(null, false));
        var nonCodex = new GatewayCatalog();
        nonCodex.ReplaceAll(
            [new Provider("api", "API", "https://example.invalid/v1")],
            [new ProviderModel("model", "api", "base")],
            [ExposedModel.Direct("public", "Public", new DirectModelMapping("model"))]);
        var disabledCodex = CreateCatalog(("codex-provider", false));

        Assert.Equal(CodexInternalRouteStatus.NotAvailable,
            (await resolver.ResolveThreadTitleAsync(nonCodex, null)).Status);
        Assert.Equal(CodexInternalRouteStatus.NotAvailable,
            (await resolver.ResolveThreadTitleAsync(disabledCodex, null)).Status);
    }

    [Fact]
    public async Task Title_route_preserves_the_current_hidden_title_model()
    {
        var catalog = CreateCatalog(("codex-provider", true));
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(
            new OAuthAccount("stored-account", "codex-provider", OAuthProviderKind.Codex,
                "Codex account", null, "subject-1", true, OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null,
                """{"chatgptAccountId":"chatgpt-1"}"""),
            credentialAvailable: true));

        var result = await resolver.ResolveThreadTitleAsync(
            catalog,
            CodexInternalModels.CurrentThreadTitle,
            new CodexClientToken("chatgpt-1", "subject-1", null, DateTimeOffset.UtcNow.AddMinutes(5)));

        Assert.Equal(CodexInternalRouteStatus.Available, result.Status);
        Assert.Equal(CodexInternalModels.CurrentThreadTitle, result.Route!.ProviderModel.ModelId);
        Assert.Equal(CodexInternalModels.CurrentThreadTitle, result.Route.ExposedModel.DirectMapping!.ResolveModelId(result.Route.ProviderModel));
    }

    [Fact]
    public async Task Auto_review_route_preserves_exact_model_and_account_isolation()
    {
        var catalog = CreateCatalog(("codex-provider", true));
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(
            new OAuthAccount("stored-account", "codex-provider", OAuthProviderKind.Codex,
                "Codex account", null, "subject-1", true, OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null,
                """{"chatgptAccountId":"chatgpt-1"}"""),
            credentialAvailable: true));
        var token = new CodexClientToken("chatgpt-1", "subject-1", null, DateTimeOffset.UtcNow.AddMinutes(5));

        var result = await resolver.ResolveAutoReviewAsync(catalog, token);

        Assert.Equal(CodexInternalRouteStatus.Available, result.Status);
        Assert.Equal(CodexInternalModels.AutoReview, result.Route!.ProviderModel.ModelId);
        Assert.Equal("stored-account", result.Route.AccountId);
        Assert.Equal("codex-provider", result.Route.Provider.Id);
        Assert.DoesNotContain(catalog.GetEnabledModels(), model => model.PublicModelId == CodexInternalModels.ThreadTitle);
        Assert.DoesNotContain(catalog.GetEnabledModels(), model => model.PublicModelId == CodexInternalModels.AutoReview);
    }

    [Fact]
    public async Task Auto_review_route_rejects_ambiguous_or_missing_credentials()
    {
        var unresolvedCatalog = CreateCatalog(("codex-provider", true));
        var ambiguousCatalog = CreateCatalog(("codex-one", true), ("codex-two", true));
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(null, false));

        var unavailable = await resolver.ResolveAutoReviewAsync(unresolvedCatalog, null);
        var ambiguous = await resolver.ResolveAutoReviewAsync(ambiguousCatalog, null);

        Assert.Equal(CodexInternalRouteStatus.AccountUnavailable, unavailable.Status);
        Assert.Null(unavailable.Route);
        Assert.Equal(CodexInternalRouteStatus.Ambiguous, ambiguous.Status);
        Assert.Null(ambiguous.Route);
    }

    private static GatewayCatalog CreateCatalog(params (string Id, bool Enabled)[] providers)
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            providers.Select(value => new Provider(value.Id, value.Id, string.Empty,
                ProviderKind.CodexOAuth, value.Enabled)).ToArray(),
            providers.Select(value => new ProviderModel($"model-{value.Id}", value.Id, "base")).ToArray(),
            providers.Select(value => ExposedModel.Direct(
                $"public-{value.Id}", value.Id,
                new DirectModelMapping($"model-{value.Id}"))).ToArray());
        return catalog;
    }

    private sealed class FakeCredentials(OAuthAccount? account, bool credentialAvailable) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(account is not null && account.ProviderId == id ? account : null);

        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(credentialAvailable && account?.Id == id
                ? new OAuthCredential(id, "protected", null, null, "Bearer",
                    DateTimeOffset.UtcNow.AddHours(1), null, 1)
                : null);

        public Task SaveAsync(OAuthAccount value, OAuthCredential credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null,
            DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
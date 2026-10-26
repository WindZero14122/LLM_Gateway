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
    public async Task Title_route_preserves_exact_model_and_existing_account_isolation(
        string? accountId, string? subjectId, CodexInternalRouteStatus expected)
    {
        var catalog = CreateCatalog(("codex-provider", ProviderKind.CodexOAuth, true));
        var resolver = new CodexInternalModelRouteResolver(
            new FakeCredentials(UsableAccount("stored-account", "codex-provider", "chatgpt-1", "subject-1")));
        var token = accountId is null ? null : new CodexClientToken(accountId, subjectId, null, DateTimeOffset.UtcNow.AddMinutes(5));

        var result = await resolver.ResolveThreadTitleAsync(catalog, token);

        Assert.Equal(expected, result.Status);
        if (expected == CodexInternalRouteStatus.Available)
        {
            Assert.Equal("gpt-5.6-luna", result.Route!.ProviderModel.ModelId);
            Assert.Equal("gpt-5.6-luna", result.Route.ExposedModel.PublicModelId);
            Assert.Equal("stored-account", result.Route.AccountId);
            Assert.Equal(ReasoningHandlingPolicy.Passthrough, result.Route.ProviderModel.ReasoningHandling);
        }
        else Assert.Null(result.Route);
        Assert.DoesNotContain(catalog.GetEnabledModels(), model => model.PublicModelId == "gpt-5.6-luna");
    }

    [Fact]
    public async Task Title_route_rejects_ambiguous_accounts_like_the_reviewer_route()
    {
        var catalog = CreateCatalog(("one", ProviderKind.CodexOAuth, true), ("two", ProviderKind.CodexOAuth, true));
        var result = await new CodexInternalModelRouteResolver(new FakeCredentials(null)).ResolveThreadTitleAsync(catalog, null);
        Assert.Equal(CodexInternalRouteStatus.Ambiguous, result.Status);
        Assert.Null(result.Route);
    }

    [Fact]
    public async Task Resolves_stored_account_by_provider_and_matches_the_upstream_chatgpt_identity()
    {
        var catalog = CreateCatalog(("codex-provider", ProviderKind.CodexOAuth, true));
        var accounts = new FakeCredentials(UsableAccount("stored-account", "codex-provider", "chatgpt-1", "subject-1"));
        var resolver = new CodexInternalModelRouteResolver(accounts);

        var result = await resolver.ResolveAutoReviewAsync(
            catalog, new CodexClientToken("chatgpt-1", "subject-1", null, DateTimeOffset.UtcNow.AddMinutes(5)));

        Assert.Equal(CodexInternalRouteStatus.Available, result.Status);
        Assert.NotNull(result.Route);
        Assert.Equal("stored-account", result.Route.AccountId);
        Assert.Equal("codex-auto-review", result.Route.ProviderModel.ModelId);
        Assert.Equal(ReasoningHandlingPolicy.Passthrough, result.Route.ProviderModel.ReasoningHandling);
        Assert.Null(result.Route.ProviderModel.DefaultReasoningEffort);
        Assert.Null(result.Route.ProviderModel.Pricing);
        Assert.Empty(result.Route.ProviderModel.Capabilities.States);
    }

    [Fact]
    public async Task Rejects_client_account_or_subject_mismatch_without_falling_back_to_provider_account()
    {
        var catalog = CreateCatalog(("codex-provider", ProviderKind.CodexOAuth, true));
        var resolver = new CodexInternalModelRouteResolver(
            new FakeCredentials(UsableAccount("stored-account", "codex-provider", "chatgpt-1", "subject-1")));

        var accountMismatch = await resolver.ResolveAutoReviewAsync(
            catalog, new CodexClientToken("another-account", "subject-1", null, DateTimeOffset.UtcNow.AddMinutes(5)));
        var subjectMismatch = await resolver.ResolveAutoReviewAsync(
            catalog, new CodexClientToken("chatgpt-1", "another-subject", null, DateTimeOffset.UtcNow.AddMinutes(5)));
        var missingSubject = await resolver.ResolveAutoReviewAsync(
            catalog, new CodexClientToken("chatgpt-1", null, null, DateTimeOffset.UtcNow.AddMinutes(5)));

        Assert.Equal(CodexInternalRouteStatus.ClientIdentityMismatch, accountMismatch.Status);
        Assert.Null(accountMismatch.Route);
        Assert.Equal(CodexInternalRouteStatus.ClientIdentityMismatch, subjectMismatch.Status);
        Assert.Null(subjectMismatch.Route);
        Assert.Equal(CodexInternalRouteStatus.ClientIdentityMismatch, missingSubject.Status);
        Assert.Null(missingSubject.Route);
    }

    [Fact]
    public async Task Rejects_multiple_enabled_codex_oauth_routes_as_ambiguous()
    {
        var catalog = CreateCatalog(
            ("codex-one", ProviderKind.CodexOAuth, true),
            ("codex-two", ProviderKind.CodexOAuth, true));
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(null));

        var result = await resolver.ResolveAutoReviewAsync(catalog, null);

        Assert.Equal(CodexInternalRouteStatus.Ambiguous, result.Status);
        Assert.Null(result.Route);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey, true)]
    [InlineData(ProviderKind.CodexOAuth, false)]
    public async Task Does_not_allow_non_codex_or_disabled_provider_routes(ProviderKind kind, bool enabled)
    {
        var catalog = CreateCatalog(("candidate", kind, enabled));
        var resolver = new CodexInternalModelRouteResolver(new FakeCredentials(null));

        var result = await resolver.ResolveAutoReviewAsync(catalog, null);

        Assert.Equal(CodexInternalRouteStatus.NotAvailable, result.Status);
        Assert.Null(result.Route);
    }

    [Fact]
    public async Task Rejects_codex_route_when_account_or_credential_is_unavailable()
    {
        var catalog = CreateCatalog(("codex-provider", ProviderKind.CodexOAuth, true));
        var missingAccount = await new CodexInternalModelRouteResolver(new FakeCredentials(null))
            .ResolveAutoReviewAsync(catalog, null);
        var missingCredential = await new CodexInternalModelRouteResolver(
                new FakeCredentials(UsableAccount("stored-account", "codex-provider", "chatgpt-1", "subject-1"), credentialAvailable: false))
            .ResolveAutoReviewAsync(catalog, null);

        Assert.Equal(CodexInternalRouteStatus.AccountUnavailable, missingAccount.Status);
        Assert.Equal(CodexInternalRouteStatus.AccountUnavailable, missingCredential.Status);
        Assert.Null(missingAccount.Route);
        Assert.Null(missingCredential.Route);
    }

    [Fact]
    public async Task Rejects_disabled_or_non_codex_accounts_even_when_the_provider_id_matches()
    {
        var catalog = CreateCatalog(("codex-provider", ProviderKind.CodexOAuth, true));
        var disabled = UsableAccount("stored-account", "codex-provider", "chatgpt-1", "subject-1") with
        {
            Enabled = false
        };
        var wrongKind = UsableAccount("stored-account", "codex-provider", "chatgpt-1", "subject-1") with
        {
            Kind = OAuthProviderKind.Antigravity
        };

        var disabledResult = await new CodexInternalModelRouteResolver(new FakeCredentials(disabled))
            .ResolveAutoReviewAsync(catalog, null);
        var wrongKindResult = await new CodexInternalModelRouteResolver(new FakeCredentials(wrongKind))
            .ResolveAutoReviewAsync(catalog, null);

        Assert.Equal(CodexInternalRouteStatus.AccountUnavailable, disabledResult.Status);
        Assert.Equal(CodexInternalRouteStatus.AccountUnavailable, wrongKindResult.Status);
        Assert.Null(disabledResult.Route);
        Assert.Null(wrongKindResult.Route);
    }

    [Fact]
    public async Task Authenticated_identity_uniquely_selects_its_provider_among_multiple_routes()
    {
        var catalog = CreateCatalog(("other", ProviderKind.CodexOAuth, true), ("matching", ProviderKind.CodexOAuth, true));
        var credentials = new ManyCredentials([
            UsableAccount("other-account", "other", "another", "other-subject"),
            UsableAccount("matching-account", "matching", "chatgpt-1", "subject-1")]);
        var result = await new CodexInternalModelRouteResolver(credentials).ResolveAutoReviewAsync(
            catalog, new CodexClientToken("chatgpt-1", "subject-1", null, DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.Equal(CodexInternalRouteStatus.Available, result.Status);
        Assert.Equal("matching", result.Route!.Provider.Id);
        Assert.Equal("matching-account", result.Route.AccountId);
    }

    [Fact]
    public async Task Same_subject_without_stored_workspace_identity_does_not_authorize_account_switching()
    {
        var catalog = CreateCatalog(("p", ProviderKind.CodexOAuth, true));
        var account = UsableAccount("p", "p", "workspace", "subject") with { MetadataJson = "{}" };
        var result = await new CodexInternalModelRouteResolver(new FakeCredentials(account)).ResolveAutoReviewAsync(
            catalog, new CodexClientToken("another-workspace", "subject", null, DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.Equal(CodexInternalRouteStatus.ClientIdentityMismatch, result.Status);
        Assert.Null(result.Route);
    }

    [Theory]
    [InlineData(true, CodexInternalRouteStatus.Available)]
    [InlineData(false, CodexInternalRouteStatus.AccountUnavailable)]
    public async Task Expired_access_token_requires_refresh_material(bool canRefresh, CodexInternalRouteStatus expected)
    {
        var catalog = CreateCatalog(("p", ProviderKind.CodexOAuth, true));
        var credentials = new ManyCredentials([UsableAccount("p", "p", "chatgpt", "subject")], true, canRefresh);
        Assert.Equal(expected, (await new CodexInternalModelRouteResolver(credentials).ResolveAutoReviewAsync(catalog, null)).Status);
    }

    private sealed class ManyCredentials(OAuthAccount[] accounts, bool expired = false, bool canRefresh = false) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(accounts.SingleOrDefault(account => account.ProviderId == id));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(new(id, "protected", canRefresh ? "refresh" : null, null, "Bearer",
                expired ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddHours(1), null, 1));
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static GatewayCatalog CreateCatalog(params (string Id, ProviderKind Kind, bool Enabled)[] providers)
    {
        var catalog = new GatewayCatalog();
        var providerRows = providers.Select(value => new Provider(value.Id, value.Id,
            value.Kind == ProviderKind.CodexOAuth ? string.Empty : "https://example.invalid/v1",
            value.Kind, value.Enabled)).ToArray();
        var modelRows = providers.Select(value => new ProviderModel(
            $"model-{value.Id}", value.Id, "base-model", CapabilityProfile.Empty)).ToArray();
        var exposedRows = providers.Select(value => ExposedModel.Direct(
            $"public-{value.Id}", value.Id, new DirectModelMapping($"model-{value.Id}"))).ToArray();
        catalog.ReplaceAll(providerRows, modelRows, exposedRows);
        return catalog;
    }

    private static OAuthAccount UsableAccount(string id, string providerId, string chatGptAccountId, string subjectId)
        => new(id, providerId, OAuthProviderKind.Codex, "Codex account", null, subjectId, true,
            OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null,
            $$"""{"chatgptAccountId":"{{chatGptAccountId}}"}""");

    private sealed class FakeCredentials(OAuthAccount? account, bool credentialAvailable = true) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(account is not null && account.ProviderId == accountId ? account : null);
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(credentialAvailable && account?.Id == accountId
                ? new OAuthCredential(accountId, "protected", null, null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1)
                : null);
        public Task SaveAsync(OAuthAccount value, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

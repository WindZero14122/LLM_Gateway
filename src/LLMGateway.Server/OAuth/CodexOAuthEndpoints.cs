using System.Net;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server.OAuth;

public sealed record CodexOAuthModelTestRequest(
    string? ProviderId,
    string? ProviderModelId,
    string[]? TestKeys);

public static class CodexOAuthEndpoints
{
    public const string ModelUsageAccountScopeHeader = "X-Gateway-Expected-OAuth-Scope";

    public static IEndpointRouteBuilder MapCodexOAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/admin/oauth/codex/configuration", GetConfigurationStatusAsync);
        endpoints.MapGet("/admin/oauth/codex/models", GetModelsAsync);
        endpoints.MapGet("/admin/oauth/codex/usage", GetUsageAsync);
        endpoints.MapGet("/admin/oauth/codex/quota-estimate", GetQuotaEstimateAsync);
        endpoints.MapGet("/admin/oauth/codex/model-usage", GetModelUsageAsync);
        endpoints.MapPost("/admin/oauth/codex/test", TestModelAsync);
        endpoints.MapPost("/admin/oauth/codex/browser/start", StartBrowserLoginAsync);
        endpoints.MapGet("/admin/oauth/codex/browser/{transactionId}", GetBrowserLoginStatusAsync);
        endpoints.MapDelete("/admin/oauth/codex/browser/{transactionId}", CancelBrowserLoginAsync);
        endpoints.MapPost("/admin/oauth/codex/catalog/browser/start", StartCatalogBrowserLoginAsync);
        endpoints.MapGet("/admin/oauth/codex/catalog/browser/{transactionId}", GetCatalogBrowserLoginStatusAsync);
        endpoints.MapDelete("/admin/oauth/codex/catalog/browser/{transactionId}", CancelCatalogBrowserLoginAsync);
        endpoints.MapPost("/admin/oauth/codex/device/start", StartDeviceLoginAsync);
        endpoints.MapGet("/admin/oauth/codex/device/{transactionId}", GetDeviceLoginStatusAsync);
        endpoints.MapDelete("/admin/oauth/codex/device/{transactionId}", CancelDeviceLoginAsync);
        return endpoints;
    }

    private static async Task<IResult> GetConfigurationStatusAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthRuntimeConfiguration configuration)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        return Results.Ok(configuration.GetStatus());
    }

    private static async Task<IResult> GetModelsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        CodexAccountModelCatalogService catalogService,
        CodexCatalogScopeWitness catalogWitness,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var nonceHeader = context.Request.Headers[CodexCatalogScopeWitness.RequestHeader];
        var nonce = nonceHeader.Count == 1 ? nonceHeader[0] : null;
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = snapshot.Providers.FirstOrDefault(candidate =>
            candidate.Kind == ProviderKind.CodexOAuth &&
            candidate.Enabled &&
            (string.IsNullOrWhiteSpace(requestedProviderId) ||
             string.Equals(candidate.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase)));
        if (provider is null)
        {
            catalogWitness.Record(nonce, requestedProviderId, null, "oauth_provider_missing");
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled Codex OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        try
        {
            var versions = context.Request.Query["codexClientVersion"];
            var detectedClientVersion = versions.Count == 1 ? versions[0] : null;
            var (discovered, scope) = await catalogService.GetModelsAndScopeAsync(provider.Id, cancellationToken, detectedClientVersion)
                .ConfigureAwait(false);
            catalogWitness.Record(nonce, provider.Id, scope);
            return Results.Ok(new
            {
                models = discovered.Select(model => new
                {
                    id = model.Id,
                    displayName = model.DisplayName,
                    reasoningEfforts = Array.Empty<string>()
                }).ToArray()
            });
        }
        catch (OAuthTokenException exception)
        {
            catalogWitness.Record(nonce, provider.Id, null, exception.Code);
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                exception.Message,
                exception.Code,
                "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Codex model catalog could not be reached.",
                "oauth_models_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> StartCatalogBrowserLoginAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        CodexSiwcCatalogService catalogService,
        CodexOAuthBrowserLoginSessionStore sessions,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false)) return Results.Empty;
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false)) return Results.Empty;

        var timeout = ParseTimeout(context.Request.Query["timeoutSeconds"]);
        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var storedProvider = snapshot.Providers.FirstOrDefault(provider =>
            provider.Kind == ProviderKind.CodexOAuth && provider.Enabled &&
            (string.IsNullOrWhiteSpace(requestedProviderId) ||
             string.Equals(provider.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase)));
        if (storedProvider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled OpenAI OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var provider = new Provider(
            storedProvider.Id,
            storedProvider.Name,
            storedProvider.BaseUrl,
            storedProvider.Kind,
            storedProvider.Enabled,
            storedProvider.TestConcurrency,
            storedProvider.TimeoutSeconds);
        CodexOAuthBrowserLoginSession session;
        try
        {
            session = await catalogService.StartBrowserLoginAsync(provider, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(exception.Message, exception.Code, "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The OpenAI model-catalog authorization service could not be reached.",
                "oauth_provider_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The system browser could not be opened.",
                "oauth_browser_unavailable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!sessions.TryAdd(session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return Results.Conflict(OpenAiApiErrorResponse.Create(
                "A model-catalog authorization transaction with the same ID already exists.",
                "oauth_login_transaction_exists",
                "invalid_request"));
        }

        var transactionId = session.Instructions.TransactionId;
        return Results.Accepted(
            $"/admin/oauth/codex/catalog/browser/{Uri.EscapeDataString(transactionId)}",
            new
            {
                transactionId,
                authorizationUri = session.Instructions.AuthorizationUri,
                redirectUri = session.Instructions.RedirectUri,
                expiresAtUtc = session.Instructions.ExpiresAtUtc,
                status = "pending"
            });
    }

    private static async Task<IResult> GetCatalogBrowserLoginStatusAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthBrowserLoginSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false)) return Results.Empty;
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false)) return Results.Empty;
        if (!sessions.TryGet(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The model-catalog authorization transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }
        return Results.Ok(ReadStatus(session));
    }

    private static async Task<IResult> CancelCatalogBrowserLoginAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthBrowserLoginSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false)) return Results.Empty;
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false)) return Results.Empty;
        if (!sessions.TryRemove(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The model-catalog authorization transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }
        session.Cancel();
        await session.DisposeAsync().ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> GetUsageAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IOAuthCredentialRepository credentials,
        IOAuthTokenCoordinator tokenCoordinator,
        CodexOAuthProvider oauthProvider,
        ICodexOAuthQuotaHistoryStore historyStore,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = snapshot.Providers.FirstOrDefault(candidate =>
            candidate.Kind == ProviderKind.CodexOAuth &&
            (string.IsNullOrWhiteSpace(requestedProviderId) ||
             string.Equals(candidate.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase)));
        if (provider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The requested Codex OAuth provider was not found.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var account = await credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null || !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The Codex OAuth account has not completed login.",
                "oauth_account_missing",
                "invalid_request"));
        }

        try
        {
            var lease = await tokenCoordinator.AcquireAsync(account.Id, cancellationToken).ConfigureAwait(false);
            var accountScopeKey = OAuthAccountScopeKey.FromCodexIdentity(lease.ChatGptAccountId, lease.AccountSubjectId);
            var usage = await ReadUsageAsync(account, lease, oauthProvider, cancellationToken).ConfigureAwait(false);
            var pace = await TryRecordUsageAndReadPaceAsync(
                historyStore,
                loggerFactory,
                provider.Id,
                account.Id,
                accountScopeKey,
                usage,
                cancellationToken).ConfigureAwait(false);

            return Results.Ok(ToUsageResponse(provider.Id, usage, pace.Primary, pace.Secondary));
        }
        catch (OAuthTokenException exception) when (exception.Code == "codex_usage_http_401")
        {
            // A usage read can be the first request after the access token was
            // revoked. Reuse the existing coordinator's single-flight refresh
            // path once, just like the Responses executor does for 401.
            await tokenCoordinator.InvalidateAsync(
                account.Id,
                OAuthInvalidationReason.AccessTokenRejected,
                cancellationToken).ConfigureAwait(false);
            try
            {
                var retryLease = await tokenCoordinator.AcquireAsync(account.Id, cancellationToken).ConfigureAwait(false);
                var accountScopeKey = OAuthAccountScopeKey.FromCodexIdentity(retryLease.ChatGptAccountId, retryLease.AccountSubjectId);
                var usage = await ReadUsageAsync(account, retryLease, oauthProvider, cancellationToken).ConfigureAwait(false);
                var pace = await TryRecordUsageAndReadPaceAsync(
                    historyStore,
                    loggerFactory,
                    provider.Id,
                    account.Id,
                    accountScopeKey,
                    usage,
                    cancellationToken).ConfigureAwait(false);
                return Results.Ok(ToUsageResponse(provider.Id, usage, pace.Primary, pace.Secondary));
            }
            catch (OAuthTokenException retryException)
            {
                return Results.BadRequest(OpenAiApiErrorResponse.Create(
                    retryException.Message,
                    retryException.Code,
                    "invalid_request"));
            }
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                exception.Message,
                exception.Code,
                "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Codex account usage could not be reached.",
                "oauth_usage_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<(OAuthQuotaPace? Primary, OAuthQuotaPace? Secondary)> TryRecordUsageAndReadPaceAsync(
        ICodexOAuthQuotaHistoryStore historyStore,
        ILoggerFactory loggerFactory,
        string providerId,
        string accountId,
        string? accountScopeKey,
        CodexOAuthUsageSnapshot usage,
        CancellationToken cancellationToken)
    {
        if (accountScopeKey is null)
        {
            loggerFactory.CreateLogger("LLMGateway.Server.OAuth.CodexOAuthEndpoints")
                .LogWarning("Skipped Codex OAuth quota history write for provider {ProviderId} because the account identity was incomplete.", providerId);
            return (null, null);
        }

        try
        {
            await historyStore.RecordAsync(providerId, accountId, accountScopeKey, usage, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A history write must never turn a successful live quota read
            // into a failed management request.
            loggerFactory.CreateLogger("LLMGateway.Server.OAuth.CodexOAuthEndpoints")
                .LogWarning(exception, "Failed to persist Codex OAuth quota observation for provider {ProviderId}.", providerId);
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var prior = await historyStore.GetAsync(
                    providerId, accountId, accountScopeKey, now.AddDays(-3), now, cancellationToken)
                .ConfigureAwait(false);
            // Only the just-fetched, account-scoped observation can anchor the displayed cycle.
            var history = prior.Where(row => row.FetchedAtUtc < usage.FetchedAtUtc).Append(usage).ToArray();
            return (
                usage.Primary is null ? null : CodexOAuthQuotaPaceCalculator.Estimate(history, secondary: false, now),
                usage.Secondary is null ? null : CodexOAuthQuotaPaceCalculator.Estimate(history, secondary: true, now));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            loggerFactory.CreateLogger("LLMGateway.Server.OAuth.CodexOAuthEndpoints")
                .LogWarning(exception, "Failed to read Codex OAuth quota pace for provider {ProviderId}.", providerId);
            return (null, null);
        }
    }

    private static async Task<IResult> GetModelUsageAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IOAuthCredentialRepository credentials,
        SqliteProviderQuotaUsageReader reader,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
            return Results.Empty;

        if (!context.Request.Headers.TryGetValue(ModelUsageAccountScopeHeader, out var expectedScope) ||
            expectedScope.Count != 1 || string.IsNullOrWhiteSpace(expectedScope[0]))
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The expected Codex OAuth account is required.", "oauth_account_identity_missing", "invalid_request"));

        var requestedProviderId = context.Request.Query["providerId"].ToString();
        if (string.IsNullOrWhiteSpace(requestedProviderId))
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "A Codex OAuth provider ID is required.", "oauth_provider_id_required", "invalid_request"));

        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = snapshot.Providers.FirstOrDefault(candidate => candidate.Kind == ProviderKind.CodexOAuth &&
            string.Equals(candidate.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The requested Codex OAuth provider was not found.", "oauth_provider_missing", "invalid_request"));

        var account = await credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is not { Kind: OAuthProviderKind.Codex, Enabled: true } ||
            account.State is OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid or OAuthAccountState.Disabled ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The Codex OAuth account was not found.", "oauth_account_missing", "invalid_request"));

        var scope = OAuthAccountScopeKey.FromCodexAccount(account);
        if (scope is null)
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The Codex account identity is incomplete.", "oauth_account_identity_missing", "invalid_request"));

        if (!string.Equals(scope, expectedScope[0], StringComparison.Ordinal))
            return Results.Conflict(OpenAiApiErrorResponse.Create(
                "The Codex OAuth account changed. Refresh and try again.", "oauth_account_changed", "invalid_request"));

        var text = context.Request.Query["lookbackDays"].ToString();
        var days = int.TryParse(text, out var parsed) ? Math.Clamp(parsed, 1, 7) : 7;
        var now = DateTimeOffset.UtcNow;
        var pricing = BuildCurrentPricing(snapshot.ProviderModels, provider.Id);
        var result = await reader.ReadCodexModelUsageAsync(
                provider.Id,
                scope,
                now.AddDays(-days),
                now,
                cancellationToken,
                pricing)
            .ConfigureAwait(false);
        var current = await credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (current is not { Kind: OAuthProviderKind.Codex, Enabled: true } ||
            current.State is OAuthAccountState.LoginRequired or OAuthAccountState.Revoked or OAuthAccountState.Invalid or OAuthAccountState.Disabled ||
            !string.Equals(current.Id, account.Id, StringComparison.Ordinal) ||
            !string.Equals(current.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(scope, OAuthAccountScopeKey.FromCodexAccount(current), StringComparison.Ordinal))
            return Results.Conflict(OpenAiApiErrorResponse.Create(
                "The Codex OAuth account changed. Refresh and try again.", "oauth_account_changed", "invalid_request"));

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { providerId = provider.Id, lookbackDays = days, observations = result });
    }

    private static async Task<IResult> GetQuotaEstimateAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IOAuthCredentialRepository credentials,
        CodexOAuthQuotaEstimateService estimator,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = snapshot.Providers.FirstOrDefault(candidate =>
            candidate.Kind == ProviderKind.CodexOAuth &&
            (string.IsNullOrWhiteSpace(requestedProviderId) ||
             string.Equals(candidate.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase)));
        if (provider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The requested Codex OAuth provider was not found.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var account = await credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null || !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The Codex OAuth account has not completed login.",
                "oauth_account_missing",
                "invalid_request"));
        }

        var accountScopeKey = OAuthAccountScopeKey.FromCodexAccount(account);
        if (accountScopeKey is null)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The Codex OAuth account identity is incomplete, so quota history cannot be safely isolated.",
                "oauth_account_identity_missing",
                "invalid_request"));
        }

        var pricing = BuildCurrentPricing(snapshot.ProviderModels, provider.Id);
        if (pricing.Count == 0)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "Set a price for at least one OAuth provider model before estimating the subscription limit.",
                "oauth_quota_estimate_prices_missing",
                "invalid_request"));
        }

        var requestedDays = context.Request.Query["lookbackDays"].ToString();
        var lookbackDays = int.TryParse(requestedDays, out var parsedDays)
            ? Math.Clamp(parsedDays, 1, 90)
            : 7;
        var toUtc = DateTimeOffset.UtcNow;
        var fromUtc = toUtc.AddDays(-lookbackDays);
        var result = await estimator.EstimateAsync(
                provider.Id,
                account.Id,
                accountScopeKey,
                fromUtc,
                toUtc,
                pricing,
                cancellationToken)
            .ConfigureAwait(false);

        return Results.Ok(new
        {
            providerId = provider.Id,
            lookbackDays,
            snapshotCount = result.SnapshotCount,
            observedFromUtc = result.LookbackFromUtc,
            observedToUtc = result.LookbackToUtc,
            pricedModelCount = pricing.Count,
            message = result.Primary is null && result.Secondary is null
                ? "Insufficient comparable quota observations, fully priced gateway usage, or consistent window estimates."
                : null,
            primary = ToEstimateResponse(result.Primary),
            secondary = ToEstimateResponse(result.Secondary),
            primaryStatus = ToEstimateDiagnosticResponse(result.PrimaryDiagnostic),
            secondaryStatus = ToEstimateDiagnosticResponse(result.SecondaryDiagnostic)
        });
    }

    private static IReadOnlyDictionary<string, ProviderModelPricing> BuildCurrentPricing(
        IReadOnlyList<StoredProviderModel> models,
        string providerId)
    {
        var result = new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models.Where(model =>
                     string.Equals(model.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)))
        {
            ProviderModelPricing? pricing;
            try
            {
                pricing = GatewayConfigurationJson.DeserializePricing(model.PricingJson)
                    ?? ModelPricePresets.TryGet(model.UpstreamModelId, ProviderKind.CodexOAuth);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (pricing is not null && HasUsablePricing(pricing))
            {
                result[model.Id] = pricing;
            }
        }

        return result;
    }

    private static bool HasUsablePricing(ProviderModelPricing pricing)
        => (pricing.InputPerMillionTokens is not null ||
            pricing.CachedReadPerMillionTokens is not null ||
            pricing.CacheWritePerMillionTokens is not null ||
            pricing.OutputPerMillionTokens is not null) &&
           CurrencyExchangeRates.TryConvertToCny(0m, pricing.Currency, out _);

    private static object? ToEstimateResponse(CodexOAuthQuotaWindowEstimate? estimate)
        => estimate is null
            ? null
            : new
            {
                referenceType = "api_equivalent_reference",
                estimatedCycleLimitCny = estimate.EstimatedCycleLimitCny,
                observedPercentDelta = estimate.ObservedPercentDelta,
                gatewayCostCny = estimate.GatewayCostCny,
                unknownAttemptCount = estimate.UnknownAttemptCount,
                sampleCount = estimate.SampleCount,
                observedFromUtc = estimate.ObservedFromUtc,
                observedToUtc = estimate.ObservedToUtc,
                observedInterval = new
                {
                    fromUtc = estimate.ObservedFromUtc,
                    toUtc = estimate.ObservedToUtc
                },
                windowMinutes = estimate.WindowMinutes,
                resetsAtUtc = estimate.ResetsAtUtc,
                isLowerBound = estimate.IsLowerBound,
                quality = estimate.Metadata?.Quality.ToString().ToLowerInvariant(),
                confidence = estimate.Metadata?.Confidence ?? estimate.Confidence,
                isHistorical = estimate.Metadata?.IsHistorical ?? false,
                warnings = estimate.Metadata?.Warnings ?? Array.Empty<string>(),
                metadata = estimate.Metadata is { } meta ? new
                {
                    quality = meta.Quality.ToString().ToLowerInvariant(),
                    confidence = meta.Confidence ?? estimate.Confidence,
                    isHistorical = meta.IsHistorical,
                    observedPercentDelta = meta.ObservedPercentDelta,
                    observedInterval = new
                    {
                        fromUtc = meta.ObservedFromUtc,
                        toUtc = meta.ObservedToUtc
                    },
                    knownCostCny = meta.KnownCostCny,
                    fullyPricedAttemptCount = meta.FullyPricedAttemptCount,
                    partiallyPricedAttemptCount = meta.PartiallyPricedAttemptCount,
                    unpricedAttemptCount = meta.UnpricedAttemptCount,
                    unattributedAttemptCount = meta.UnattributedAttemptCount,
                    warnings = meta.Warnings
                } : null
            };

    private static object ToEstimateDiagnosticResponse(CodexOAuthQuotaWindowDiagnostic diagnostic)
        => new
        {
            status = diagnostic.Status,
            reasonCode = diagnostic.ReasonCode,
            sampleCount = diagnostic.SampleCount,
            observedPercentDelta = diagnostic.ObservedPercentDelta,
            unknownAttemptCount = diagnostic.UnknownAttemptCount,
            observedFromUtc = diagnostic.ObservedFromUtc,
            observedToUtc = diagnostic.ObservedToUtc,
            observedInterval = diagnostic.ObservedFromUtc is { } fromUtc && diagnostic.ObservedToUtc is { } toUtc
                ? new { fromUtc, toUtc }
                : null,
            isHistorical = diagnostic.IsHistorical,
            quality = diagnostic.Metadata?.Quality.ToString().ToLowerInvariant(),
            confidence = diagnostic.Metadata?.Confidence,
            warnings = diagnostic.Warnings ?? diagnostic.Metadata?.Warnings ?? Array.Empty<string>(),
            metadata = diagnostic.Metadata is { } meta ? new
            {
                quality = meta.Quality.ToString().ToLowerInvariant(),
                confidence = meta.Confidence,
                isHistorical = meta.IsHistorical,
                observedPercentDelta = meta.ObservedPercentDelta,
                observedInterval = new
                {
                    fromUtc = meta.ObservedFromUtc,
                    toUtc = meta.ObservedToUtc
                },
                knownCostCny = meta.KnownCostCny,
                fullyPricedAttemptCount = meta.FullyPricedAttemptCount,
                partiallyPricedAttemptCount = meta.PartiallyPricedAttemptCount,
                unpricedAttemptCount = meta.UnpricedAttemptCount,
                unattributedAttemptCount = meta.UnattributedAttemptCount,
                warnings = meta.Warnings
            } : null
        };

    private static async Task<CodexOAuthUsageSnapshot> ReadUsageAsync(
        OAuthAccount account,
        OAuthAccessTokenLease lease,
        CodexOAuthProvider oauthProvider,
        CancellationToken cancellationToken)
    {
        var metadata = string.IsNullOrWhiteSpace(lease.ChatGptAccountId)
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["chatgptAccountId"] = lease.ChatGptAccountId
            };
        var identity = new OAuthIdentity(
            account.SubjectId ?? account.Id,
            account.Email,
            account.DisplayName,
            lease.ChatGptAccountId);
        return await oauthProvider.GetUsageAsync(
            new OAuthAccountContext(account.Id, identity, lease.AccessToken, metadata),
            cancellationToken).ConfigureAwait(false);
    }

    private static object ToUsageResponse(string providerId, CodexOAuthUsageSnapshot usage, OAuthQuotaPace? primaryPace, OAuthQuotaPace? secondaryPace)
        => new
        {
            providerId,
            fetchedAtUtc = usage.FetchedAtUtc,
            limitId = usage.LimitId,
            planType = usage.PlanType,
            primary = ToUsageWindowResponse(usage.Primary, primaryPace),
            secondary = ToUsageWindowResponse(usage.Secondary, secondaryPace),
            credits = usage.Credits is null
                ? null
                : new
                {
                    hasCredits = usage.Credits.HasCredits,
                    unlimited = usage.Credits.Unlimited,
                    balance = usage.Credits.Balance
                }
        };

    private static object? ToUsageWindowResponse(CodexOAuthUsageWindow? window, OAuthQuotaPace? pace)
        => window is null
            ? null
            : new
            {
                usedPercent = window.UsedPercent,
                remainingPercent = window.RemainingPercent,
                windowMinutes = window.WindowMinutes,
                resetsAtUtc = window.ResetsAtUtc,
                paceStatus = pace?.Status.ToString(),
                projectedEarlyBySeconds = pace?.ProjectedEarlyBy?.TotalSeconds,
                expectedUsedPercent = pace?.ExpectedUsedPercent,
                paceDeltaPercent = pace?.PaceDeltaPercent,
                estimatedTimeToExhaustionSeconds = pace?.EstimatedTimeToExhaustion?.TotalSeconds
            };

    private static async Task<IResult> TestModelAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        CodexAccountResolver accountResolver,
        CodexOAuthModelTestService testService,
        CodexOAuthModelTestRequest request,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var requestedProviderId = request.ProviderId?.Trim();
        var requestedModelId = request.ProviderModelId?.Trim();
        if (string.IsNullOrWhiteSpace(requestedProviderId) || string.IsNullOrWhiteSpace(requestedModelId))
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "providerId and providerModelId are required.",
                "oauth_test_request_invalid",
                "invalid_request"));
        }

        var testKeys = request.TestKeys ?? [];
        var unknownKeys = testKeys
            .Where(static key => !string.IsNullOrWhiteSpace(key))
            .Select(static key => key.Trim())
            .Distinct(StringComparer.Ordinal)
            .Where(key => !ModelTestService.AllTestKeys.Contains(key, StringComparer.Ordinal))
            .ToArray();
        if (unknownKeys.Length > 0 || testKeys.Length == 0)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                unknownKeys.Length > 0
                    ? "Unknown model test key: " + string.Join(", ", unknownKeys)
                    : "At least one model test key is required.",
                "oauth_test_keys_invalid",
                "invalid_request"));
        }

        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var storedProvider = snapshot.Providers.FirstOrDefault(provider =>
            provider.Kind == ProviderKind.CodexOAuth &&
            string.Equals(provider.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase));
        if (storedProvider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The requested Codex OAuth provider was not found.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        if (!storedProvider.Enabled)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The requested Codex OAuth provider is disabled.",
                "oauth_provider_disabled",
                "invalid_request"));
        }

        var storedModel = snapshot.ProviderModels.FirstOrDefault(model =>
            string.Equals(model.Id, requestedModelId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(model.ProviderId, storedProvider.Id, StringComparison.OrdinalIgnoreCase));
        if (storedModel is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The requested OAuth provider model was not found.",
                "oauth_model_missing",
                "invalid_request"));
        }

        var accountId = await accountResolver.ResolveAsync(
            new Provider(storedProvider.Id, storedProvider.Name, storedProvider.BaseUrl, storedProvider.Kind,
                storedProvider.Enabled, storedProvider.TestConcurrency, storedProvider.TimeoutSeconds),
            cancellationToken).ConfigureAwait(false);
        if (accountId is null)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The Codex OAuth account has not completed login.",
                "oauth_account_missing",
                "invalid_request"));
        }

        var provider = new Provider(
            storedProvider.Id,
            storedProvider.Name,
            storedProvider.BaseUrl,
            storedProvider.Kind,
            storedProvider.Enabled,
            storedProvider.TestConcurrency,
            storedProvider.TimeoutSeconds);
        var model = new ProviderModel(
            storedModel.Id,
            storedModel.ProviderId,
            storedModel.UpstreamModelId,
            isEnabled: storedModel.Enabled,
            displayName: storedModel.DisplayName,
            useFastMode: storedModel.UseFastMode);

        try
        {
            var results = await testService.RunAsync(provider, model, accountId, testKeys, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new
            {
                providerId = provider.Id,
                providerModelId = model.Id,
                results = results.ToDictionary(
                    pair => pair.Key,
                    pair => new
                    {
                        capabilityName = pair.Value.CapabilityName,
                        status = pair.Value.Status.ToString(),
                        detail = pair.Value.Detail,
                        source = pair.Value.Source,
                        testedAtUtc = pair.Value.TestedAtUtc,
                        durationMilliseconds = pair.Value.DurationMilliseconds,
                        metricJson = pair.Value.MetricJson,
                        rawRequest = pair.Value.RawRequest,
                        rawResponse = pair.Value.RawResponse
                    },
                    StringComparer.Ordinal)
            });
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                exception.Message,
                exception.Code,
                "invalid_request"));
        }
    }

    private static async Task<IResult> StartBrowserLoginAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        CodexOAuthLoginService loginService,
        CodexOAuthBrowserLoginSessionStore sessions,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var timeout = ParseTimeout(context.Request.Query["timeoutSeconds"]);
        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var storedProvider = snapshot.Providers.FirstOrDefault(provider =>
            provider.Kind == ProviderKind.CodexOAuth && provider.Enabled &&
            (string.IsNullOrWhiteSpace(requestedProviderId) ||
             string.Equals(provider.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase)));
        if (storedProvider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled Codex OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var provider = new Provider(
            storedProvider.Id,
            storedProvider.Name,
            storedProvider.BaseUrl,
            storedProvider.Kind,
            storedProvider.Enabled,
            storedProvider.TestConcurrency,
            storedProvider.TimeoutSeconds);
        CodexOAuthBrowserLoginSession session;
        try
        {
            session = await loginService.StartBrowserLoginAsync(provider, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                exception.Message,
                exception.Code,
                "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Codex OAuth provider could not be reached.",
                "oauth_provider_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The system browser could not be opened.",
                "oauth_browser_unavailable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!sessions.TryAdd(session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return Results.Conflict(OpenAiApiErrorResponse.Create(
                "A browser OAuth login transaction with the same ID already exists.",
                "oauth_login_transaction_exists",
                "invalid_request"));
        }

        var transactionId = session.Instructions.TransactionId;
        return Results.Accepted(
            $"/admin/oauth/codex/browser/{Uri.EscapeDataString(transactionId)}",
            new
            {
                transactionId,
                authorizationUri = session.Instructions.AuthorizationUri,
                redirectUri = session.Instructions.RedirectUri,
                expiresAtUtc = session.Instructions.ExpiresAtUtc,
                status = "pending"
            });
    }

    private static async Task<IResult> GetBrowserLoginStatusAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthBrowserLoginSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (!sessions.TryGet(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The OAuth login transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }

        return Results.Ok(ReadStatus(session));
    }

    private static async Task<IResult> CancelBrowserLoginAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthBrowserLoginSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (!sessions.TryRemove(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The OAuth login transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }

        session.Cancel();
        await session.DisposeAsync().ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> StartDeviceLoginAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        CodexOAuthLoginService loginService,
        CodexOAuthDeviceCodeSessionStore sessions,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var timeout = ParseTimeout(context.Request.Query["timeoutSeconds"]);
        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var storedProvider = snapshot.Providers.FirstOrDefault(provider =>
            provider.Kind == ProviderKind.CodexOAuth && provider.Enabled &&
            (string.IsNullOrWhiteSpace(requestedProviderId) ||
             string.Equals(provider.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase)));
        if (storedProvider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled Codex OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var provider = new Provider(
            storedProvider.Id,
            storedProvider.Name,
            storedProvider.BaseUrl,
            storedProvider.Kind,
            storedProvider.Enabled,
            storedProvider.TestConcurrency,
            storedProvider.TimeoutSeconds);
        CodexOAuthDeviceCodeSession session;
        try
        {
            session = await loginService.StartDeviceCodeLoginAsync(provider, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                exception.Message,
                exception.Code,
                "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Codex OAuth provider could not be reached.",
                "oauth_provider_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        if (!sessions.TryAdd(session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return Results.Conflict(OpenAiApiErrorResponse.Create(
                "A device-code login transaction with the same ID already exists.",
                "oauth_login_transaction_exists",
                "invalid_request"));
        }

        var transactionId = session.Instructions.TransactionId;
        return Results.Accepted(
            $"/admin/oauth/codex/device/{Uri.EscapeDataString(transactionId)}",
            new
            {
                transactionId,
                verificationUri = session.Instructions.VerificationUri,
                userCode = session.Instructions.UserCode,
                expiresAtUtc = session.Instructions.ExpiresAtUtc,
                status = "pending"
            });
    }

    private static async Task<IResult> GetDeviceLoginStatusAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthDeviceCodeSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (!sessions.TryGet(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The OAuth login transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }

        return Results.Ok(ReadStatus(session));
    }

    private static async Task<IResult> CancelDeviceLoginAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthDeviceCodeSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false))
        {
            return Results.Empty;
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (!sessions.TryRemove(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The OAuth login transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }

        session.Cancel();
        await session.DisposeAsync().ConfigureAwait(false);
        return Results.NoContent();
    }

    private static object ReadStatus(CodexOAuthDeviceCodeSession session)
    {
        if (!session.Completion.IsCompleted)
        {
            return new
            {
                transactionId = session.Instructions.TransactionId,
                status = "pending",
                expiresAtUtc = session.Instructions.ExpiresAtUtc
            };
        }

        if (session.Completion.Status == TaskStatus.RanToCompletion)
        {
            var account = session.Completion.Result;
            return new
            {
                transactionId = session.Instructions.TransactionId,
                status = "succeeded",
                accountId = account.Id,
                displayName = account.EffectiveDisplayName,
                email = account.Email,
                subjectId = account.SubjectId
            };
        }

        if (session.Completion.IsCanceled)
        {
            return new
            {
                transactionId = session.Instructions.TransactionId,
                status = "cancelled"
            };
        }

        var exception = session.Completion.Exception?.GetBaseException();
        var code = exception is OAuthTokenException oauthException
            ? oauthException.Code
            : "oauth_login_failed";
        return new
        {
            transactionId = session.Instructions.TransactionId,
            status = "failed",
            errorCode = code
        };
    }

    private static object ReadStatus(CodexOAuthBrowserLoginSession session)
    {
        if (!session.Completion.IsCompleted)
        {
            return new
            {
                transactionId = session.Instructions.TransactionId,
                status = "pending",
                expiresAtUtc = session.Instructions.ExpiresAtUtc
            };
        }

        if (session.Completion.Status == TaskStatus.RanToCompletion)
        {
            var account = session.Completion.Result;
            return new
            {
                transactionId = session.Instructions.TransactionId,
                status = "succeeded",
                accountId = account.Id,
                displayName = account.EffectiveDisplayName,
                email = account.Email,
                subjectId = account.SubjectId
            };
        }

        if (session.Completion.IsCanceled)
        {
            return new
            {
                transactionId = session.Instructions.TransactionId,
                status = "cancelled"
            };
        }

        var exception = session.Completion.Exception?.GetBaseException();
        var code = exception switch
        {
            OAuthTokenException oauthException => oauthException.Code,
            TimeoutException => "oauth_login_timeout",
            _ => "oauth_login_failed"
        };
        return new
        {
            transactionId = session.Instructions.TransactionId,
            status = "failed",
            errorCode = code
        };
    }

    private static TimeSpan ParseTimeout(string? value)
        => int.TryParse(value, out var seconds) && seconds is >= 30 and <= 900
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromMinutes(10);

    private static async Task<bool> RejectNonLoopbackAsync(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is not null && IPAddress.IsLoopback(address))
        {
            return false;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await Results.Json(OpenAiApiErrorResponse.Create(
            "OAuth management endpoints accept loopback clients only.",
            "oauth_admin_loopback_only",
            "authentication_error"), statusCode: StatusCodes.Status403Forbidden)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
        return true;
    }
}


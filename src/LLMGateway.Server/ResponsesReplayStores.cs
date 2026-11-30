using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Server;

/// <summary>Owns legacy and portable replay state for one Gateway host lifetime.</summary>
public sealed class ResponsesReplayStores
{
    public ResponsesConversationReplayStore DirectLegacy { get; } = new();

    public ResponsesConversationReplayStore RaceLegacy { get; } = new();

    public ResponsesConversationReplayStore Portable { get; } = new();

    internal static string GetAuthenticatedPartition(HttpContext context)
        => GatewayAuthenticationPartitionAccessor.Get(context)?.Key ??
           throw new InvalidOperationException("Responses replay requires an authenticated caller partition.");

    internal static string CreateRouteKey(Provider provider, ProviderModel model, string upstreamModelId,
        UpstreamProtocol protocol, string? oauthAccountId, CodexReplayAccountBinding? binding,
        string? providerCredentialId = null)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            ProviderId = provider.Id,
            ProviderKind = provider.Kind,
            ProviderModelId = model.Id,
            UpstreamModelId = upstreamModelId,
            BaseUrl = provider.BaseUrl,
            Protocol = protocol,
            OAuthAccountId = oauthAccountId,
            ChatGptAccountId = binding?.ChatGptAccountId,
            SubjectId = binding?.SubjectId,
            ProviderCredentialId = providerCredentialId
        })));

    internal int CleanupExpiredEntries()
        => DirectLegacy.CleanupExpiredEntries()
           + RaceLegacy.CleanupExpiredEntries()
           + Portable.CleanupExpiredEntries();
}

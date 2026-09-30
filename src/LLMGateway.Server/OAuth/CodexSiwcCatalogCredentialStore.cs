using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Stores SIWC permission separately from the legacy Codex inference credential.
/// This token is only consumed by the OpenAI account model-catalog endpoint.
/// </summary>
public sealed class CodexSiwcCatalogCredentialStore(
    IStoredGatewayConfigurationRepository settings,
    IOAuthTokenProtector protector)
{
    private const string HostIdSetting = "Codex.SIWC.ExtAgentHostId";
    private const string CredentialSetting = "Codex.SIWC.ModelCatalogCredential";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim HostIdLock = new(1, 1);

    private readonly IStoredGatewayConfigurationRepository _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    private readonly IOAuthTokenProtector _protector = protector ?? throw new ArgumentNullException(nameof(protector));

    public async Task<string> GetOrCreateHostIdAsync(CancellationToken cancellationToken = default)
    {
        await HostIdLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var hostId = await _settings.GetAppSettingAsync(HostIdSetting, cancellationToken).ConfigureAwait(false);
            if (IsValidHostId(hostId))
            {
                return hostId!;
            }

            var created = "urn:uuid:" + Guid.NewGuid().ToString("D");
            await _settings.SetAppSettingAsync(HostIdSetting, created, cancellationToken).ConfigureAwait(false);
            return created;
        }
        finally
        {
            HostIdLock.Release();
        }
    }

    public async Task SetHostIdAsync(string hostId, CancellationToken cancellationToken = default)
    {
        if (!IsValidHostId(hostId))
        {
            throw new ArgumentException("The SIWC host ID must be a UUID URN.", nameof(hostId));
        }

        await HostIdLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _settings.SetAppSettingAsync(HostIdSetting, hostId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            HostIdLock.Release();
        }
    }

    public async Task<CodexSiwcCatalogCredential?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var json = await _settings.GetAppSettingAsync(CredentialSetting, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json) || json.Trim() is "{}" or "null")
        {
            return null;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<StoredCredential>(json, JsonOptions);
            if (stored is null ||
                string.IsNullOrWhiteSpace(stored.ClientId) ||
                string.IsNullOrWhiteSpace(stored.SubjectId) ||
                !IsValidHostId(stored.ExtAgentHostId) ||
                string.IsNullOrWhiteSpace(stored.ProtectedAccessToken) ||
                string.IsNullOrWhiteSpace(stored.Scope) || !HasCatalogPermission(stored.Scope) ||
                stored.ExpiresAtUtc == default)
            {
                throw new JsonException();
            }

            return new CodexSiwcCatalogCredential(
                stored.ClientId,
                stored.ExtAgentHostId!,
                stored.SubjectId,
                stored.Email,
                stored.DisplayName ?? "OpenAI 账号",
                _protector.Unprotect(stored.ProtectedAccessToken),
                UnprotectOptional(stored.ProtectedRefreshToken),
                UnprotectOptional(stored.ProtectedIdToken),
                stored.ExpiresAtUtc,
                stored.Scope,
                stored.Revision);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or CryptographicException or FormatException)
        {
            throw new OAuthTokenException(
                "codex_siwc_catalog_credential_invalid",
                "The OpenAI model-catalog authorization saved on this device is invalid. Reauthorize model-list access.");
        }
    }

    public async Task SaveAsync(CodexSiwcCatalogCredential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (string.IsNullOrWhiteSpace(credential.ClientId) ||
            string.IsNullOrWhiteSpace(credential.SubjectId) ||
            string.IsNullOrWhiteSpace(credential.AccessToken) ||
            string.IsNullOrWhiteSpace(credential.Scope) || !HasCatalogPermission(credential.Scope) ||
            !IsValidHostId(credential.ExtAgentHostId) ||
            credential.ExpiresAtUtc == default)
        {
            throw new ArgumentException("The OpenAI model-catalog credential is incomplete.", nameof(credential));
        }

        CodexSiwcCatalogCredential? previous;
        try
        {
            previous = await ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception) when (exception.Code == "codex_siwc_catalog_credential_invalid")
        {
            // A fresh, fully validated user authorization may replace an unreadable
            // prior grant; never discard it before the replacement is ready to save.
            previous = null;
        }
        var stored = new StoredCredential(
            credential.ClientId,
            credential.ExtAgentHostId,
            credential.SubjectId,
            credential.Email,
            credential.DisplayName,
            _protector.Protect(credential.AccessToken),
            ProtectOptional(credential.RefreshToken),
            ProtectOptional(credential.IdToken),
            credential.ExpiresAtUtc,
            credential.Scope,
            Math.Max(credential.Revision, checked((previous?.Revision ?? 0) + 1)));

        await _settings.SetAppSettingAsync(
            CredentialSetting,
            JsonSerializer.Serialize(stored, JsonOptions),
            cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteAsync(CancellationToken cancellationToken = default)
        => _settings.SetAppSettingAsync(CredentialSetting, "{}", cancellationToken);

    private string? ProtectOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : _protector.Protect(value);

    private string? UnprotectOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : _protector.Unprotect(value);

    private static bool IsValidHostId(string? value)
        => value is not null &&
           value.StartsWith("urn:uuid:", StringComparison.Ordinal) &&
           Guid.TryParseExact(value[9..], "D", out _);

    private static bool HasCatalogPermission(string scope)
        => scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal);

    private sealed record StoredCredential(
        string ClientId,
        string? ExtAgentHostId,
        string SubjectId,
        string? Email,
        string? DisplayName,
        string ProtectedAccessToken,
        string? ProtectedRefreshToken,
        string? ProtectedIdToken,
        DateTimeOffset ExpiresAtUtc,
        string Scope,
        long Revision);
}

/// <summary>Unprotected SIWC token material, kept only in memory while making a model-list request.</summary>
public sealed record CodexSiwcCatalogCredential(
    string ClientId,
    string ExtAgentHostId,
    string SubjectId,
    string? Email,
    string DisplayName,
    string AccessToken,
    string? RefreshToken,
    string? IdToken,
    DateTimeOffset ExpiresAtUtc,
    string Scope,
    long Revision)
{
    public override string ToString() => "[REDACTED OPENAI MODEL-CATALOG CREDENTIAL]";
}

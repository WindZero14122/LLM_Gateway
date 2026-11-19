using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Authenticates possession of a locally trusted credential, never self-declared JWT claims.
/// The local profile is read-only; no refresh, account import or network request is performed.
/// </summary>
public sealed class CodexClientTokenValidator
{
    private const int MaxAuthFileBytes = 1024 * 1024;
    private readonly IOAuthCredentialRepository _repository;
    private readonly IOAuthTokenProtector _protector;
    private readonly Func<string?> _authFilePath;

    public CodexClientTokenValidator(IOAuthCredentialRepository repository, IOAuthTokenProtector protector)
        : this(repository, protector, ResolveAuthFilePath) { }

    internal CodexClientTokenValidator(IOAuthCredentialRepository repository, IOAuthTokenProtector protector, Func<string?> authFilePath)
    {
        _repository = repository;
        _protector = protector;
        _authFilePath = authFilePath;
    }

    public async Task<CodexClientToken?> ValidateAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        var address = request.HttpContext.Connection.RemoteIpAddress;
        if (address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)) return null;
        var claims = CodexClientToken.TryRead(request);
        if (claims is null) return null;
        var bearer = request.Headers.Authorization.ToString()["Bearer ".Length..].Trim();

        try
        {
            if (await MatchesLocalProfileAsync(bearer, claims.AccountId, cancellationToken).ConfigureAwait(false)) return claims;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            // Missing, locked, malformed or keyring-only profiles fail closed.
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var legacyAccount = await _repository.FindAccountAsync(claims.AccountId, cancellationToken).ConfigureAwait(false);
            if (legacyAccount is not null)
            {
                try
                {
                    if (await MatchesPersistedAccountAsync(
                            legacyAccount,
                            claims,
                            bearer,
                            now,
                            cancellationToken).ConfigureAwait(false))
                    {
                        return claims;
                    }
                }
                catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException or ArgumentException)
                {
                    // A corrupt legacy credential must not hide another matching Codex registration.
                }
            }

            if (_repository is ICodexOAuthAccountLookup codexAccountLookup)
            {
                var providerKeyedAccounts = await codexAccountLookup
                    .ListProviderKeyedCodexAccountsAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (var account in providerKeyedAccounts)
                {
                    try
                    {
                        if (string.Equals(account.Id, account.ProviderId, StringComparison.Ordinal) &&
                            await MatchesPersistedAccountAsync(
                                account,
                                claims,
                                bearer,
                                now,
                                cancellationToken).ConfigureAwait(false))
                        {
                            return claims;
                        }
                    }
                    catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException or ArgumentException)
                    {
                        // A corrupt stored credential must not hide another valid matching Codex registration.
                    }
                }
            }

            return null;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<bool> MatchesPersistedAccountAsync(
        OAuthAccount account,
        CodexClientToken claims,
        string bearer,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (account.Kind != OAuthProviderKind.Codex || !account.IsUsable(now) ||
            !CodexAccountResolver.MatchesClientIdentity(account, claims))
        {
            return false;
        }

        var credential = await _repository.GetCredentialAsync(account.Id, cancellationToken).ConfigureAwait(false);
        return credential is not null &&
            string.Equals(credential.AccountId, account.Id, StringComparison.Ordinal) &&
            credential.ExpiresAtUtc > now &&
            SameSecret(bearer, _protector.Unprotect(credential.ProtectedAccessToken));
    }

    private async Task<bool> MatchesLocalProfileAsync(string bearer, string accountId, CancellationToken cancellationToken)
    {
        var path = _authFilePath();
        if (string.IsNullOrWhiteSpace(path)) return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxAuthFileBytes) return false;
        var bytes = new byte[MaxAuthFileBytes + 1];
        try
        {
            var length = 0;
            while (length < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
            }
            if (length > MaxAuthFileBytes) return false;
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object ||
                !tokens.TryGetProperty("access_token", out var access) || access.ValueKind != JsonValueKind.String ||
                !tokens.TryGetProperty("account_id", out var account) || account.ValueKind != JsonValueKind.String ||
                !string.Equals(account.GetString(), accountId, StringComparison.Ordinal)) return false;
            return SameSecret(bearer, access.GetString() ?? string.Empty);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static bool SameSecret(string supplied, string trusted)
    {
        var left = Encoding.UTF8.GetBytes(supplied);
        var right = Encoding.UTF8.GetBytes(trusted);
        try { return CryptographicOperations.FixedTimeEquals(left, right); }
        finally
        {
            CryptographicOperations.ZeroMemory(left);
            CryptographicOperations.ZeroMemory(right);
        }
    }

    private static string? ResolveAuthFilePath()
    {
        var profile = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(profile))
        {
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(user)) return null;
            profile = Path.Combine(user, ".codex");
        }
        return Path.Combine(profile, "auth.json");
    }
}

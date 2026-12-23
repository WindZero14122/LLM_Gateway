using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Sync;
using Store = LLMGateway.Infrastructure.Sync.WebDavKeyLayoutStore;

namespace LLMGateway.Infrastructure.Sync;

internal interface IWebDavKeyLayoutTransport
{
    Task<Store.Scope?> VerifyAsync(
        Uri address,
        string account,
        string password,
        string space,
        string passphrase,
        string expectedFingerprint,
        Guid generation,
        WebDavKeyLayoutLoopbackProof.IContext context,
        CancellationToken ct,
        Func<HttpClient, AuthenticationHeaderValue, VaultHeader, Task>? verifiedOperation = null);
}

// Production HTTPS transport for paired provider-key-layout v1/v2 operations.
// Enforces OS system certificate trust, exact hostname validation, no redirects, no cookies,
// no proxy, no pre-authentication, and lock-scoped authorization immediately before every send.
// Never accepts custom test roots or bypasses TLS validation.
internal sealed class WebDavKeyLayoutHttpsTransport : IWebDavKeyLayoutTransport
{
    internal const int MaximumVaultBytes = 16 * 1024;
    internal const int MaximumAuthorityHeadBytes = 256 * 1024;
    internal static readonly WebDavKeyLayoutHttpsTransport SystemDefault = new();

    private readonly Func<HttpMessageHandler>? handlerFactory;

    private WebDavKeyLayoutHttpsTransport()
    {
        handlerFactory = null;
    }

    // Internal test seam strictly for exercising HTTP challenge/header/size rules without
    // disabling TLS or injecting custom certificate roots into production.
    internal WebDavKeyLayoutHttpsTransport(Func<HttpMessageHandler> handlerFactory)
    {
        this.handlerFactory = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
    }

    internal static bool IsValidProductionAddress(Uri address, out string? reason)
    {
        if (!address.IsAbsoluteUri || address.Scheme != "https")
        {
            reason = "Only HTTPS URLs are allowed.";
            return false;
        }
        if (address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
        {
            reason = "URL must not contain user info, query parameters, or fragments.";
            return false;
        }
        var raw = address.AbsoluteUri;
        if (!raw.EndsWith('/') || raw.Contains('%') || raw.Contains('\\') || address.AbsolutePath.Contains("//"))
        {
            reason = "URL must be a canonical trailing-slash directory path.";
            return false;
        }
        var hostName = address.IdnHost.TrimEnd('.');
        if (string.Equals(hostName, "localhost", StringComparison.OrdinalIgnoreCase) ||
            hostName.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Localhost addresses require the isolated loopback test proof, not production transport.";
            return false;
        }
        if (IPAddress.TryParse(address.IdnHost, out var ip))
        {
            var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            if (IPAddress.IsLoopback(normalized))
            {
                reason = "Loopback addresses require the isolated loopback test proof, not production transport.";
                return false;
            }
        }
        reason = null;
        return true;
    }

    internal static SocketsHttpHandler CreateProductionHandler()
        => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PreAuthenticate = false,
            Credentials = null,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxResponseHeadersLength = 16,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                CertificateRevocationCheckMode = X509RevocationMode.Online,
                RemoteCertificateValidationCallback = null
            }
        };

    public async Task<Store.Scope?> VerifyAsync(
        Uri address,
        string account,
        string password,
        string space,
        string passphrase,
        string expectedFingerprint,
        Guid generation,
        WebDavKeyLayoutLoopbackProof.IContext context,
        CancellationToken ct,
        Func<HttpClient, AuthenticationHeaderValue, VaultHeader, Task>? verifiedOperation = null)
    {
        if (!IsValidProductionAddress(address, out _) && handlerFactory is null)
            return null;
        if (!address.IsAbsoluteUri || address.Scheme != "https" ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0 ||
            !address.AbsolutePath.EndsWith('/') ||
            string.IsNullOrEmpty(account) || account != account.Trim() || account.Contains(':') || account.Any(char.IsControl) ||
            string.IsNullOrEmpty(password) || generation == Guid.Empty ||
            !IsLowerHexSha256(expectedFingerprint))
            return null;
        try
        {
            if (SyncScopePolicy.ValidateSpaceId(space) != space)
                return null;
        }
        catch (ArgumentException)
        {
            return null;
        }

        var vaultUri = new Uri(address, $"LLMGateway/{space}/vault.json");
        using var handler = handlerFactory is not null ? handlerFactory() : CreateProductionHandler();
        using var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = MaximumAuthorityHeadBytes
        };

        // 1. Anonymous challenge probe: credentials are NEVER sent unless the origin explicitly
        // responds 401 Unauthorized with a Basic WWW-Authenticate challenge.
        using var anon = new HttpRequestMessage(HttpMethod.Get, vaultUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        using var challenge = await context.Checked(generation, () => http.SendAsync(anon, HttpCompletionOption.ResponseHeadersRead, ct))
            .ConfigureAwait(false);
        if (challenge.StatusCode != HttpStatusCode.Unauthorized ||
            !challenge.Headers.WwwAuthenticate.Any(x => x.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)))
            return null;

        // 2. Authenticated vault verification with exact fingerprint and passphrase unlock.
        using var request = new HttpRequestMessage(HttpMethod.Get, vaultUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        var rawAuth = Encoding.UTF8.GetBytes(account + ":" + password);
        AuthenticationHeaderValue authHeader;
        try
        {
            authHeader = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(rawAuth));
            request.Headers.Authorization = authHeader;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawAuth);
        }

        using var response = await context.Checked(generation, () => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            return null;
        if (response.Content.Headers.ContentLength is > MaximumVaultBytes)
            return null;
        await response.Content.LoadIntoBufferAsync(MaximumVaultBytes, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        VaultHeader? header;
        try
        {
            header = JsonSerializer.Deserialize<VaultHeader>(body);
        }
        catch (JsonException)
        {
            return null;
        }
        if (header is null || header.SpaceId != space)
            return null;
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(header)));
        if (fingerprint != expectedFingerprint)
            return null;
        try
        {
            var key = SyncVaultCrypto.UnlockDataKey(header, passphrase);
            CryptographicOperations.ZeroMemory(key);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }

        if (verifiedOperation is not null)
            await verifiedOperation(http, authHeader, header).ConfigureAwait(false);

        return context.Finish(generation, () => Store.Scope.FromVerifiedIdentity(address.AbsoluteUri, account, fingerprint));
    }

    private static bool IsLowerHexSha256(string? value)
        => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

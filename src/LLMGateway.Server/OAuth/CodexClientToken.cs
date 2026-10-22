using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Reads the ChatGPT token a locally installed Codex client sends when its
/// built-in <c>openai</c> provider is redirected to this gateway through
/// <c>openai_base_url</c>.
/// </summary>
public sealed record CodexClientToken(string AccountId, string? SubjectId, string? Email, DateTimeOffset? ExpiresAtUtc)
{
    private const string AccountIdHeader = "chatgpt-account-id";

    /// <summary>
    /// Returns null unless the request carries a decodable ChatGPT bearer token
    /// with both the account header and the matching token claim. Anything else
    /// is left to normal Local API Key authentication.
    /// </summary>
    public static CodexClientToken? TryRead(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var headerValue = request.Headers[AccountIdHeader].ToString().Trim();
        if (headerValue.Length == 0)
        {
            return null;
        }

        var authorization = request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorization["Bearer ".Length..].Trim();
        if (!TryReadClaims(token, out var claims))
        {
            return null;
        }

        // This is claim parsing only. Authentication additionally requires an
        // exact trusted credential match in CodexClientTokenValidator.
        if (!string.Equals(claims.AccountId, headerValue, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return claims;
    }

    private static bool TryReadClaims(string token, out CodexClientToken claims)
    {
        claims = null!;
        var parts = token.Split('.');
        if (parts.Length != 3 || parts[1].Length == 0)
        {
            return false;
        }

        byte[] payload;
        try
        {
            payload = DecodeBase64Url(parts[1]);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var accountId = ReadAuthClaim(root, "chatgpt_account_id");
            if (string.IsNullOrWhiteSpace(accountId))
            {
                return false;
            }

            if (!root.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out var seconds)) return false;
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (expiresAt <= DateTimeOffset.UtcNow) return false;

            claims = new CodexClientToken(
                accountId,
                ReadString(root, "sub"),
                ReadString(root, "email"),
                expiresAt);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentOutOfRangeException)
        {
            return false;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized = (normalized.Length % 4) switch
        {
            2 => normalized + "==",
            3 => normalized + "=",
            _ => normalized,
        };
        return Convert.FromBase64String(normalized);
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadAuthClaim(JsonElement root, string name)
        => root.TryGetProperty("https://api.openai.com/auth", out var auth) && auth.ValueKind == JsonValueKind.Object
            ? ReadString(auth, name)
            : null;

    /// <summary>Redacted form for diagnostics; never returns token material.</summary>
    public string Describe() => $"account={AccountId} subject={SubjectId ?? "<none>"}";

    /// <summary>Only the identity established by the authenticator may select an OAuth account.</summary>
    public static CodexClientToken? GetAuthenticated(HttpContext context) =>
        context.Items.TryGetValue(typeof(CodexClientToken), out var value) ? value as CodexClientToken : null;
}

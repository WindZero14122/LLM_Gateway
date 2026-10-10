using LLMGateway.Core;

namespace LLMGateway.App;

/// <summary>Structured failure raised when the embedded gateway returns an OAuth model-catalog error.</summary>
public sealed class OAuthModelCatalogException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public enum OAuthModelCatalogRecoveryAction
{
    None,
    ProviderLogin,
    CatalogAuthorization
}

/// <summary>Maps sanitized catalog error codes to the recovery flow the desktop UI can offer.</summary>
public static class OAuthModelCatalogRecovery
{
    public static OAuthModelCatalogRecoveryAction ResolveAction(ProviderKind providerKind, string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return OAuthModelCatalogRecoveryAction.None;

        return code switch
        {
            "oauth_account_missing" or "oauth_login_required" => OAuthModelCatalogRecoveryAction.ProviderLogin,
            "codex_siwc_catalog_login_required" or "codex_siwc_account_mismatch" or "codex_siwc_permission_missing"
                when providerKind == ProviderKind.CodexOAuth => OAuthModelCatalogRecoveryAction.CatalogAuthorization,
            _ => OAuthModelCatalogRecoveryAction.None
        };
    }
}

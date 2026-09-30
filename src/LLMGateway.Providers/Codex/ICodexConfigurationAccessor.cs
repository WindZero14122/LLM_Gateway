namespace LLMGateway.Providers.Codex;

/// <summary>
/// Supplies the current Codex OAuth and Responses protocol settings.
/// Implementations may replace the snapshot while the process is running;
/// callers must read the property once per outbound operation.
/// </summary>
public interface ICodexConfigurationAccessor
{
    CodexOAuthOptions OAuthOptions { get; }

    CodexCompatibilityProfile CompatibilityProfile { get; }

    /// <summary>Catalog-only request settings, independent of the inference profile.</summary>
    CodexCompatibilityProfile ModelCatalogProfile => CompatibilityProfile;
}

/// <summary>Adapter used by unit tests and callers with a fixed configuration.</summary>
public sealed class FixedCodexConfigurationAccessor : ICodexConfigurationAccessor
{
    public FixedCodexConfigurationAccessor(
        CodexOAuthOptions oauthOptions,
        CodexCompatibilityProfile? compatibilityProfile = null)
    {
        OAuthOptions = oauthOptions ?? throw new ArgumentNullException(nameof(oauthOptions));
        CompatibilityProfile = compatibilityProfile ?? CodexCompatibilityProfile.Unconfigured();
    }

    public CodexOAuthOptions OAuthOptions { get; }

    public CodexCompatibilityProfile CompatibilityProfile { get; }
}

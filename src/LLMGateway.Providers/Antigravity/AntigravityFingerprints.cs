namespace LLMGateway.Providers.Antigravity;

/// <summary>
/// Client fingerprints for the Antigravity control plane. Kept in its own type because record
/// primary-constructor defaults cannot reference members of the record being declared.
/// </summary>
public static class AntigravityFingerprints
{
    /// <summary>
    /// Bundled Antigravity client version, the floor for the model-catalog fingerprint. Cloud Code
    /// Assist gates its catalog on this number, so an outdated value makes upstream hide newer
    /// model series entirely; <see cref="AntigravityClientVersionProvider"/> refreshes it from the
    /// official auto-updater manifest and this constant is only the offline fallback.
    /// </summary>
    public const string DefaultClientVersion = "2.31.2";

    /// <summary>Official Antigravity auto-updater manifest base, the same source the upstream CLI polls.</summary>
    public const string ManifestEndpointBase = "https://antigravity-hub-auto-updater-974169037036.us-central1.run.app/manifest";

    /// <summary>Fingerprint used for model discovery when no live version has been resolved yet.</summary>
    public const string CatalogUserAgent = "antigravity/hub/" + DefaultClientVersion + " windows/x64";
}
namespace LLMGateway.Server.OAuth;

/// <summary>Optional one-request correlation within the embedded desktop host. Scope keys
/// never leave the process; the nonce merely correlates the existing authenticated fetch.</summary>
public sealed class CodexCatalogScopeWitness
{
    public const string RequestHeader = "X-LG-Desktop-Catalog-Request";
    private const int Capacity = 32;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Observation> _pending = [];

    public Observation? Register(string providerId, string expectedScope)
    {
        lock (_gate)
        {
            if (_pending.Count >= Capacity) return null;
            var requestId = Guid.NewGuid();
            var observation = new Observation(requestId, providerId, expectedScope, () =>
            {
                lock (_gate) _pending.Remove(requestId);
            });
            _pending.Add(requestId, observation);
            return observation;
        }
    }

    internal void Record(string? request, string providerId, string? actualScope, string? failureCode = null)
    {
        if (!Guid.TryParseExact(request, "N", out var requestId)) return;
        lock (_gate)
        {
            if (_pending.TryGetValue(requestId, out var observation))
                observation.Complete(providerId, actualScope, failureCode);
        }
    }

    public sealed class Observation(Guid requestId, string providerId, string expectedScope, Action release) : IDisposable
    {
        private Action? _release = release;
        private int _result;
        public string RequestId { get; } = requestId.ToString("N");
        public bool Confirmed => Volatile.Read(ref _result) == 1;
        public bool AccountRejected => Volatile.Read(ref _result) == 2;

        internal void Complete(string actualProvider, string? actualScope, string? failureCode)
        {
            if (!string.Equals(actualProvider, providerId, StringComparison.OrdinalIgnoreCase)) return;
            var outcome = failureCode is null
                ? string.Equals(expectedScope, actualScope, StringComparison.Ordinal) ? 1 : 2
                : IsAccountRejection(failureCode) ? 2 : 3;
            Interlocked.CompareExchange(ref _result, outcome, 0);
        }

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private static bool IsAccountRejection(string code) => code is
        "oauth_account_missing" or "oauth_provider_missing" or "oauth_account_changed" or "oauth_account_disabled" or
        "oauth_login_required" or "oauth_access_revoked" or "oauth_credential_invalid" or "oauth_credential_missing" or
        "oauth_refresh_token_missing" or "codex_siwc_account_mismatch" or "codex_siwc_permission_missing" or
        "codex_siwc_catalog_credential_invalid" or "codex_siwc_catalog_login_required" or
        "codex_models_http_401" or "codex_models_http_403";
}

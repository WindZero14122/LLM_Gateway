using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

internal static class ProviderCredentialOrderRules
{
    public static bool ShowsManagedEditor(ProviderCredentialStrategy savedStrategy)
        => savedStrategy is ProviderCredentialStrategy.PrimaryBackup or ProviderCredentialStrategy.RoundRobin;

    public static StoredProviderCredential? SelectSingleKeyCredential(
        IReadOnlyList<StoredProviderCredential> credentials, string? primaryCredentialId)
        => primaryCredentialId is null
            ? null
            : credentials.FirstOrDefault(credential =>
                string.Equals(credential.Id, primaryCredentialId, StringComparison.OrdinalIgnoreCase));

    public static bool CanReturnToSingle(StoredProviderCredential? credential)
        => credential?.Enabled == true;

    public static bool HasPendingSave(
        ProviderCredentialStrategy savedStrategy,
        ProviderCredentialStrategy selectedStrategy,
        int credentialCount,
        bool migrationRequested,
        bool primaryChanged,
        bool credentialValuesChanged)
        => savedStrategy == ProviderCredentialStrategy.LegacySingle
            ? migrationRequested || credentialCount > 1 || primaryChanged || credentialValuesChanged
            : selectedStrategy != savedStrategy || primaryChanged || credentialValuesChanged;

    public static ProviderCredentialStrategy GetManagedStrategyAfterAddingKey(
        ProviderCredentialStrategy savedStrategy, ProviderCredentialStrategy selectedStrategy)
        => selectedStrategy != ProviderCredentialStrategy.LegacySingle
            ? selectedStrategy
            : savedStrategy is ProviderCredentialStrategy.PrimaryBackup or ProviderCredentialStrategy.RoundRobin
                ? savedStrategy
                : ProviderCredentialStrategy.PrimaryBackup;

    public static ProviderCredentialStrategy ResolveSaveStrategy(ProviderCredentialStrategy savedStrategy,
        ProviderCredentialStrategy previousDraftStrategy, ProviderCredentialStrategy selectedStrategy,
        bool migrationRequested, bool targetChanged, int credentialCount)
        => savedStrategy == ProviderCredentialStrategy.LegacySingle && previousDraftStrategy == ProviderCredentialStrategy.LegacySingle
            ? migrationRequested || targetChanged || credentialCount > 1 ? ProviderCredentialStrategy.PrimaryBackup : ProviderCredentialStrategy.LegacySingle
            : selectedStrategy;

    public static bool RequiresNoEnabledKeysConfirmation(bool providerEnabled, bool hadEnabledKey, bool hasEnabledKey)
        => providerEnabled && hadEnabledKey && !hasEnabledKey;

    public static bool CanReorder(bool hasMultipleRows, bool migrationLocked, bool isTesting)
        => hasMultipleRows && !migrationLocked && !isTesting;

    public static bool TryMove(List<StoredProviderCredential> draft, string credentialId, int targetIndex,
        ProviderCredentialStrategy strategy, ref string? primaryId)
    {
        if (targetIndex < 0 || targetIndex >= draft.Count) return false;
        var ordered = draft.OrderBy(static credential => credential.SortOrder).ToArray();
        var sourceIndex = Array.FindIndex(ordered, credential =>
            string.Equals(credential.Id, credentialId, StringComparison.OrdinalIgnoreCase));
        if (sourceIndex < 0 || sourceIndex == targetIndex) return false;

        var moved = ordered[sourceIndex];
        if (sourceIndex < targetIndex)
            Array.Copy(ordered, sourceIndex + 1, ordered, sourceIndex, targetIndex - sourceIndex);
        else
            Array.Copy(ordered, targetIndex, ordered, targetIndex + 1, sourceIndex - targetIndex);
        ordered[targetIndex] = moved;

        for (var index = 0; index < ordered.Length; index++)
            draft[index] = ordered[index] with { SortOrder = index * 10 };
        if (strategy == ProviderCredentialStrategy.PrimaryBackup) primaryId = draft[0].Id;
        return true;
    }
}

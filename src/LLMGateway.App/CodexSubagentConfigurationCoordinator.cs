using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

/// <summary>Coordinates saved preferences with reversible Codex file writes.</summary>
public sealed class CodexSubagentConfigurationCoordinator(
    CodexIntegrationManager integration,
    IStoredGatewayConfigurationRepository repository)
{
    public CodexSubagentOptions Options { get; private set; } = CodexSubagentOptions.Default;
    public bool IsLoaded { get; private set; }
    public Exception? LoadError { get; private set; }
    public bool PreferenceSavePending { get; private set; }

    public async Task LoadAsync()
    {
        try
        {
            var json = await repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
            if (string.IsNullOrWhiteSpace(json))
            {
                Options = CodexSubagentOptions.Default;
                var inspection = integration.GetSubagentStatus().Inspection;
                if (inspection.Status == CodexSubagentConfigStatus.Applied)
                {
                    // Import an existing managed choice without changing its restore anchors.
                    Options = Options with
                    {
                        FollowMainAgent = inspection.IsFollowingMain,
                        TargetPublicModelId = inspection.ManagedModelSlug,
                        ReasoningEffort = inspection.ManagedReasoningEffort
                    };
                }
            }
            else
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty(nameof(CodexSubagentOptions.FollowMainAgent), out var follow) ||
                    follow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException("Saved Codex subagent preferences are invalid.");
                Options = JsonSerializer.Deserialize<CodexSubagentOptions>(json)
                    ?? throw new InvalidOperationException("Saved Codex subagent preferences are invalid.");
                ValidatePreference(Options);
            }
            PreferenceSavePending = false;
            var connection = integration.GetStatus();
            var managed = integration.GetSubagentStatus().Inspection;
            if (connection.IsApplied && managed.Status == CodexSubagentConfigStatus.Applied)
            {
                try
                {
                    var snapshot = await repository.LoadAsync();
                    var normalized = ResolvePreference(Options, snapshot);
                    var expected = ToSelection(normalized);
                    PreferenceSavePending = normalized.FollowMainAgent != managed.IsFollowingMain ||
                        (!normalized.FollowMainAgent &&
                         !string.Equals(expected.ModelSlug, managed.ManagedModelSlug, StringComparison.Ordinal) &&
                         !string.Equals(normalized.TargetPublicModelId, managed.ManagedModelSlug, StringComparison.Ordinal) &&
                         !string.Equals(CodexModelIdAlias.ToSlug(normalized.TargetPublicModelId!), managed.ManagedModelSlug, StringComparison.Ordinal)) ||
                        !string.Equals(expected.ReasoningEffort, managed.ManagedReasoningEffort, StringComparison.Ordinal);
                    if (PreferenceSavePending)
                    {
                        Options = ResolvePreference(Options with
                        {
                            FollowMainAgent = managed.IsFollowingMain,
                            TargetExposedModelId = null,
                            TargetPublicModelId = managed.ManagedModelSlug,
                            ReasoningEffort = managed.ManagedReasoningEffort,
                            LastAppliedAt = null,
                            LastVerifiedAt = null
                        }, snapshot);
                    }
                }
                catch (InvalidOperationException)
                {
                    // Missing saved models remain visible and will fail explicit validation.
                }
            }
            IsLoaded = true;
            LoadError = null;
        }
        catch (Exception exception)
        {
            IsLoaded = false;
            LoadError = exception;
        }
    }

    public async Task ApplyIntegrationAsync(
        string protectedKey, string catalogJson, int port, bool connect, CodexSubagentOptions? requested = null)
    {
        EnsureLoaded();
        if (requested is null && PreferenceSavePending)
            throw new InvalidOperationException("Save the pending subagent preferences before synchronizing the catalog.");
        var options = ResolvePreference(requested ?? Options, await repository.LoadAsync());
        var selection = ToSelection(options);
        ValidateCatalogEffort(selection, catalogJson);
        if (connect)
            integration.Apply(protectedKey, catalogJson, port, selection);
        else
            integration.Refresh(protectedKey, catalogJson, selection);
        await PersistAsync(Applied(options), configurationChanged: true);
    }

    public async Task SaveAsync(CodexSubagentOptions requested)
    {
        EnsureLoaded();
        var options = ResolvePreference(requested, await repository.LoadAsync());
        var connection = integration.GetStatus();
        if (connection.ConfigStatus == CodexUserConfigStatus.Invalid)
            throw new InvalidOperationException("Codex connection settings are invalid; no changes were applied.");
        if (connection.IsApplied)
        {
            if (!connection.SupportFilesPresent)
                throw new InvalidOperationException("Repair the Codex connection before applying subagent preferences.");
            var selection = ToSelection(options);
            ValidateCatalogEffort(selection, File.ReadAllText(connection.CatalogPath));
            integration.ApplySubagent(new CodexSubagentTarget(
                options.FollowMainAgent, selection.ModelSlug, selection.ReasoningEffort));
            await PersistAsync(Applied(options), configurationChanged: true);
        }
        else
        {
            await PersistAsync(options with
            {
                Revision = Options.Revision + 1,
                Enabled = false,
                LastAppliedAt = null,
                LastVerifiedAt = null
            }, configurationChanged: false);
        }
    }

    public async Task RestoreAsync()
    {
        integration.Restore();
        if (!IsLoaded)
            throw new CodexSubagentPreferenceSaveException(
                "Codex configuration was restored; invalid saved preferences were preserved.", LoadError);
        await PersistAsync(Options with
        {
            Revision = Options.Revision + 1,
            Enabled = false,
            LastAppliedAt = null,
            LastVerifiedAt = null
        }, configurationChanged: true);
    }

    public static CodexSubagentOptions ResolvePreference(CodexSubagentOptions options, StoredGatewaySnapshot snapshot)
    {
        ValidatePreference(options);
        if (options.FollowMainAgent)
            return options with { TargetExposedModelId = null, TargetPublicModelId = null, ReasoningEffort = null };

        // Older releases wrote the public ID into both fields. Only those records
        // may fall back to a public name; a deleted persistent ID must stay missing.
        var legacy = string.IsNullOrWhiteSpace(options.TargetExposedModelId) ||
            string.Equals(options.TargetExposedModelId, options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase);
        var matches = snapshot.ExposedModels.Where(model => model.Enabled &&
            (legacy
                ? string.Equals(model.PublicModelId, options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(CodexModelIdAlias.ToCatalogSlug(model.PublicModelId, model.Id), options.TargetPublicModelId, StringComparison.Ordinal) ||
                  string.Equals(CodexModelIdAlias.ToSlug(model.PublicModelId), options.TargetPublicModelId, StringComparison.Ordinal)
                : string.Equals(model.Id, options.TargetExposedModelId, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("The selected subagent model is missing, disabled or ambiguous; select another model.");
        var model = matches[0];
        return options with { TargetExposedModelId = model.Id, TargetPublicModelId = model.PublicModelId };
    }

    private static CodexSubagentSelection ToSelection(CodexSubagentOptions options) => options.FollowMainAgent
        ? CodexSubagentSelection.FollowMain
        : new(CodexSubagentSelectionKind.Model,
            CodexModelIdAlias.ToCatalogSlug(options.TargetPublicModelId!, options.TargetExposedModelId), options.ReasoningEffort);

    private static void ValidateCatalogEffort(CodexSubagentSelection selection, string catalogJson)
    {
        if (selection.Kind != CodexSubagentSelectionKind.Model || selection.ReasoningEffort is null) return;
        var slug = CodexModelIdAlias.ResolveCatalogSlug(selection.ModelSlug!, catalogJson)
            ?? throw new InvalidOperationException("The selected subagent model is absent from the Codex catalog.");
        using var catalog = JsonDocument.Parse(catalogJson);
        var model = catalog.RootElement.GetProperty("models").EnumerateArray()
            .Single(item => string.Equals(item.GetProperty("slug").GetString(), slug, StringComparison.Ordinal));
        if (model.TryGetProperty("supported_reasoning_levels", out var levels) &&
            (levels.ValueKind != JsonValueKind.Array || !levels.EnumerateArray().Any(level =>
                level.ValueKind == JsonValueKind.Object && level.TryGetProperty("effort", out var effort) &&
                effort.ValueKind == JsonValueKind.String && effort.GetString() == selection.ReasoningEffort)))
            throw new InvalidOperationException("The selected subagent reasoning effort is no longer supported; select another effort.");
    }

    private CodexSubagentOptions Applied(CodexSubagentOptions options) => options with
    {
        Revision = Options.Revision + 1,
        Enabled = true,
        LastAppliedAt = DateTimeOffset.UtcNow,
        LastVerifiedAt = null
    };

    private async Task PersistAsync(CodexSubagentOptions options, bool configurationChanged)
    {
        try
        {
            await repository.SetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, JsonSerializer.Serialize(options));
        }
        catch (Exception exception) when (configurationChanged)
        {
            // File state is already committed. Keep the actual choice visible and
            // prevent background refresh from replacing it with stale preferences.
            Options = options;
            PreferenceSavePending = true;
            throw new CodexSubagentPreferenceSaveException("Codex configuration changed, but saving subagent preferences failed.", exception);
        }
        Options = options;
        PreferenceSavePending = false;
    }

    private void EnsureLoaded()
    {
        if (!IsLoaded)
            throw new InvalidOperationException("Saved subagent preferences could not be loaded; no changes were applied.", LoadError);
    }

    private static void ValidatePreference(CodexSubagentOptions options)
    {
        if (!options.FollowMainAgent && string.IsNullOrWhiteSpace(options.TargetPublicModelId) &&
            string.IsNullOrWhiteSpace(options.TargetExposedModelId))
            throw new InvalidOperationException("A saved subagent model is required.");
        if (options.ReasoningEffort is not null &&
            options.ReasoningEffort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra"))
            throw new InvalidOperationException("The saved subagent reasoning effort is invalid.");
    }
}

/// <summary>The Codex file write succeeded, but preference metadata could not be saved.</summary>
public sealed class CodexSubagentPreferenceSaveException(string message, Exception? innerException)
    : Exception(message, innerException);

using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

/// <summary>Coordinates saved preferences with reversible Codex file writes.</summary>
public sealed class CodexSubagentConfigurationCoordinator(
    CodexIntegrationManager integration,
    IStoredGatewayConfigurationRepository repository,
    Func<StoredGatewaySnapshot, Task<IReadOnlyList<CodexSubagentModelCandidate>>>? statisticsProjection = null)
{
    public CodexSubagentOptions Options { get; private set; } = CodexSubagentOptions.Default;
    public bool IsLoaded { get; private set; }
    public Exception? LoadError { get; private set; }
    public bool PreferenceSavePending { get; private set; }

    // Null means external mode. An empty statistics catalog must never fall
    // back to the general Gateway picker, including when no projection exists.
    internal async Task<IReadOnlyList<CodexSubagentModelCandidate>?> StatisticsCandidatesAsync(
        StoredGatewaySnapshot snapshot)
    {
        var mode = snapshot.AppSettings is { } settings
            ? settings.GetValueOrDefault(CodexConnectionModeSettings.SettingKey)
            : await repository.GetAppSettingAsync(CodexConnectionModeSettings.SettingKey);
        if (CodexConnectionModeSettings.Parse(mode) != CodexConnectionMode.Statistics) return null;
        return statisticsProjection is null ? [] : await statisticsProjection(snapshot);
    }

    private Task<StoredGatewaySnapshot> LoadCatalogSnapshotAsync() =>
        repository.LoadRuntimeSnapshotAsync([CodexConnectionModeSettings.SettingKey]);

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
                        ModelFollowsMain = inspection.ModelFollowsMain,
                        ReasoningFollowsMain = inspection.ReasoningFollowsMain,
                        TargetPublicModelId = inspection.ManagedModelSlug,
                        ReasoningEffort = inspection.ManagedReasoningEffort,
                        NativeModelSlug = inspection.PriorModel,
                        NativeReasoningEffort = inspection.PriorReasoningEffort
                    };
                }
                else
                {
                    Options = Options with
                    {
                        NativeModelSlug = inspection.ExistingModel,
                        NativeReasoningEffort = inspection.ExistingReasoningEffort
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
                var stored = JsonSerializer.Deserialize<CodexSubagentOptions>(json)
                    ?? throw new InvalidOperationException("Saved Codex subagent preferences are invalid.");
                // A directory change may make the saved model temporarily
                // unselectable. Keep that preference visible and require an
                // explicit save instead of discarding it during load.
                ValidateStoredShape(stored);
                if (stored.NativeModelSlug is null || stored.NativeReasoningEffort is null)
                {
                    var inspection = integration.GetSubagentStatus().Inspection;
                    var nativeSlug = inspection.Status == CodexSubagentConfigStatus.Applied
                        ? inspection.PriorModel
                        : inspection.ExistingModel;
                    var nativeEffort = inspection.Status == CodexSubagentConfigStatus.Applied
                        ? inspection.PriorReasoningEffort
                        : inspection.ExistingReasoningEffort;
                    stored = stored with
                    {
                        NativeModelSlug = stored.NativeModelSlug ?? (string.IsNullOrWhiteSpace(nativeSlug) ? null : nativeSlug),
                        NativeReasoningEffort = stored.NativeReasoningEffort ?? (string.IsNullOrWhiteSpace(nativeEffort) ? null : nativeEffort)
                    };
                }
                Options = stored;
            }
            PreferenceSavePending = false;
            var connection = integration.GetStatus();
            var managed = integration.GetSubagentStatus().Inspection;
            if (connection.IsApplied && managed.Status == CodexSubagentConfigStatus.Applied)
            {
                try
                {
                    var snapshot = await LoadCatalogSnapshotAsync();
                    var statistics = await StatisticsCandidatesAsync(snapshot);
                    // Recover only metadata that points at a model present (or formerly
                    // present) in the Gateway catalog. The on-disk default_subagent_model
                    // may instead be a user-installed first-party slug, which must never
                    // be rewritten into the Gateway catalog on restart.
                    CodexSubagentOptions normalized;
                    var imported = Options with
                    {
                        FollowMainAgent = managed.IsFollowingMain,
                        ModelFollowsMain = managed.ModelFollowsMain,
                        ReasoningFollowsMain = managed.ReasoningFollowsMain,
                        TargetExposedModelId = null,
                        TargetProviderModelId = null,
                        TargetPublicModelId = managed.ManagedModelSlug,
                        ReasoningEffort = managed.ManagedReasoningEffort,
                        LastAppliedAt = null,
                        LastVerifiedAt = null,
                        ModelSource = CodexSubagentModelSource.Native
                    };
                    try
                    {
                        normalized = ResolvePreference(Options, snapshot, statistics);
                    }
                    catch (InvalidOperationException) when (statistics is null)
                    {
                        var legacy = string.IsNullOrWhiteSpace(Options.TargetExposedModelId) ||
                            string.Equals(Options.TargetExposedModelId, Options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase);
                        var gatewayBacked = Options.ModelSource == CodexSubagentModelSource.Gateway ||
                            snapshot.ExposedModels.Any(model => legacy
                                ? string.Equals(model.PublicModelId, Options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase)
                                : string.Equals(model.Id, Options.TargetExposedModelId, StringComparison.OrdinalIgnoreCase)) ||
                            snapshot.ProviderModels.Any(model =>
                                string.Equals(model.Id, Options.TargetProviderModelId, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(model.DisplayName, Options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase));
                        normalized = gatewayBacked ? imported : Options;
                    }
                    var expected = ToSelection(normalized, snapshot, statistics);
                    PreferenceSavePending = expected.FollowMainModel != managed.ModelFollowsMain ||
                        expected.FollowMainReasoning != managed.ReasoningFollowsMain ||
                        (!expected.FollowMainModel &&
                         !SelectionMatchesManagedSlug(expected.ModelSlug, managed.ManagedModelSlug, snapshot, statistics)) ||
                        !EffortMatches(expected.ReasoningEffort, managed.ManagedReasoningEffort);
                    Options = ReconcileManagedDiskState(normalized, managed, snapshot, statistics);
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

    // Projects Statistics directly; the saved mode must still be External at this point.
    internal async Task<CodexSubagentOptions?> PrepareStatisticsModeSwitchAsync()
    {
        EnsureLoaded();
        if (PreferenceSavePending)
            throw new InvalidOperationException("请先重试保存子代理设置，再切换模式。");

        var current = Options;
        ValidatePreference(current);
        if (current.ModelSource == CodexSubagentModelSource.Native || current.EffectiveModelFollowsMain)
            return null;

        var snapshot = await LoadCatalogSnapshotAsync();
        var candidates = statisticsProjection is null ? [] : await statisticsProjection(snapshot);
        if (candidates.Count(candidate => MatchesStatisticsChoice(candidate, current)) == 1)
            return null;

        // The caller must explicitly accept this shared preference change.
        // Returning this proposal never saves it or modifies either catalog.
        return current with
        {
            FollowMainAgent = true,
            ModelFollowsMain = true,
            ReasoningFollowsMain = true,
            TargetExposedModelId = null,
            TargetProviderModelId = null,
            TargetPublicModelId = null,
            ReasoningEffort = null
        };
    }

    public async Task ApplyIntegrationAsync(
        string protectedKey, string catalogJson, int port, bool connect, CodexSubagentOptions? requested = null)
    {
        EnsureLoaded();
        if (requested is null && PreferenceSavePending)
            throw new InvalidOperationException("Save the pending subagent preferences before synchronizing the catalog.");
        var snapshot = await LoadCatalogSnapshotAsync();
        var requestedOptions = requested ?? Options;
        var statistics = requestedOptions.ModelSource == CodexSubagentModelSource.Native || requestedOptions.EffectiveModelFollowsMain
            ? null : await StatisticsCandidatesAsync(snapshot);
        var options = requestedOptions.ModelSource == CodexSubagentModelSource.Native
            ? requestedOptions
            : ResolvePreference(requestedOptions, snapshot, statistics);
        ValidatePreference(options);
        var selection = ToSelection(options, snapshot, statistics);
        ValidateCatalogEffort(selection, catalogJson, exact: statistics is not null);
        if (connect)
            integration.Apply(protectedKey, catalogJson, port, selection);
        else
            integration.Refresh(protectedKey, catalogJson, selection);
        await PersistAsync(Applied(options), configurationChanged: true);
    }

    /// <summary>
    /// A failed file commit still throws. Once the managed files have changed,
    /// a preference write or view refresh failure cannot undo the catalog.
    /// </summary>
    internal async Task<(CodexCatalogSyncOutcome Outcome, Exception? Warning)> ApplyIntegrationAndRefreshAsync(
        string protectedKey, string catalogJson, int port, bool connect, CodexSubagentOptions? requested,
        Func<Task> refresh)
    {
        Exception? warning = null;
        try
        {
            await ApplyIntegrationAsync(protectedKey, catalogJson, port, connect, requested);
        }
        catch (CodexSubagentPreferenceSaveException exception)
        {
            warning = exception;
        }

        try { await refresh(); }
        catch (Exception exception) { warning ??= exception; }
        return warning is null
            ? (CodexCatalogSyncOutcome.SynchronizedAwaitingRestart, null)
            : (CodexCatalogSyncOutcome.AppliedWithWarning, warning);
    }

    public async Task SaveAsync(CodexSubagentOptions requested)
    {
        EnsureLoaded();
        var snapshot = requested.ModelSource == CodexSubagentModelSource.Native
            ? null
            : await LoadCatalogSnapshotAsync();
        var statistics = snapshot is null || requested.EffectiveModelFollowsMain
            ? null : await StatisticsCandidatesAsync(snapshot);
        if (!integration.GetStatus().IsApplied && requested.ModelSource != CodexSubagentModelSource.Native)
            throw new InvalidOperationException("Connect Codex before selecting a Gateway subagent model; disconnected subagents can use only first-party models.");
        var connection = integration.GetStatus();
        var options = connection.IsApplied && requested.ModelSource != CodexSubagentModelSource.Native
            ? snapshot is null ? requested : ResolvePreference(requested, snapshot, statistics)
            : requested;
        ValidatePreference(options);
        if (connection.ConfigStatus == CodexUserConfigStatus.Invalid)
            throw new InvalidOperationException("Codex connection settings are invalid; no changes were applied.");
        if (connection.IsApplied)
        {
            if (!connection.SupportFilesPresent)
                throw new InvalidOperationException("Repair the Codex connection before applying subagent preferences.");
            var selection = ToSelection(options, snapshot, statistics);
            if (options.ModelSource == CodexSubagentModelSource.Gateway)
            {
                ValidateCatalogEffort(selection, File.ReadAllText(connection.CatalogPath), exact: statistics is not null);
                integration.ApplySubagent(new CodexSubagentTarget(
                    options.FollowMainAgent,
                    selection.ModelSlug,
                    selection.ReasoningEffort,
                    options.EffectiveModelFollowsMain,
                    options.EffectiveReasoningFollowsMain,
                    NativeModelSlug: options.NativeModelSlug,
                    NativeReasoningEffort: options.NativeReasoningEffort));
            }
            else
            {
                integration.ApplySubagentCore(new CodexSubagentTarget(
                    options.FollowMainAgent,
                    selection.ModelSlug,
                    selection.ReasoningEffort,
                    options.EffectiveModelFollowsMain,
                    options.EffectiveReasoningFollowsMain,
                    NativeModelSlug: options.NativeModelSlug,
                    NativeReasoningEffort: options.NativeReasoningEffort),
                    requireGatewayCatalog: false,
                    requireFirstPartyCatalog: true);
            }
            await PersistAsync(Applied(options), configurationChanged: true);
        }
        else
        {
            if (options.ModelSource != CodexSubagentModelSource.Native)
                throw new InvalidOperationException("Connect Codex before selecting a Gateway subagent model; disconnected subagents can use only first-party models.");
            integration.ApplyNativeSubagent(new CodexSubagentTarget(
                options.FollowMainAgent,
                options.TargetPublicModelId,
                options.EffectiveReasoningFollowsMain ? null : options.ReasoningEffort,
                options.EffectiveModelFollowsMain,
                options.EffectiveReasoningFollowsMain,
                NativeModelSlug: options.NativeModelSlug,
                NativeReasoningEffort: options.NativeReasoningEffort));
            await PersistAsync(options with
            {
                Revision = Options.Revision + 1,
                Enabled = true,
                LastAppliedAt = DateTimeOffset.UtcNow,
                LastVerifiedAt = null
            }, configurationChanged: true);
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
        => ResolvePreference(options, snapshot, null);

    internal static CodexSubagentOptions ResolvePreference(CodexSubagentOptions options, StoredGatewaySnapshot snapshot,
        IReadOnlyList<CodexSubagentModelCandidate>? statistics)
    {
        ValidatePreference(options);
        if (options.ModelSource == CodexSubagentModelSource.Native)
            return options;
        if (options.EffectiveModelFollowsMain)
        {
            var effectiveReasoning = options.EffectiveReasoningFollowsMain ? null : options.ReasoningEffort;
            return options with
            {
                TargetExposedModelId = null,
                TargetPublicModelId = null,
                ReasoningEffort = effectiveReasoning,
            };
        }

        var candidates = statistics ?? CodexSubagentModelCatalog.Build(snapshot);
        var matches = candidates.Where(candidate => statistics is not null
            ? MatchesStatisticsChoice(candidate, options)
            : CandidateMatchesPreference(candidate, options)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("The selected subagent model is missing, disabled or ambiguous; select another model.");
        var model = matches[0];
        return options with
        {
            TargetExposedModelId = model.ExposedModelId,
            TargetProviderModelId = model.ProviderModelId,
            TargetPublicModelId = model.PublicModelId,
        };
    }

    // An external public alias (even one named like a GPT model) is not an
    // account-bound selection. Never silently substitute it for a direct row.
    internal static bool MatchesStatisticsChoice(CodexSubagentModelCandidate candidate, CodexSubagentOptions options)
        => string.IsNullOrWhiteSpace(options.TargetExposedModelId) &&
           !string.IsNullOrWhiteSpace(options.TargetProviderModelId) &&
           string.Equals(candidate.ProviderModelId, options.TargetProviderModelId, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(candidate.CatalogSlug, options.TargetPublicModelId, StringComparison.Ordinal);

    private static bool CandidateMatchesPreference(
        CodexSubagentModelCandidate candidate,
        CodexSubagentOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.TargetExposedModelId) && !string.IsNullOrWhiteSpace(options.TargetProviderModelId))
        {
            return candidate.ExposedModelId is null &&
                string.Equals(candidate.ProviderModelId, options.TargetProviderModelId, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(options.TargetPublicModelId) ||
                 string.Equals(candidate.PublicModelId, options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(candidate.CatalogSlug, options.TargetPublicModelId, StringComparison.Ordinal));
        }

        // Older releases wrote the public ID into both fields. Only those records
        // may fall back to a public name; a deleted persistent ID must stay missing.
        var legacy = string.IsNullOrWhiteSpace(options.TargetExposedModelId) ||
            string.Equals(options.TargetExposedModelId, options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase);
        if (legacy)
        {
            return string.Equals(candidate.PublicModelId, options.TargetPublicModelId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.CatalogSlug, options.TargetPublicModelId, StringComparison.Ordinal) ||
                string.Equals(CodexModelIdAlias.ToSlug(candidate.PublicModelId), options.TargetPublicModelId, StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(options.TargetExposedModelId))
        {
            return string.Equals(candidate.ExposedModelId, options.TargetExposedModelId, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(options.TargetProviderModelId))
        {
            return candidate.ExposedModelId is null &&
                string.Equals(candidate.ProviderModelId, options.TargetProviderModelId, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(candidate.PublicModelId, options.TargetPublicModelId, StringComparison.Ordinal);
    }

    private static CodexSubagentSelection ToSelection(
        CodexSubagentOptions options,
        StoredGatewaySnapshot? snapshot,
        IReadOnlyList<CodexSubagentModelCandidate>? statistics)
    {
        if (options.EffectiveModelFollowsMain && options.EffectiveReasoningFollowsMain)
            return CodexSubagentSelection.FollowMain with { NativeModelSlug = options.NativeModelSlug, NativeReasoningEffort = options.NativeReasoningEffort };
        if (options.EffectiveModelFollowsMain)
            return new CodexSubagentSelection(CodexSubagentSelectionKind.Model,
                ReasoningEffort: options.ReasoningEffort,
                FollowMainModel: true,
                FollowMainReasoning: false,
                ModelSource: options.ModelSource,
                NativeModelSlug: options.NativeModelSlug,
                NativeReasoningEffort: options.NativeReasoningEffort);
        if (options.ModelSource == CodexSubagentModelSource.Native)
            return new CodexSubagentSelection(CodexSubagentSelectionKind.NativeModel,
                options.TargetPublicModelId,
                options.EffectiveReasoningFollowsMain ? null : options.ReasoningEffort,
                FollowMainModel: false,
                FollowMainReasoning: options.EffectiveReasoningFollowsMain,
                ModelSource: CodexSubagentModelSource.Native,
                NativeModelSlug: options.NativeModelSlug,
                NativeReasoningEffort: options.NativeReasoningEffort);
        var catalogSlug = statistics is not null
            ? options.TargetPublicModelId!
            : snapshot is null
                ? CodexModelIdAlias.ToCatalogSlug(options.TargetPublicModelId!, options.TargetExposedModelId)
                : ResolveCatalogSlug(options, snapshot);
        return new CodexSubagentSelection(CodexSubagentSelectionKind.Model,
            catalogSlug,
            options.EffectiveReasoningFollowsMain ? null : options.ReasoningEffort,
            FollowMainModel: false,
            FollowMainReasoning: options.EffectiveReasoningFollowsMain,
            ModelSource: options.ModelSource,
                NativeModelSlug: options.NativeModelSlug,
                NativeReasoningEffort: options.NativeReasoningEffort);
    }

    private static string ResolveCatalogSlug(CodexSubagentOptions options, StoredGatewaySnapshot snapshot)
    {
        var matches = CodexSubagentModelCatalog.Build(snapshot)
            .Where(candidate => CandidateMatchesPreference(candidate, options))
            .Take(2)
            .ToArray();
        return matches.Length == 1
            ? matches[0].CatalogSlug
            : CodexModelIdAlias.ToCatalogSlug(options.TargetPublicModelId!, options.TargetExposedModelId);
    }

    private static void ValidateCatalogEffort(CodexSubagentSelection selection, string catalogJson, bool exact)
    {
        if (selection.Kind is not (CodexSubagentSelectionKind.Model or CodexSubagentSelectionKind.NativeModel) ||
            (!exact && selection.ReasoningEffort is null)) return;
        using var catalog = JsonDocument.Parse(catalogJson);
        if (!catalog.RootElement.TryGetProperty("models", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The selected subagent model is absent from the Codex catalog.");
        var slug = exact || selection.Kind == CodexSubagentSelectionKind.NativeModel
            ? selection.ModelSlug
            : ResolveCatalogSelectionSlug(selection.ModelSlug!, catalogJson);
        var matches = rows.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("slug", out var slugNode) &&
                slugNode.ValueKind == JsonValueKind.String &&
                string.Equals(slugNode.GetString(), slug, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("The selected subagent model is absent from the Codex catalog.");
        if (selection.ReasoningEffort is null) return;
        var model = matches[0];
        if (model.TryGetProperty("supported_reasoning_levels", out var levels) &&
            (levels.ValueKind != JsonValueKind.Array || !levels.EnumerateArray().Any(level =>
                level.ValueKind == JsonValueKind.Object && level.TryGetProperty("effort", out var effort) &&
                effort.ValueKind == JsonValueKind.String && effort.GetString() == selection.ReasoningEffort)))
            throw new InvalidOperationException($"The selected subagent reasoning effort is no longer supported; select another effort. (slug={slug}, kind={selection.Kind}, effort={selection.ReasoningEffort}, model={model.GetRawText()})");
    }

    private static string? ResolveCatalogSelectionSlug(string selectedModel, string catalogJson)
    {
        var slug = CodexModelIdAlias.ResolveCatalogSlug(selectedModel, catalogJson);
        if (slug is not null) return slug;
        if (!CodexModelIdAlias.IsStableSlug(selectedModel) ||
            !CodexModelIdAlias.TryExtractStableId(selectedModel, out var stableId))
            return null;
        var expectedSlug = CodexModelIdAlias.ToStableSlug(stableId);
        using var document = JsonDocument.Parse(catalogJson);
        if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            return null;
        var matches = models.EnumerateArray()
            .Where(model => model.ValueKind == JsonValueKind.Object &&
                model.TryGetProperty("slug", out var slugNode) && slugNode.ValueKind == JsonValueKind.String &&
                string.Equals(slugNode.GetString(), expectedSlug, StringComparison.Ordinal))
            .Select(model => model.GetProperty("slug").GetString())
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private static CodexSubagentOptions ReconcileManagedDiskState(
        CodexSubagentOptions options,
        CodexSubagentConfigInspection managed,
        StoredGatewaySnapshot snapshot,
        IReadOnlyList<CodexSubagentModelCandidate>? statistics)
    {
        // config.toml is authoritative. This matters when the file write
        // succeeded but the metadata write failed, including after restart.
        if (managed.IsFollowingMain)
        {
            return options with
            {
                FollowMainAgent = true,
                ModelFollowsMain = true,
                ReasoningFollowsMain = true,
                TargetExposedModelId = null,
                TargetProviderModelId = null,
                TargetPublicModelId = null,
                ReasoningEffort = null,
                ModelSource = CodexSubagentModelSource.Native,
            };
        }

        if (managed.ModelFollowsMain)
        {
            return options with
            {
                FollowMainAgent = false,
                ModelFollowsMain = true,
                ReasoningFollowsMain = managed.ReasoningFollowsMain,
                TargetExposedModelId = null,
                TargetProviderModelId = null,
                TargetPublicModelId = null,
                ReasoningEffort = managed.ManagedReasoningEffort,
                ModelSource = CodexSubagentModelSource.Native,
            };
        }

        var managedSlug = managed.ManagedModelSlug;
        var candidates = statistics ?? CodexSubagentModelCatalog.Build(snapshot);
        var matches = string.IsNullOrWhiteSpace(managedSlug)
            ? []
            : candidates.Where(c =>
                string.Equals(c.CatalogSlug, managedSlug, StringComparison.Ordinal) ||
                (statistics is null && (string.Equals(c.PublicModelId, managedSlug, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(c.ExposedModelId) && string.Equals(CodexModelIdAlias.ToStableSlug(c.ExposedModelId), managedSlug, StringComparison.Ordinal)) ||
                string.Equals(CodexModelIdAlias.ToSlug(c.PublicModelId), managedSlug, StringComparison.Ordinal))))
                .Take(2).ToArray();
        if (matches.Length == 1)
        {
            var candidate = matches[0];
            return options with
            {
                FollowMainAgent = false,
                ModelFollowsMain = false,
                ReasoningFollowsMain = managed.ReasoningFollowsMain,
                TargetExposedModelId = candidate.ExposedModelId,
                TargetProviderModelId = candidate.ProviderModelId,
                TargetPublicModelId = candidate.PublicModelId,
                ReasoningEffort = managed.ManagedReasoningEffort,
                ModelSource = CodexSubagentModelSource.Gateway,
            };
        }

        return options with
        {
            FollowMainAgent = false,
            ModelFollowsMain = false,
            ReasoningFollowsMain = managed.ReasoningFollowsMain,
            TargetExposedModelId = null,
            TargetProviderModelId = null,
            TargetPublicModelId = managedSlug,
            ReasoningEffort = managed.ManagedReasoningEffort,
            ModelSource = CodexSubagentModelSource.Native,
        };
    }

    private static bool SelectionMatchesManagedSlug(
        string? selectionSlug,
        string? managedSlug,
        StoredGatewaySnapshot snapshot,
        IReadOnlyList<CodexSubagentModelCandidate>? statistics)
    {
        if (string.IsNullOrWhiteSpace(selectionSlug) || string.IsNullOrWhiteSpace(managedSlug))
            return false;
        if (string.Equals(selectionSlug, managedSlug, StringComparison.Ordinal))
            return true;
        if (statistics is not null) return false;
        if (!CodexModelIdAlias.IsStableSlug(selectionSlug) ||
            !CodexModelIdAlias.TryExtractStableId(selectionSlug, out var stableId))
        {
            var candidates = CodexSubagentModelCatalog.Build(snapshot);
            return candidates.Any(candidate =>
                (string.Equals(candidate.CatalogSlug, selectionSlug, StringComparison.Ordinal) ||
                 string.Equals(candidate.PublicModelId, selectionSlug, StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(candidate.CatalogSlug, managedSlug, StringComparison.Ordinal));
        }
        return snapshot.ExposedModels.Any(model => model.Enabled &&
            string.Equals(model.Id, stableId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(CodexModelIdAlias.ToCatalogSlug(model.PublicModelId, model.Id),
                managedSlug, StringComparison.Ordinal));
    }

    private static bool EffortMatches(string? expected, string? managed) =>
        expected is null or "auto"
            ? managed is null
            : string.Equals(expected, managed, StringComparison.Ordinal);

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
        if (!options.EffectiveModelFollowsMain && string.IsNullOrWhiteSpace(options.TargetPublicModelId) &&
            string.IsNullOrWhiteSpace(options.TargetExposedModelId))
            throw new InvalidOperationException("A saved subagent model is required.");
        // A custom model may omit effort so Codex uses that model's default.
        // Only an inherited model with custom reasoning needs an explicit
        // value; otherwise the omission would mean "inherit both".
        if (options.EffectiveModelFollowsMain && !options.EffectiveReasoningFollowsMain &&
            options.ReasoningEffort is null)
            throw new InvalidOperationException("A custom subagent reasoning effort is required.");
        if (options.ModelSource == CodexSubagentModelSource.Native &&
            !options.EffectiveModelFollowsMain && string.IsNullOrWhiteSpace(options.TargetPublicModelId))
            throw new InvalidOperationException("A first-party subagent model is required.");
        if (options.ReasoningEffort is not null &&
            options.ReasoningEffort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra"))
            throw new InvalidOperationException("The saved subagent reasoning effort is invalid.");
    }

    private static void ValidateStoredShape(CodexSubagentOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.TargetPublicModelId) &&
            string.IsNullOrWhiteSpace(options.TargetExposedModelId) &&
            string.IsNullOrWhiteSpace(options.TargetProviderModelId) &&
            !options.EffectiveModelFollowsMain)
            throw new InvalidOperationException("A saved subagent model is required.");
        if (options.ReasoningEffort is not null &&
            options.ReasoningEffort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra"))
            throw new InvalidOperationException("The saved subagent reasoning effort is invalid.");
    }
}

/// <summary>The Codex file write succeeded, but preference metadata could not be saved.</summary>
public sealed class CodexSubagentPreferenceSaveException(string message, Exception? innerException)
    : Exception(message, innerException);

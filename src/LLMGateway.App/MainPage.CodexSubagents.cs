using System.Diagnostics;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private readonly DispatcherTimer _subagentAutoSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool _loadingSubagentSettings;
    private bool _subagentAutoSavePending;
    private bool _subagentAutoSaveFailed;
    private bool _subagentAutoSaveRunning;
    private int _subagentAutoSaveRevision;
    private CodexSubagentOptions? _subagentDraft;
    private CodexSubagentConfigurationCoordinator? _subagentConfiguration;
    private IReadOnlyList<CodexSubagentModelCandidate>? _statisticsSubagentCandidates;
    private IReadOnlyList<CodexNativeModel> _nativeSubagentModels = [];
    private bool _nativeSubagentCatalogLoaded;
    private string _subagentMode = "follow-all";
    private CodexSubagentConfigurationCoordinator SubagentConfiguration =>
        _subagentConfiguration ??= new(_codexIntegrationManager, _repository, GetStatisticsSubagentModelsAsync);
    private CodexModelCatalogSyncService SubagentModelCatalogSync =>
        new(_dataDirectories, SharedHttpClient);
    private bool IsFollowModelMode => _subagentMode == "follow-all" || _subagentMode == "follow-model";
    private bool IsFollowReasoningMode => _subagentMode == "follow-all";

    private sealed record SubagentModelItem(
        string DisplayName,
        string? ModelId,
        string? Slug,
        IReadOnlyList<ReasoningEffort> ReasoningEfforts,
        CodexSubagentModelSource Source = CodexSubagentModelSource.Gateway,
        string? ExposedId = null,
        string? ProviderModelId = null,
        bool IsAvailable = true,
        bool FollowModel = false,
        bool FollowReasoning = true);

    private async Task InitializeCodexSubagentSettingsAsync()
    {
        _subagentAutoSaveTimer.Stop();
        _subagentAutoSavePending = false;
        _subagentAutoSaveFailed = false;
        _subagentAutoSaveRunning = false;
        _nativeSubagentCatalogLoaded = false;
        _loadingSubagentSettings = true;
        try
        {
            await SubagentConfiguration.LoadAsync();
            await EnsureNativeSubagentCatalogAsync();
            _statisticsSubagentCandidates = await ReadStatisticsSubagentCandidatesAsync(_snapshot);
            PopulateSubagentModelComboBox();
            await RefreshCodexSubagentStatusAsync();
        }
        finally
        {
            _loadingSubagentSettings = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }

    private async Task EnsureNativeSubagentCatalogAsync()
    {
        if (_nativeSubagentCatalogLoaded) return;
        _nativeSubagentCatalogLoaded = true;
        try
        {
            var catalog = await SubagentModelCatalogSync.ReadFirstPartyCatalogAsync();
            _nativeSubagentModels = catalog.Models;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or FileNotFoundException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            _nativeSubagentModels = [];
        }
        catch
        {
            _nativeSubagentModels = [];
        }
    }

    private async Task<IReadOnlyList<CodexSubagentModelCandidate>?> ReadStatisticsSubagentCandidatesAsync(
        StoredGatewaySnapshot? snapshot)
    {
        if (snapshot is null) return [];
        try { return await SubagentConfiguration.StatisticsCandidatesAsync(snapshot); }
        catch (Exception exception)
        {
            Debug.WriteLine("Codex subagent catalog unavailable: " + exception.GetType().Name);
            return []; // Never substitute the external catalog on an eligibility read failure.
        }
    }

    private void PopulateSubagentModelComboBox()
    {
        var preference = _subagentDraft ?? SubagentConfiguration.Options;
        if (_snapshot is not null && preference.ModelSource != CodexSubagentModelSource.Native)
        {
            try { preference = CodexSubagentConfigurationCoordinator.ResolvePreference(preference, _snapshot, _statisticsSubagentCandidates); }
            catch (InvalidOperationException) { /* Display the missing choice rather than substituting a model. */ }
        }
        SetSubagentMode(GetSubagentMode(preference));
        PopulateNativeSubagentModelChoices(preference.NativeModelSlug);
        UpdateNativeSubagentReasoningEffortOptions(preference.NativeReasoningEffort);
        PopulateGatewaySubagentModelChoices(preference);
    }

    private static string GetSubagentMode(CodexSubagentOptions preference) =>
        preference.EffectiveModelFollowsMain && preference.EffectiveReasoningFollowsMain
            ? "follow-all"
            : preference.EffectiveModelFollowsMain
                ? "follow-model"
                : "custom";

    private void SetSubagentMode(string mode)
    {
        _subagentMode = mode;
        var wasLoading = _loadingSubagentSettings;
        _loadingSubagentSettings = true;
        try
        {
            CodexSubagentModeComboBox.SelectedItem = CodexSubagentModeComboBox.Items.Cast<ComboBoxItem>()
                .SingleOrDefault(item => string.Equals(item.Tag as string, _subagentMode, StringComparison.Ordinal));
        }
        finally { _loadingSubagentSettings = wasLoading; }
    }

    private void PopulateNativeSubagentModelChoices(string? selectedSlug)
    {
        CodexNativeSubagentModelComboBox.Items.Clear();
        var followMainItem = new ComboBoxItem
        {
            Content = "跟随主代理模型",
            Tag = new SubagentModelItem("跟随主代理模型", null, null, [],
                Source: CodexSubagentModelSource.Native, FollowModel: true)
        };
        CodexNativeSubagentModelComboBox.Items.Add(followMainItem);
        ComboBoxItem? selectedItem = string.IsNullOrWhiteSpace(selectedSlug) ? followMainItem : null;

        foreach (var native in _nativeSubagentModels)
        {
            var item = CreateNativeSubagentItem(native, selectedSlug);
            CodexNativeSubagentModelComboBox.Items.Add(item);
            if (string.Equals(native.Slug, selectedSlug, StringComparison.OrdinalIgnoreCase))
            {
                selectedItem = item;
            }
        }

        if (selectedItem is null && !string.IsNullOrWhiteSpace(selectedSlug))
        {
            selectedItem = new ComboBoxItem
            {
                Content = $"不可用：{selectedSlug}",
                Tag = new SubagentModelItem("不可用", selectedSlug, selectedSlug, [],
                    Source: CodexSubagentModelSource.Native, IsAvailable: false)
            };
            CodexNativeSubagentModelComboBox.Items.Add(selectedItem);
        }

        CodexNativeSubagentModelComboBox.SelectedItem = selectedItem ?? followMainItem;
    }

    private static int GetReasoningEffortTierOrder(string effort) => effort.ToLowerInvariant() switch
    {
        "none" => 0,
        "minimal" => 1,
        "low" => 2,
        "medium" => 3,
        "high" => 4,
        "xhigh" => 5,
        "max" => 6,
        "ultra" => 7,
        _ => 99
    };
    private void UpdateNativeSubagentReasoningEffortOptions(string? preferredEffort = null)
    {
        CodexNativeSubagentReasoningEffortComboBox.Items.Clear();
        var selectedModelItem = (CodexNativeSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag as SubagentModelItem;
        var followMain = new ComboBoxItem { Content = "跟随主代理", Tag = "follow-main" };
        var automatic = new ComboBoxItem { Content = "模型默认", Tag = "auto" };
        CodexNativeSubagentReasoningEffortComboBox.Items.Add(followMain);
        CodexNativeSubagentReasoningEffortComboBox.Items.Add(automatic);

        preferredEffort ??= _subagentDraft?.NativeReasoningEffort ?? SubagentConfiguration.Options.NativeReasoningEffort;

        ComboBoxItem selected = selectedModelItem?.FollowModel == true ? followMain : automatic;

        var efforts = selectedModelItem?.ReasoningEfforts is { Count: > 0 } supported
            ? supported.Select(effort => effort.ToString().ToLowerInvariant()).ToArray()
            : new[] { "low", "medium", "high", "xhigh", "max" };

        foreach (var effort in efforts.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(GetReasoningEffortTierOrder))
        {
            var item = new ComboBoxItem { Content = effort, Tag = effort };
            CodexNativeSubagentReasoningEffortComboBox.Items.Add(item);
            if (string.Equals(preferredEffort, effort, StringComparison.OrdinalIgnoreCase))
                selected = item;
        }

        if (string.Equals(preferredEffort, "follow-main", StringComparison.OrdinalIgnoreCase))
            selected = followMain;
        else if (string.Equals(preferredEffort, "auto", StringComparison.OrdinalIgnoreCase))
            selected = automatic;
        else if (preferredEffort is not null && !ReferenceEquals(selected, automatic) && !ReferenceEquals(selected, followMain) &&
                 !efforts.Any(e => string.Equals(e, preferredEffort, StringComparison.OrdinalIgnoreCase)))
        {
            selected = new ComboBoxItem { Content = $"不可用：{preferredEffort}", Tag = preferredEffort, IsEnabled = false };
            CodexNativeSubagentReasoningEffortComboBox.Items.Add(selected);
        }

        CodexNativeSubagentReasoningEffortComboBox.SelectedItem = selected;
    }


    private void PopulateGatewaySubagentModelChoices(CodexSubagentOptions preference)
    {
        if (IsFollowModelMode)
        {
            CodexSubagentModelComboBox.Items.Clear();
            var item = new ComboBoxItem
            {
                Content = "跟随主代理模型",
                Tag = new SubagentModelItem("跟随主代理模型", null, null, [],
                    IsAvailable: true, FollowModel: true, FollowReasoning: IsFollowReasoningMode,
                    Source: CodexSubagentModelSource.Gateway)
            };
            CodexSubagentModelComboBox.Items.Add(item);
            CodexSubagentModelComboBox.SelectedItem = item;
            UpdateSubagentReasoningEffortOptions(preference.ReasoningEffort);
            return;
        }

        CodexSubagentModelComboBox.Items.Clear();
        ComboBoxItem? selectedItem = null;

        if (_snapshot is not null)
        {
            foreach (var candidate in _statisticsSubagentCandidates ?? CodexSubagentModelCatalog.Build(_snapshot))
            {
                var label = candidate.EffectiveDisplayLabel;
                var item = new ComboBoxItem
                {
                    Content = label,
                    Tag = new SubagentModelItem(candidate.DisplayName, candidate.PublicModelId,
                        candidate.CatalogSlug, candidate.ReasoningEfforts,
                        Source: CodexSubagentModelSource.Gateway,
                        ExposedId: candidate.ExposedModelId,
                        ProviderModelId: candidate.ProviderModelId,
                        FollowModel: preference.EffectiveModelFollowsMain,
                        FollowReasoning: preference.EffectiveReasoningFollowsMain)
                };
                CodexSubagentModelComboBox.Items.Add(item);
                if (!preference.EffectiveModelFollowsMain && (_statisticsSubagentCandidates is not null
                    ? CodexSubagentConfigurationCoordinator.MatchesStatisticsChoice(candidate, preference)
                    : CandidateMatchesPreference(candidate, preference)))
                    selectedItem = item;
            }
        }

        if (selectedItem is null)
        {
            var preferred = IsFollowModelMode ? null : preference.TargetPublicModelId;
            selectedItem = new ComboBoxItem
            {
                Content = preferred is null ? "跟随主代理模型" : $"不可用：{preferred}",
                IsEnabled = _statisticsSubagentCandidates is null,
                Tag = new SubagentModelItem("不可用", preferred, null, [],
                    Source: CodexSubagentModelSource.Gateway, ExposedId: preference.TargetExposedModelId,
                    ProviderModelId: preference.TargetProviderModelId, IsAvailable: false,
                    FollowModel: preference.EffectiveModelFollowsMain,
                    FollowReasoning: preference.EffectiveReasoningFollowsMain)
            };
            CodexSubagentModelComboBox.Items.Add(selectedItem);
        }
        CodexSubagentModelComboBox.SelectedItem = selectedItem;
        UpdateSubagentReasoningEffortOptions(preference.ReasoningEffort);
    }

    private static bool CandidateMatchesPreference(
        CodexSubagentModelCandidate candidate,
        CodexSubagentOptions preference)
    {
        if (string.IsNullOrWhiteSpace(preference.TargetExposedModelId) && !string.IsNullOrWhiteSpace(preference.TargetProviderModelId))
        {
            return candidate.ExposedModelId is null &&
                string.Equals(candidate.ProviderModelId, preference.TargetProviderModelId, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(preference.TargetPublicModelId) ||
                 string.Equals(candidate.PublicModelId, preference.TargetPublicModelId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(candidate.CatalogSlug, preference.TargetPublicModelId, StringComparison.Ordinal));
        }

        // An exposed row has a stable identity. Provider IDs are shared when
        // several public rows map to the same upstream model, so they must not
        // select a different row after the saved exposed row disappears.
        if (!string.IsNullOrWhiteSpace(preference.TargetExposedModelId))
            return string.Equals(candidate.ExposedModelId, preference.TargetExposedModelId, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(preference.TargetProviderModelId))
            return candidate.ExposedModelId is null &&
                string.Equals(candidate.ProviderModelId, preference.TargetProviderModelId, StringComparison.OrdinalIgnoreCase);
        return string.Equals(candidate.PublicModelId, preference.TargetPublicModelId, StringComparison.Ordinal);
    }

    private static ComboBoxItem CreateNativeSubagentItem(
        CodexNativeModel native,
        string? selectedSlug)
    {
        var efforts = native.ReasoningEfforts
            .Select(static effort => Enum.TryParse<ReasoningEffort>(effort, ignoreCase: true, out var parsed)
                ? parsed
                : (ReasoningEffort?)null)
            .Where(static effort => effort is not null)
            .Select(static effort => effort!.Value)
            .ToArray();
        return new ComboBoxItem
        {
            Content = $"OpenAI/{native.DisplayName}",
            Tag = new SubagentModelItem(native.DisplayName, native.Slug, native.Slug, efforts,
                Source: CodexSubagentModelSource.Native)
        };
    }

    private void UpdateSubagentReasoningEffortOptions(string? preferredEffort = null)
    {
        CodexSubagentReasoningEffortComboBox.Items.Clear();
        var model = (CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag as SubagentModelItem;
        if (IsFollowReasoningMode)
        {
            CodexSubagentReasoningEffortComboBox.Items.Add(new ComboBoxItem { Content = "跟随主代理", Tag = "auto" });
            CodexSubagentReasoningEffortComboBox.SelectedIndex = 0;
            UpdateCodexSubagentAvailability();
            return;
        }
        var automatic = new ComboBoxItem { Content = IsFollowReasoningMode ? "跟随主代理" : "模型默认", Tag = "auto" };
        CodexSubagentReasoningEffortComboBox.Items.Add(automatic);
        ComboBoxItem selected = automatic;
        if (!IsFollowReasoningMode)
        {
            var efforts = model?.ReasoningEfforts is { Count: > 0 } supported
                ? supported.Select(effort => effort.ToString().ToLowerInvariant()).ToArray()
                : new[] { "low", "medium", "high", "xhigh", "max" };
            foreach (var effort in efforts.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(GetReasoningEffortTierOrder))
            {
                var item = new ComboBoxItem { Content = effort, Tag = effort };
                CodexSubagentReasoningEffortComboBox.Items.Add(item);
                if (string.Equals(preferredEffort, effort, StringComparison.OrdinalIgnoreCase)) selected = item;
            }
            if (preferredEffort is not null && ReferenceEquals(selected, automatic))
            {
                selected = new ComboBoxItem { Content = $"不可用：{preferredEffort}", Tag = preferredEffort, IsEnabled = false };
                CodexSubagentReasoningEffortComboBox.Items.Add(selected);
            }
            if (ReferenceEquals(selected, automatic) && IsFollowReasoningMode is false && IsFollowModelMode is false)
            {
                // A custom model and custom reasoning mode must be explicit.
                selected = CodexSubagentReasoningEffortComboBox.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(static item => !Equals(item.Tag, "auto") && item.IsEnabled) ?? selected;
            }
        }
        CodexSubagentReasoningEffortComboBox.SelectedItem = selected;
        UpdateCodexSubagentAvailability();
    }

    private CodexSubagentOptions ReadCodexSubagentSelection(bool forGatewayConnection = false)
    {
        var nativeItem = (CodexNativeSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag as SubagentModelItem;
        var nativeSlug = nativeItem?.ModelId;
        var nativeEffortItem = CodexNativeSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem;
        var nativeEffortTag = nativeEffortItem?.Tag as string;
        var nativeEffort = nativeEffortTag is "follow-main" or "auto" or null ? null : nativeEffortTag;
        var resolvedNativeEffort = nativeEffortTag ?? (nativeEffortTag == "follow-main" ? "follow-main" : "auto");

        var effort = CodexSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem;
        var selectedEffort = IsFollowReasoningMode || Equals(effort?.Tag, "auto") ? null : effort?.Tag as string;

        var connection = _codexIntegrationManager.GetStatus();
        var isConnectedOrConnecting = connection.IsApplied || forGatewayConnection;

        if (!isConnectedOrConnecting)
        {
            var offlineFollowsModel = IsFollowModelMode || nativeItem?.FollowModel == true;
            var offlineFollowsReasoning = IsFollowReasoningMode || nativeEffortTag == "follow-main";
            var offlineEffort = nativeEffort ?? selectedEffort;
            return SubagentConfiguration.Options with
            {
                FollowMainAgent = offlineFollowsModel && offlineFollowsReasoning,
                ModelFollowsMain = offlineFollowsModel,
                ReasoningFollowsMain = offlineFollowsReasoning,
                TargetExposedModelId = null,
                TargetProviderModelId = null,
                TargetPublicModelId = offlineFollowsModel ? null : nativeSlug,
                ReasoningEffort = offlineFollowsReasoning ? null : offlineEffort,
                ModelSource = CodexSubagentModelSource.Native,
                NativeModelSlug = nativeSlug,
                NativeReasoningEffort = resolvedNativeEffort
            };
        }

        // When connected or connecting to Gateway:
        // Follow-main deliberately disables the effort control, including its items.
        if (!IsFollowReasoningMode && effort is not { IsEnabled: true })
            throw new InvalidOperationException("所选思考强度不可用，请重新选择。");
        if (IsFollowModelMode && !IsFollowReasoningMode && selectedEffort is null)
            throw new InvalidOperationException("请为子代理选择一个思考强度。");

        if (IsFollowModelMode)
        {
            return SubagentConfiguration.Options with
            {
                FollowMainAgent = IsFollowModelMode && IsFollowReasoningMode,
                ModelFollowsMain = true,
                ReasoningFollowsMain = IsFollowReasoningMode,
                TargetExposedModelId = null,
                TargetProviderModelId = null,
                TargetPublicModelId = null,
                ReasoningEffort = selectedEffort,
                ModelSource = CodexSubagentModelSource.Gateway,
                NativeModelSlug = nativeSlug,
                NativeReasoningEffort = resolvedNativeEffort
            };
        }

        if (SubagentConfiguration.Options.ModelSource == CodexSubagentModelSource.Native &&
            (CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag is not SubagentModelItem { Source: CodexSubagentModelSource.Gateway, IsAvailable: true })
        {
            if (string.IsNullOrWhiteSpace(nativeSlug))
                throw new InvalidOperationException("请为子代理选择一个模型。");

            return SubagentConfiguration.Options with
            {
                FollowMainAgent = false,
                ModelFollowsMain = false,
                ReasoningFollowsMain = IsFollowReasoningMode,
                TargetExposedModelId = null,
                TargetProviderModelId = null,
                TargetPublicModelId = nativeSlug,
                ReasoningEffort = selectedEffort,
                ModelSource = CodexSubagentModelSource.Native,
                NativeModelSlug = nativeSlug,
                NativeReasoningEffort = resolvedNativeEffort
            };
        }

        if ((CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag is not SubagentModelItem { IsAvailable: true } model)
            throw new InvalidOperationException("所选子代理模型或思考强度不可用，请重新选择。");
        if (string.IsNullOrWhiteSpace(model.ModelId))
            throw new InvalidOperationException("请为子代理选择一个模型。");

        return SubagentConfiguration.Options with
        {
            FollowMainAgent = false,
            ModelFollowsMain = false,
            ReasoningFollowsMain = IsFollowReasoningMode,
            TargetExposedModelId = model.ExposedId,
            TargetProviderModelId = model.ProviderModelId,
            TargetPublicModelId = model.ModelId,
            ReasoningEffort = selectedEffort,
            ModelSource = model.Source,
            NativeModelSlug = nativeSlug,
            NativeReasoningEffort = resolvedNativeEffort
        };
    }

    private async Task RefreshCodexSubagentModelListIfLoadedAsync()
    {
        if (!_codexConnectionControlsInitialized || !_codexSubagentSettingsInitialized ||
            CodexConnectionView is not { } view || _loadingSubagentSettings || !SubagentConfiguration.IsLoaded) return;
        var snapshot = _snapshot;
        var statistics = await ReadStatisticsSubagentCandidatesAsync(snapshot);
        if (_loadingSubagentSettings || !ReferenceEquals(snapshot, _snapshot) || !ReferenceEquals(view, CodexConnectionView)) return;
        _statisticsSubagentCandidates = statistics;
        var nativeItem = (CodexNativeSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag as SubagentModelItem;
        var nativeSlug = nativeItem?.ModelId;
        var nativeEffortItem = CodexNativeSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem;
        var nativeEffortTag = nativeEffortItem?.Tag as string;
        var resolvedNativeEffort = nativeEffortTag ?? (nativeEffortTag == "follow-main" ? "follow-main" : "auto");
        if (CodexSubagentModelComboBox.SelectedItem is ComboBoxItem { Tag: SubagentModelItem model })
        {
            var effort = (CodexSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            var connection = _codexIntegrationManager.GetStatus();
            _subagentDraft = SubagentConfiguration.Options with
            {
                FollowMainAgent = IsFollowModelMode && IsFollowReasoningMode,
                ModelFollowsMain = IsFollowModelMode,
                ReasoningFollowsMain = IsFollowReasoningMode,
                TargetExposedModelId = IsFollowModelMode ? null : model.ExposedId,
                TargetProviderModelId = IsFollowModelMode ? null : model.ProviderModelId,
                TargetPublicModelId = IsFollowModelMode ? null : model.ModelId,
                ReasoningEffort = IsFollowReasoningMode || effort == "auto" ? null : effort,
                ModelSource = connection.IsApplied ? CodexSubagentModelSource.Gateway : CodexSubagentModelSource.Native,
                NativeModelSlug = nativeSlug,
                NativeReasoningEffort = resolvedNativeEffort
            };
        }
        _loadingSubagentSettings = true;
        try { PopulateSubagentModelComboBox(); }
        finally { _loadingSubagentSettings = false; }
        UpdateCodexSubagentAvailability();
    }

    private Task RefreshCodexSubagentStatusAsync()
    {
        var connection = _codexIntegrationManager.GetStatus();
        var status = _codexIntegrationManager.GetSubagentStatus(Directory.GetCurrentDirectory());
        CodexSubagentStatusText.Text = !SubagentConfiguration.IsLoaded
            ? "无法读取子代理设置，请检查配置后重试（仍可执行「恢复」）。"
            : status.ConfigStatus == CodexSubagentConfigStatus.Invalid
                ? "config.toml 中的子代理配置有冲突，请先处理冲突。"
                : SubagentConfiguration.PreferenceSavePending
                    ? "已写入 Codex 配置，但网关偏好未保存，请点击「重试保存」。"
                    : !connection.IsApplied
                        ? status.IsApplied
                            ? "未连接 Codex；保留旧版子代理配置，连接时将沿用原备份记录。"
                            : "未连接 Codex；已保存的设置会在连接时自动应用。"
                        : !status.IsApplied
                            ? "已连接 Codex；子代理设置将在下次同步或保存后写入。"
                            : status.HasAnyOverride
                                ? $"已写入，但被更高优先级覆盖：{status.WorkspaceOverrideDescription ?? "外部或自定义代理设置"}。"
                                : "已写入子代理配置，重启 Codex 后生效。";
        UpdateCodexSubagentAvailability();
        return Task.CompletedTask;
    }

    private void UpdateCodexSubagentAvailability()
    {
        var connection = _codexIntegrationManager.GetStatus();
        var subagent = _codexIntegrationManager.GetSubagentStatus();
        var editable = !CodexSyncState.IsBlocked() && !_loadingSubagentSettings &&
            SubagentConfiguration.IsLoaded;
        CodexNativeSubagentModelComboBox.IsEnabled = editable;
        CodexNativeSubagentReasoningEffortComboBox.IsEnabled = editable;
        CodexSubagentModeComboBox.IsEnabled = editable;
        CodexSubagentModelComboBox.IsEnabled = editable && !IsFollowModelMode;
        CodexSubagentReasoningEffortComboBox.IsEnabled = editable && !IsFollowReasoningMode;
        CodexSubagentApplyButton.IsEnabled = editable && connection.ConfigStatus != CodexUserConfigStatus.Invalid &&
            subagent.ConfigStatus != CodexSubagentConfigStatus.Invalid &&
            (!connection.IsApplied || connection.SupportFilesPresent);
        CodexSubagentApplyButton.Visibility = _subagentAutoSaveFailed
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private void CodexNativeSubagentModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubagentSettings) return;
        _loadingSubagentSettings = true;
        try { UpdateNativeSubagentReasoningEffortOptions(); }
        finally { _loadingSubagentSettings = false; }
        UpdateCodexSubagentAvailability();
        ScheduleCodexSubagentAutoSave();
    }

    private void CodexNativeSubagentReasoningEffortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubagentSettings) return;
        var selectedTag = (CodexNativeSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (selectedTag is not ("follow-main" or null) && IsFollowReasoningMode)
        {
            SetSubagentMode(IsFollowModelMode ? "follow-model" : "custom");
        }
        else if (selectedTag == "follow-main" && !IsFollowReasoningMode && IsFollowModelMode)
        {
            SetSubagentMode("follow-all");
        }
        UpdateCodexSubagentAvailability();
        ScheduleCodexSubagentAutoSave();
    }

    private void CodexSubagentModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubagentSettings) return;
        var selectedItem = CodexSubagentModelComboBox.SelectedItem as ComboBoxItem;
        if (selectedItem?.Tag is SubagentModelItem { IsAvailable: true })
        {
            var unavailableItem = CodexSubagentModelComboBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is SubagentModelItem { IsAvailable: false });
            if (unavailableItem is not null)
            {
                CodexSubagentModelComboBox.Items.Remove(unavailableItem);
            }
        }
        _loadingSubagentSettings = true;
        try { UpdateSubagentReasoningEffortOptions(); }
        finally { _loadingSubagentSettings = false; }
        UpdateCodexSubagentAvailability();
        ScheduleCodexSubagentAutoSave();
    }

    private void CodexSubagentReasoningEffortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubagentSettings) return;
        UpdateCodexSubagentAvailability();
        ScheduleCodexSubagentAutoSave();
    }

    private void CodexSubagentModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubagentSettings || CodexSubagentModeComboBox.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        var previousMode = _subagentMode;
        _subagentMode = mode;
        _loadingSubagentSettings = true;
        try
        {
            if (IsFollowModelMode)
            {
                CodexSubagentModelComboBox.Items.Clear();
                var item = new ComboBoxItem
                {
                    Content = "跟随主代理模型",
                    Tag = new SubagentModelItem("跟随主代理模型", null, null, [],
                        IsAvailable: true, FollowModel: true, FollowReasoning: IsFollowReasoningMode,
                        Source: CodexSubagentModelSource.Gateway)
                };
                CodexSubagentModelComboBox.Items.Add(item);
                CodexSubagentModelComboBox.SelectedItem = item;
            }
            else if (CodexSubagentModelComboBox.Items.Count == 0 ||
                     (CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag is SubagentModelItem { FollowModel: true })
            {
                PopulateGatewaySubagentModelChoices(SubagentConfiguration.Options with
                {
                    ModelFollowsMain = false,
                    ReasoningFollowsMain = IsFollowReasoningMode,
                    ModelSource = CodexSubagentModelSource.Gateway
                });
            }
            UpdateSubagentReasoningEffortOptions(SubagentConfiguration.Options.ReasoningEffort);
        }
        finally { _loadingSubagentSettings = false; }
        UpdateCodexSubagentAvailability();
        if (!string.Equals(previousMode, mode, StringComparison.Ordinal))
            ScheduleCodexSubagentAutoSave();
    }

    private void ScheduleCodexSubagentAutoSave()
    {
        if (_loadingSubagentSettings || !SubagentConfiguration.IsLoaded) return;
        _subagentAutoSaveRevision++;
        _subagentAutoSavePending = true;
        _subagentAutoSaveFailed = false;
        CodexSubagentApplyButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        CodexSubagentStatusText.Text = "正在保存子代理配置…";
        _subagentAutoSaveTimer.Stop();
        _subagentAutoSaveTimer.Start();
    }

    private async Task FlushCodexSubagentAutoSaveAsync()
    {
        if (!_subagentAutoSavePending) return;
        await SaveCodexSubagentSelectionAsync(automatic: true);
    }

    private async Task WaitForCodexSubagentAutoSaveAsync()
    {
        try
        {
            await FlushCodexSubagentAutoSaveAsync();
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Immediate subagent auto-save failed during unload: {exception}");
        }
        for (var attempt = 0; attempt < 300 && _subagentAutoSavePending; attempt++)
            await Task.Delay(20);
        if (_subagentAutoSavePending)
            Debug.WriteLine("The pending subagent configuration did not finish saving before unload.");
    }

    private void SubagentAutoSaveTimer_Tick(object? sender, object e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        _subagentAutoSaveTimer.Stop();
        await SaveCodexSubagentSelectionAsync(automatic: true);
    }, nameof(SubagentAutoSaveTimer_Tick), ShowAsyncEventFailure);

    private void CodexSubagentApplyButton_Click(object sender, RoutedEventArgs e)
        => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        await SaveCodexSubagentSelectionAsync(automatic: false);
    }, nameof(CodexSubagentApplyButton_Click), ShowAsyncEventFailure);

    private async Task SaveCodexSubagentSelectionAsync(bool automatic)
    {
        if (CodexSyncState.IsBlocked() || (automatic && _subagentAutoSaveRunning))
        {
            if (!automatic) return;
            _subagentAutoSaveRevision++;
            _subagentAutoSavePending = true;
            _subagentAutoSaveFailed = false;
            CodexSubagentApplyButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
            CodexSubagentStatusText.Text = "将在当前操作完成后自动保存…";
            _subagentAutoSaveTimer.Stop();
            _subagentAutoSaveTimer.Start();
            return;
        }
        if (_loadingSubagentSettings) return;
        _subagentAutoSaveTimer.Stop();
        var revision = _subagentAutoSaveRevision;
        if (automatic) _subagentAutoSaveRunning = true;
        CodexSubagentOptions requested;
        try { requested = ReadCodexSubagentSelection(); }
        catch (Exception exception)
        {
            if (automatic)
            {
                _subagentAutoSaveFailed = true;
                CodexSubagentStatusText.Text = "无法自动保存，请选择有效的模型和思考强度后重试。";
                CodexSubagentApplyButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                CodexSubagentApplyButton.IsEnabled = true;
                if (revision == _subagentAutoSaveRevision)
                    _subagentAutoSavePending = false;
            }
            else
            {
                await ShowMessageAsync("无法保存子代理配置", "请选择有效的子代理模型和思考强度。", exception);
            }
            if (automatic) _subagentAutoSaveRunning = false;
            return;
        }
        SetCodexIntegrationBusy(true);
        try
        {
            await SubagentConfiguration.SaveAsync(requested);
            _subagentDraft = null;
            _subagentAutoSaveFailed = false;
            await RefreshCodexSubagentStatusAsync();
            CodexSubagentStatusText.Text = _codexIntegrationManager.GetStatus().IsApplied
                ? "子代理配置已保存，重启 Codex 后生效。"
                : "已保存，连接 Codex 时会自动应用。";
        }
        catch (CodexSubagentPreferenceSaveException exception)
        {
            await RefreshCodexSubagentStatusAsync();
            if (automatic)
            {
                _subagentAutoSaveFailed = true;
                CodexSubagentStatusText.Text = "Codex 配置已更新，但网关偏好未保存，请点击重试保存。";
                CodexSubagentApplyButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                CodexSubagentApplyButton.IsEnabled = true;
            }
            else
            {
                await ShowMessageAsync("已更新配置，但偏好未保存", CodexSubagentStatusText.Text, exception);
            }
        }
        catch (Exception exception)
        {
            await RefreshCodexSubagentStatusAsync();
            if (automatic)
            {
                _subagentAutoSaveFailed = true;
                CodexSubagentStatusText.Text = $"子代理配置未能自动保存；{exception.Message}";
                CodexSubagentApplyButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                CodexSubagentApplyButton.IsEnabled = true;
            }
            else
            {
                await ShowMessageAsync("未能保存子代理配置", "无法保存子代理配置，请检查模型和 config.toml 后重试。", exception);
            }
        }
        finally
        {
            if (revision == _subagentAutoSaveRevision)
            {
                _subagentAutoSavePending = false;
            }
            else
            {
                _subagentAutoSaveTimer.Stop();
                _subagentAutoSaveTimer.Start();
            }
            if (!_subagentAutoSaveFailed)
                CodexSubagentApplyButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
            if (automatic) _subagentAutoSaveRunning = false;
            SetCodexIntegrationBusy(false);
            if (_subagentAutoSavePending && !_subagentAutoSaveRunning)
            {
                _subagentAutoSaveTimer.Stop();
                _subagentAutoSaveTimer.Start();
            }
        }
    }
}

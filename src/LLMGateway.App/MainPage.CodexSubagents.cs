using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _loadingSubagentSettings;
    private CodexSubagentOptions? _subagentDraft;
    private CodexSubagentConfigurationCoordinator? _subagentConfiguration;
    private CodexSubagentConfigurationCoordinator SubagentConfiguration =>
        _subagentConfiguration ??= new(_codexIntegrationManager, _repository);

    private sealed record SubagentModelItem(
        string DisplayName,
        string? ModelId,
        string? Slug,
        IReadOnlyList<ReasoningEffort>? SupportedEfforts,
        bool IsFollowMain,
        string? ExposedId = null,
        bool IsAvailable = true);

    private async Task InitializeCodexSubagentSettingsAsync()
    {
        _loadingSubagentSettings = true;
        try
        {
            await SubagentConfiguration.LoadAsync();
            PopulateSubagentModelComboBox();
            await RefreshCodexSubagentStatusAsync();
        }
        finally
        {
            _loadingSubagentSettings = false;
            SetCodexIntegrationBusy(_codexIntegrationBusy);
        }
    }

    private void PopulateSubagentModelComboBox()
    {
        var preference = _subagentDraft ?? SubagentConfiguration.Options;
        if (_snapshot is not null)
        {
            try { preference = CodexSubagentConfigurationCoordinator.ResolvePreference(preference, _snapshot); }
            catch (InvalidOperationException) { /* Display the missing choice rather than substituting a model. */ }
        }
        CodexSubagentModelComboBox.Items.Clear();
        var followMainItem = new ComboBoxItem
        {
            Content = "跟随主代理",
            Tag = new SubagentModelItem("跟随主代理", null, null, null, IsFollowMain: true)
        };
        CodexSubagentModelComboBox.Items.Add(followMainItem);
        ComboBoxItem? selectedItem = preference.FollowMainAgent ? followMainItem : null;

        if (_snapshot?.ExposedModels is { Count: > 0 } exposedModels)
        {
            var providerModelsById = _snapshot.ProviderModels.ToDictionary(static m => m.Id, static m => m, StringComparer.OrdinalIgnoreCase);
            foreach (var exposed in exposedModels.Where(static m => m.Enabled))
            {
                var slug = CodexModelIdAlias.ToCatalogSlug(exposed.PublicModelId, exposed.Id);
                IReadOnlyList<ReasoningEffort>? supportedEfforts = null;

                if (exposed.Kind == "Direct" && exposed.DirectProviderModelId is { } directId &&
                    providerModelsById.TryGetValue(directId, out var providerModel))
                {
                    supportedEfforts = GatewayConfigurationJson.DeserializeReasoningEfforts(providerModel.ReasoningEffortsJson);
                }
                else if (exposed.Kind == "Race" && exposed.RacePoolId is { } poolId &&
                         _snapshot.RacePools.FirstOrDefault(p => p.Id == poolId) is { } pool)
                {
                    var memberEfforts = pool.Members
                        .Where(static m => m.IsEnabled)
                        .Select(m => providerModelsById.TryGetValue(m.ProviderModelId, out var pm)
                            ? GatewayConfigurationJson.DeserializeReasoningEfforts(pm.ReasoningEffortsJson)
                            : null)
                        .Where(static e => e is not null)
                        .ToList();

                    if (memberEfforts.Count > 0 && memberEfforts.All(static e => e!.Count > 0))
                    {
                        var intersection = memberEfforts[0]!.AsEnumerable();
                        for (var i = 1; i < memberEfforts.Count; i++)
                        {
                            intersection = intersection.Intersect(memberEfforts[i]!);
                        }
                        supportedEfforts = intersection.ToList();
                    }
                }


                var item = new ComboBoxItem
                {
                    Content = $"{exposed.DisplayName} ({exposed.PublicModelId})",
                    Tag = new SubagentModelItem(exposed.DisplayName, exposed.PublicModelId, slug, supportedEfforts,
                        IsFollowMain: false, ExposedId: exposed.Id)
                };
                CodexSubagentModelComboBox.Items.Add(item);
                if (!preference.FollowMainAgent &&
                    string.Equals(exposed.Id, preference.TargetExposedModelId, StringComparison.OrdinalIgnoreCase))
                    selectedItem = item;
            }
        }

        if (selectedItem is null)
        {
            selectedItem = new ComboBoxItem
            {
                Content = $"不可用：{preference.TargetPublicModelId ?? preference.TargetExposedModelId}",
                Tag = new SubagentModelItem("不可用", preference.TargetPublicModelId, null, null, false,
                    preference.TargetExposedModelId, IsAvailable: false)
            };
            CodexSubagentModelComboBox.Items.Add(selectedItem);
        }
        CodexSubagentModelComboBox.SelectedItem = selectedItem;
        UpdateSubagentReasoningEffortOptions(preference.ReasoningEffort);
    }

    private void UpdateSubagentReasoningEffortOptions(string? preferredEffort = null)
    {
        CodexSubagentReasoningEffortComboBox.Items.Clear();
        var model = (CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag as SubagentModelItem;
        var automatic = new ComboBoxItem { Content = model?.IsFollowMain == true ? "跟随主代理" : "自动", Tag = "auto" };
        CodexSubagentReasoningEffortComboBox.Items.Add(automatic);
        ComboBoxItem selected = automatic;
        if (model is { IsFollowMain: false })
        {
            var efforts = model.SupportedEfforts is { } supported
                ? supported.Select(effort => effort.ToString().ToLowerInvariant()).ToArray()
                : new[] { "low", "medium", "high", "xhigh", "max" };
            foreach (var effort in efforts.Distinct(StringComparer.Ordinal))
            {
                var item = new ComboBoxItem { Content = effort, Tag = effort };
                CodexSubagentReasoningEffortComboBox.Items.Add(item);
                if (string.Equals(preferredEffort, effort, StringComparison.Ordinal)) selected = item;
            }
            if (preferredEffort is not null && ReferenceEquals(selected, automatic))
            {
                selected = new ComboBoxItem { Content = $"不可用：{preferredEffort}", Tag = preferredEffort, IsEnabled = false };
                CodexSubagentReasoningEffortComboBox.Items.Add(selected);
            }
        }
        CodexSubagentReasoningEffortComboBox.SelectedItem = selected;
        UpdateCodexSubagentAvailability();
    }

    private CodexSubagentOptions ReadCodexSubagentSelection()
    {
        if ((CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag is not SubagentModelItem { IsAvailable: true } model)
            throw new InvalidOperationException("所选子代理模型或思考强度不可用，请重新选择。");
        var effort = CodexSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem;
        // Follow-main deliberately disables the effort control, including its items.
        if (!model.IsFollowMain && effort is not { IsEnabled: true })
            throw new InvalidOperationException("所选思考强度不可用，请重新选择。");
        return SubagentConfiguration.Options with
        {
            FollowMainAgent = model.IsFollowMain,
            TargetExposedModelId = model.ExposedId,
            TargetPublicModelId = model.ModelId,
            ReasoningEffort = model.IsFollowMain || Equals(effort?.Tag, "auto") ? null : effort?.Tag as string
        };
    }

    private void RefreshCodexSubagentModelListIfLoaded()
    {
        if (_loadingSubagentSettings || !SubagentConfiguration.IsLoaded) return;
        if (CodexSubagentModelComboBox.SelectedItem is ComboBoxItem { Tag: SubagentModelItem model })
        {
            var effort = (CodexSubagentReasoningEffortComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            _subagentDraft = SubagentConfiguration.Options with
            {
                FollowMainAgent = model.IsFollowMain,
                TargetExposedModelId = model.ExposedId,
                TargetPublicModelId = model.ModelId,
                ReasoningEffort = model.IsFollowMain || effort == "auto" ? null : effort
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
            ? "子代理偏好无法读取，请检查已保存的设置。恢复 Codex 原配置仍可单独执行。"
            : status.ConfigStatus == CodexSubagentConfigStatus.Invalid
                ? "子代理配置存在冲突，请先检查 config.toml。"
                : SubagentConfiguration.PreferenceSavePending
                    ? "Codex 配置已更新，网关偏好尚未保存，请重新保存子代理配置。"
                    : !connection.IsApplied
                        ? status.IsApplied
                            ? "未连接；检测到旧版子代理管理配置，连接时将沿用原恢复记录。"
                            : "未连接，连接时自动应用已保存的选择。"
                        : !status.IsApplied
                            ? "已连接，子代理尚未接管；下次同步或保存时将应用。"
                            : status.HasAnyOverride
                                ? $"已写入；存在覆盖：{status.WorkspaceOverrideDescription ?? "外部或自定义代理设置"}。"
                                : "子代理配置已写入，重启 Codex 生效。";
        UpdateCodexSubagentAvailability();
        return Task.CompletedTask;
    }

    private void UpdateCodexSubagentAvailability()
    {
        var connection = _codexIntegrationManager.GetStatus();
        var subagent = _codexIntegrationManager.GetSubagentStatus();
        var editable = !_codexIntegrationBusy && !_savingCodexUnifiedContext && !_loadingSubagentSettings &&
            SubagentConfiguration.IsLoaded;
        CodexSubagentModelComboBox.IsEnabled = editable;
        CodexSubagentReasoningEffortComboBox.IsEnabled = editable &&
            (CodexSubagentModelComboBox.SelectedItem as ComboBoxItem)?.Tag is SubagentModelItem { IsFollowMain: false };
        CodexSubagentApplyButton.IsEnabled = editable && connection.ConfigStatus != CodexUserConfigStatus.Invalid &&
            subagent.ConfigStatus != CodexSubagentConfigStatus.Invalid &&
            (!connection.IsApplied || connection.SupportFilesPresent);
    }

    private void CodexSubagentModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubagentSettings) return;
        _loadingSubagentSettings = true;
        try { UpdateSubagentReasoningEffortOptions(); }
        finally { _loadingSubagentSettings = false; }
        UpdateCodexSubagentAvailability();
    }

    private async void CodexSubagentApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_codexIntegrationBusy || _savingCodexUnifiedContext || _loadingSubagentSettings) return;
        CodexSubagentOptions requested;
        try { requested = ReadCodexSubagentSelection(); }
        catch (Exception exception)
        {
            await ShowMessageAsync("无法保存子代理配置", "请选择有效的子代理模型和思考强度。", exception);
            return;
        }
        SetCodexIntegrationBusy(true);
        try
        {
            await SubagentConfiguration.SaveAsync(requested);
            _subagentDraft = null;
            await RefreshCodexSubagentStatusAsync();
            CodexSubagentStatusText.Text = _codexIntegrationManager.GetStatus().IsApplied
                ? "子代理配置已保存并写入，重启 Codex 生效。"
                : "选择已保存，连接 Codex 时自动应用。";
        }
        catch (CodexSubagentPreferenceSaveException exception)
        {
            await RefreshCodexSubagentStatusAsync();
            await ShowMessageAsync("Codex 配置已更新，偏好未保存", CodexSubagentStatusText.Text, exception);
        }
        catch (Exception exception)
        {
            await RefreshCodexSubagentStatusAsync();
            await ShowMessageAsync("未能保存子代理配置", "本次保存未完成，请检查模型目录与配置后重试。", exception);
        }
        finally { SetCodexIntegrationBusy(false); }
    }
}

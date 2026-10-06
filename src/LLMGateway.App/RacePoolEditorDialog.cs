using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Text;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private async Task<bool> RacePoolEditorDialogAsync(StoredGatewaySnapshot snapshot, StoredExposedModel? existing)
    {
        var isNew = existing is null;
        var pool = existing is null ? null : GetPool(snapshot, existing.RacePoolId);
        var publicId = new TextBox
        {
            Header = "下游模型 ID",
            Text = existing?.PublicModelId ?? RacePoolIdRules.SuggestPublicModelId(snapshot.ExposedModels.Select(static item => item.PublicModelId)),
            MinWidth = 0
        };
        var competitionTimeout = CreateTimeoutBox(pool?.CompetitionFirstOutputTimeoutSeconds ?? 30);
        var fallbackTimeout = CreateTimeoutBox(pool?.FallbackFirstOutputTimeoutSeconds ?? 30);
        var fallbackMode = new RadioButtons
        {
            Items = { "串行", "竞争" },
            SelectedIndex = pool?.FallbackMode == RaceFallbackMode.Race ? 1 : 0,
            MaxColumns = 2
        };
        var validationMessage = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            Visibility = Visibility.Collapsed
        };

        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(publicId);

        var modePanel = new StackPanel { Spacing = 4 };
        modePanel.Children.Add(new TextBlock { Text = "保底方式", FontWeight = FontWeights.SemiBold });
        modePanel.Children.Add(fallbackMode);
        root.Children.Add(modePanel);
        root.Children.Add(BuildTimeoutPanel("首输出期限（秒）", competitionTimeout, fallbackTimeout));
        root.Children.Insert(0, validationMessage);

        void SetValidationMessage(string message)
        {
            validationMessage.Text = message;
            validationMessage.Visibility = Visibility.Visible;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = isNew ? "新建竞争池" : "编辑竞争池",
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { MaxHeight = 640, HorizontalScrollMode = ScrollMode.Disabled, Content = root }
        };
        var saveSucceeded = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            args.Cancel = true;
            try
            {
                var downstreamId = publicId.Text.Trim();
                if (string.IsNullOrWhiteSpace(downstreamId) || RacePoolIdRules.IsUsedByAnother(
                        downstreamId, snapshot.ExposedModels.Select(static item => (item.Id, item.PublicModelId)), existing?.Id))
                {
                    SetValidationMessage("下游模型 ID 不能为空，也不能与其他公开模型重复。");
                    return;
                }

                if (!RacePoolUiRules.TryGetPositiveWholeSeconds(competitionTimeout.Value, out var competitionSeconds) ||
                    !RacePoolUiRules.TryGetPositiveWholeSeconds(fallbackTimeout.Value, out var fallbackSeconds))
                {
                    SetValidationMessage("两个期限都必须是 1 到 86400 秒的有限整数。");
                    return;
                }

                var poolId = pool?.Id ?? "race-pool-" + Guid.NewGuid().ToString("N");
                var members = (pool?.Members ?? []).Select(static member => member with { IsEnabled = true }).ToArray();
                var storedPool = new StoredRacePool(poolId, pool?.Name ?? downstreamId + "-pool", pool?.AllowUnknownCapabilities ?? true, members,
                    fallbackMode.SelectedIndex == 1 ? RaceFallbackMode.Race : RaceFallbackMode.Serial,
                    pool?.EnableInternalReuse ?? false, competitionSeconds, fallbackSeconds);
                var exposed = existing is null
                    ? new StoredExposedModel("exposed-model-" + Guid.NewGuid().ToString("N"), downstreamId,
                        downstreamId,
                        ExposedModelKind.Race.ToString(), null, null, false, snapshot.ExposedModels.Count * 10, poolId)
                    : existing with
                    {
                        PublicModelId = downstreamId
                    };

                await _repository.SaveRacePoolAsync(storedPool, exposed);
                saveSucceeded = true;
                args.Cancel = false;
            }
            catch (Exception exception)
            {
                SetValidationMessage("保存失败，内容仍保留在此窗口。" + Environment.NewLine + exception.Message);
            }
            finally
            {
                deferral.Complete();
            }
        };

        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary && saveSucceeded;
    }

    private async Task<RacePoolPickerResult> RacePoolModelPickerDialogAsync(StoredGatewaySnapshot snapshot, string poolId)
    {
        var providerNames = snapshot.Providers.ToDictionary(static provider => provider.Id, static provider => provider.Name, StringComparer.OrdinalIgnoreCase);
        var candidates = RacePoolPickerCatalog.Build(snapshot, poolId);
        var selectableCandidates = candidates.Where(static candidate => candidate.CanSelect).ToArray();
        var selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var search = new TextBox { PlaceholderText = "搜索供应商、模型名称或 ID", MinWidth = 0 };
        var results = new StackPanel { Spacing = 8 };
        var scrollViewer = new ScrollViewer
        {
            MaxHeight = 520,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = results
        };
        var content = new StackPanel { Spacing = 10, MinWidth = 360 };
        content.Children.Add(search);
        content.Children.Add(scrollViewer);

        var importProviders = snapshot.Providers
            .Where(provider => !IsRetiredSenseNovaBuiltIn(provider))
            .OrderBy(static provider => provider.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var importProviderCombo = new ComboBox
        {
            Header = "导入模型到供应商",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 0,
            IsEnabled = importProviders.Length > 0
        };
        foreach (var provider in importProviders)
            importProviderCombo.Items.Add(new ComboBoxItem { Content = provider.Name, Tag = provider.Id });
        if (importProviderCombo.Items.Count > 0)
            importProviderCombo.SelectedIndex = 0;
        var importButton = new Button
        {
            Content = "从供应商导入模型…",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = importProviders.Length > 0
        };
        ToolTipService.SetToolTip(importButton, "先导入供应商目录中的模型，再回到本窗口选择。");
        content.Children.Add(importProviderCombo);
        content.Children.Add(importButton);

        ContentDialog? dialog = null;
        string? requestedImportProviderId = null;
        importButton.Click += (_, _) =>
        {
            requestedImportProviderId = (importProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (!string.IsNullOrWhiteSpace(requestedImportProviderId))
                dialog?.Hide();
        };
        void UpdateSelectionButton()
        {
            if (dialog is null)
                return;
            dialog.PrimaryButtonText = $"添加所选 ({selectedIds.Count})";
            dialog.IsPrimaryButtonEnabled = selectedIds.Count > 0;
        }

        void RenderResults()
        {
            results.Children.Clear();
            var query = search.Text.Trim();
            var filtered = selectableCandidates.Where(candidate =>
            {
                var model = candidate.Model;
                var providerName = candidate.ProviderName;
                return query.Length == 0 || model.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    model.UpstreamModelId.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    (model.PublicModelId?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                    providerName.Contains(query, StringComparison.CurrentCultureIgnoreCase);
            });

            foreach (var providerGroup in filtered.GroupBy(candidate => candidate.Model.ProviderId, StringComparer.OrdinalIgnoreCase))
            {
                var providerName = providerNames.GetValueOrDefault(providerGroup.Key, providerGroup.Key);
                var group = new StackPanel { Spacing = 6 };
                group.Children.Add(new TextBlock { Text = providerName, FontWeight = FontWeights.SemiBold });
                foreach (var candidate in providerGroup)
                {
                    var model = candidate.Model;
                    var details = new StackPanel { Spacing = 2 };
                    details.Children.Add(new TextBlock { Text = model.DisplayName, TextWrapping = TextWrapping.Wrap });
                    details.Children.Add(new TextBlock
                    {
                        Text = model.UpstreamModelId + " · " + candidate.StatusText,
                        FontSize = 12,
                        Opacity = 0.75,
                        TextWrapping = TextWrapping.Wrap
                    });
                    var checkBox = new CheckBox
                    {
                        Content = details,
                        IsChecked = selectedIds.Contains(model.Id),
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    checkBox.Checked += (_, _) =>
                    {
                        selectedIds.Add(model.Id);
                        UpdateSelectionButton();
                    };
                    checkBox.Unchecked += (_, _) =>
                    {
                        selectedIds.Remove(model.Id);
                        UpdateSelectionButton();
                    };
                    group.Children.Add(new Border
                    {
                        BorderThickness = new Thickness(1),
                        BorderBrush = (Brush)Application.Current.Resources["SystemControlForegroundBaseLowBrush"],
                        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(6),
                        Child = checkBox
                    });
                }
                results.Children.Add(group);
            }

            if (results.Children.Count == 0)
                results.Children.Add(new TextBlock { Text = "没有匹配的可用模型。", Opacity = 0.75 });
        }

        search.TextChanged += (_, _) => RenderResults();
        dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "选择模型",
            PrimaryButtonText = "添加所选 (0)",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = content
        };
        RenderResults();
        var result = await dialog.ShowAsync();
        if (!string.IsNullOrWhiteSpace(requestedImportProviderId))
            return new RacePoolPickerResult(null, requestedImportProviderId);
        return result == ContentDialogResult.Primary
            ? new RacePoolPickerResult(selectableCandidates.Select(static candidate => candidate.Model).Where(model => selectedIds.Contains(model.Id)).ToArray(), null)
            : new RacePoolPickerResult(null, null);
    }

    private static NumberBox CreateTimeoutBox(int seconds) => new()
    {
        Value = seconds,
        Minimum = 1,
        Maximum = RaceModelConfig.MaximumFirstOutputTimeoutSeconds,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        MinWidth = 0
    };

    private static StackPanel BuildTimeoutPanel(string title, NumberBox competition, NumberBox fallback)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Spacing = 3 };
        left.Children.Add(new TextBlock { Text = "竞争组" });
        left.Children.Add(competition);
        var right = new StackPanel { Spacing = 3 };
        right.Children.Add(new TextBlock { Text = "保底组" });
        right.Children.Add(fallback);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        panel.Children.Add(grid);
        return panel;
    }

    private static GatewayCatalog BuildInternalModelCatalog(StoredGatewaySnapshot snapshot)
    {
        var providers = snapshot.Providers.Where(provider => !IsRetiredSenseNovaBuiltIn(provider)).ToArray();
        var providerIds = providers.Select(static provider => provider.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var providerModels = snapshot.ProviderModels.Where(model => providerIds.Contains(model.ProviderId)).ToArray();
        var exposedModels = snapshot.ExposedModels
            .Where(stored => string.Equals(stored.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase) ||
                providerModels.Any(model => string.Equals(model.Id, stored.DirectProviderModelId, StringComparison.OrdinalIgnoreCase)))
            .Select(stored =>
        {
            if (string.Equals(stored.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                var storedPool = GetPool(snapshot, stored.RacePoolId);
                var members = (storedPool?.Members ?? [])
                    .Select(static member => new RaceModelMember(member.ProviderModelId, member.Priority, member.IsEnabled,
                        stage: member.Stage));
                var config = new RaceModelConfig(members, storedPool?.AllowUnknownCapabilities ?? false,
                    storedPool?.FallbackMode ?? RaceFallbackMode.Serial, storedPool?.EnableInternalReuse ?? false,
                    storedPool?.CompetitionFirstOutputTimeoutSeconds ?? 30, storedPool?.FallbackFirstOutputTimeoutSeconds ?? 30);
                return ExposedModel.Race(stored.PublicModelId, stored.DisplayName, config, stored.Enabled);
            }

            var mappingId = string.IsNullOrWhiteSpace(stored.DirectProviderModelId) ? string.Empty : stored.DirectProviderModelId;
            return ExposedModel.Direct(stored.PublicModelId, stored.DisplayName,
                new DirectModelMapping(mappingId.Length == 0 ? "missing-provider-model-" + stored.Id : mappingId, stored.Enabled), stored.Enabled);
        }).ToArray();
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(providers.Select(ToDomain), providerModels.Select(ToDomain), exposedModels);
        return catalog;
    }

    private static bool IsVisionQualifiedInternalModel(ExposedModel exposed, StoredGatewaySnapshot snapshot)
    {
        var providerById = snapshot.Providers
            .Where(provider => !IsRetiredSenseNovaBuiltIn(provider))
            .ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        var modelById = snapshot.ProviderModels.ToDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);

        bool IsEnabledVisionModel(string modelId, bool allowUnknown)
        {
            if (!modelById.TryGetValue(modelId, out var storedModel) || !storedModel.Enabled ||
                !providerById.TryGetValue(storedModel.ProviderId, out var provider) || !provider.Enabled)
                return false;
            var capabilities = GatewayConfigurationJson.DeserializeCapabilities(storedModel.CapabilitiesJson);
            return capabilities.IsCompatibleWith(Capability.Vision, allowUnknown);
        }

        if (exposed.DirectMapping is { IsEnabled: true } mapping)
            return IsEnabledVisionModel(mapping.ProviderModelId, allowUnknown: false);
        if (exposed.RaceConfig is not { EnableInternalReuse: true } race)
            return false;
        return race.Members.Any(member => member.IsEnabled && IsEnabledVisionModel(member.ProviderModelId, race.AllowUnknownCapabilities));
    }

    private static bool IsAvailableInternalModel(ExposedModel exposed, StoredGatewaySnapshot snapshot)
    {
        var activeProviders = snapshot.Providers
            .Where(provider => provider.Enabled && !IsRetiredSenseNovaBuiltIn(provider))
            .Select(static provider => provider.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeModels = snapshot.ProviderModels
            .Where(model => model.Enabled && activeProviders.Contains(model.ProviderId))
            .Select(static model => model.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (exposed.DirectMapping is { IsEnabled: true } direct)
            return activeModels.Contains(direct.ProviderModelId);
        if (exposed.RaceConfig is not { EnableInternalReuse: true } race)
            return false;
        return race.Members.Any(member => member.IsEnabled && activeModels.Contains(member.ProviderModelId));
    }

}

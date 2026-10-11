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
        var picker = await RacePoolModelPickerDialogAsync(snapshot, poolId, new RacePoolPickerSelectionState());
        return picker.Result;
    }

    /// <summary>
    /// Shows the picker reusing <paramref name="selection"/> across dialog rebuilds so a provider
    /// import round trip never silently drops models the user already checked.
    /// </summary>
    private async Task<(RacePoolPickerResult Result, IReadOnlyList<string> RemovedIds)> RacePoolModelPickerDialogAsync(
        StoredGatewaySnapshot snapshot,
        string poolId,
        RacePoolPickerSelectionState selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var providerNames = snapshot.Providers.ToDictionary(static provider => provider.Id, static provider => provider.Name, StringComparer.OrdinalIgnoreCase);
        var candidates = RacePoolPickerCatalog.Build(snapshot, poolId);
        var removedIds = selection.Reconcile(candidates);
        var search = new TextBox { PlaceholderText = "搜索供应商、模型名称或 ID", MinWidth = 0 };
        var notice = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            Visibility = removedIds.Count == 0 ? Visibility.Collapsed : Visibility.Visible
        };
        if (removedIds.Count > 0)
            notice.Text = $"有 {removedIds.Count} 个此前勾选的模型已不可添加，本次自动取消：{string.Join("、", removedIds)}";
        var results = new StackPanel { Spacing = 8 };
        var scrollViewer = new ScrollViewer
        {
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = results
        };
        // A bounded Grid lets the model list take whatever height the dialog has left after
        // the search box, notice, and import row, so a short app window shrinks the list
        // instead of pushing its bottom rows out of view.
        var content = new Grid { RowSpacing = 10, MinWidth = 360 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 96 });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(search, 0);
        Grid.SetRow(notice, 1);
        Grid.SetRow(scrollViewer, 2);
        content.Children.Add(search);
        content.Children.Add(notice);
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
        ToolTipService.SetToolTip(importButton, "先导入供应商目录中的模型，再回到本窗口选择；已勾选的模型会保留。");
        // The import controls share one auto-sized row so they stay reachable below the list.
        var importRow = new Grid { ColumnSpacing = 8 };
        importRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        importRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(importProviderCombo, 0);
        Grid.SetColumn(importButton, 1);
        importRow.Children.Add(importProviderCombo);
        importRow.Children.Add(importButton);
        Grid.SetRow(importRow, 3);
        content.Children.Add(importRow);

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
            dialog.PrimaryButtonText = $"添加所选 ({selection.SelectedIds.Count})";
            dialog.IsPrimaryButtonEnabled = selection.SelectedIds.Count > 0;
        }

        void RenderResults()
        {
            results.Children.Clear();
            var query = search.Text.Trim();
            var filtered = candidates.Where(candidate => RacePoolPickerCatalog.MatchesQuery(candidate, query));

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
                        IsChecked = candidate.CanSelect && selection.IsSelected(model.Id),
                        IsEnabled = candidate.CanSelect,
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    // Register handlers after the initial IsChecked assignment so restoring a saved
                    // selection cannot fire Checked/Unchecked and rewrite state during redraw.
                    checkBox.Checked += (_, _) =>
                    {
                        selection.SetSelected(model.Id, true);
                        UpdateSelectionButton();
                    };
                    checkBox.Unchecked += (_, _) =>
                    {
                        selection.SetSelected(model.Id, false);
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
                results.Children.Add(new TextBlock { Text = "没有匹配的模型。可先在下方导入供应商模型。", Opacity = 0.75 });
        }

        void UpdateContentHeightBudget()
        {
            if (XamlRoot is null)
                return;
            // Reserve room for the dialog title, action buttons, padding, and outer margin so
            // the measured content never exceeds what the host window can show.
            const double chromeBudget = 220d;
            const double minimumContentHeight = 240d;
            content.MaxHeight = Math.Max(minimumContentHeight, XamlRoot.Size.Height - chromeBudget);
        }

        Windows.Foundation.TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> resizeHandler = (_, _) => UpdateContentHeightBudget();
        UpdateContentHeightBudget();
        XamlRoot.Changed += resizeHandler;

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
        UpdateSelectionButton();
        RenderResults();
        var result = await dialog.ShowAsync();
        XamlRoot.Changed -= resizeHandler;
        if (!string.IsNullOrWhiteSpace(requestedImportProviderId))
            return (new RacePoolPickerResult(null, requestedImportProviderId), removedIds);
        return result == ContentDialogResult.Primary
            ? (new RacePoolPickerResult(selection.ResolveSelectedModels(candidates), null), removedIds)
            : (new RacePoolPickerResult(null, null), removedIds);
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

    private static StackPanel BuildTimeoutPanel(string header, NumberBox competition, NumberBox fallback)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = header, FontWeight = FontWeights.SemiBold });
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

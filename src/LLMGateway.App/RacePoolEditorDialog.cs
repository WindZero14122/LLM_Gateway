using System.Collections.ObjectModel;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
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
        var displayName = new TextBox { Header = "显示名称", Text = existing?.DisplayName ?? "", PlaceholderText = "默认使用下游模型 ID", MinWidth = 0 };
        var competitionTimeout = CreateTimeoutBox(pool?.CompetitionFirstOutputTimeoutSeconds ?? 30);
        var fallbackTimeout = CreateTimeoutBox(pool?.FallbackFirstOutputTimeoutSeconds ?? 30);
        var unknownCapabilities = new ToggleSwitch { Header = "允许未知能力", IsOn = pool?.AllowUnknownCapabilities ?? true, MinWidth = 0 };
        var internalReuse = new ToggleSwitch { Header = "允许内部调用", IsOn = pool?.EnableInternalReuse ?? false, MinWidth = 0 };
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

        var providerNames = snapshot.Providers.ToDictionary(static provider => provider.Id, static provider => provider.Name, StringComparer.OrdinalIgnoreCase);
        var availableProviderIds = snapshot.Providers
            .Where(provider => provider.Enabled && !IsRetiredSenseNovaBuiltIn(provider))
            .Select(static provider => provider.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modelsById = snapshot.ProviderModels.ToDictionary(static model => model.Id, StringComparer.OrdinalIgnoreCase);
        var addableModels = snapshot.ProviderModels
            .Where(model => model.Enabled && snapshot.Providers.Any(provider =>
                string.Equals(provider.Id, model.ProviderId, StringComparison.OrdinalIgnoreCase) && provider.Enabled && !IsRetiredSenseNovaBuiltIn(provider)))
            .OrderBy(model => providerNames.GetValueOrDefault(model.ProviderId, model.ProviderId), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static model => model.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var competitionMembers = new ObservableCollection<RaceMemberEditorEntry>();
        var fallbackMembers = new ObservableCollection<RaceMemberEditorEntry>();
        var memberSelectors = new List<(ComboBox Selector, Button AddButton)>();
        if (pool is not null)
        {
            foreach (var member in pool.Members.OrderBy(static item => item.Stage).ThenBy(static item => item.Priority))
            {
                var entry = new RaceMemberEditorEntry(member, modelsById.GetValueOrDefault(member.ProviderModelId), providerNames, availableProviderIds);
                (member.Stage == RaceMemberStage.Fallback ? fallbackMembers : competitionMembers).Add(entry);
            }
        }

        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(publicId);
        root.Children.Add(displayName);
        root.Children.Add(BuildMemberGroup("竞争组", competitionMembers, RaceMemberStage.Competition));
        root.Children.Add(BuildMemberGroup("保底组", fallbackMembers, RaceMemberStage.Fallback));

        var modePanel = new StackPanel { Spacing = 4 };
        modePanel.Children.Add(new TextBlock { Text = "保底方式", FontWeight = FontWeights.SemiBold });
        modePanel.Children.Add(fallbackMode);
        root.Children.Add(modePanel);
        root.Children.Add(BuildTimeoutPanel("首输出期限（秒）", competitionTimeout, fallbackTimeout));
        var options = new Grid { ColumnSpacing = 8 };
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(internalReuse, 1);
        options.Children.Add(unknownCapabilities);
        options.Children.Add(internalReuse);
        root.Children.Add(options);
        root.Children.Insert(0, validationMessage);

        void SetValidationMessage(string message)
        {
            validationMessage.Text = message;
            validationMessage.Visibility = Visibility.Visible;
        }

        void RefreshAvailableChoices()
        {
            var usedIds = competitionMembers.Concat(fallbackMembers)
                .Select(static entry => entry.ModelId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (selector, addButton) in memberSelectors)
            {
                var previousId = (selector.SelectedItem as ProviderModelChoice)?.Model.Id;
                selector.Items.Clear();
                foreach (var model in addableModels.Where(model => !usedIds.Contains(model.Id)))
                    selector.Items.Add(new ProviderModelChoice(model, providerNames.GetValueOrDefault(model.ProviderId, model.ProviderId)));
                selector.SelectedItem = selector.Items.OfType<ProviderModelChoice>()
                    .FirstOrDefault(choice => string.Equals(choice.Model.Id, previousId, StringComparison.OrdinalIgnoreCase));
                addButton.IsEnabled = selector.SelectedItem is ProviderModelChoice;
            }
        }

        StackPanel BuildMemberGroup(string title, ObservableCollection<RaceMemberEditorEntry> entries, RaceMemberStage stage)
        {
            var section = new StackPanel { Spacing = 6 };
            section.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
            var choose = new ComboBox { PlaceholderText = "选择已启用模型", HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
            var add = new Button { Content = "添加", IsEnabled = false };
            var rows = new StackPanel { Spacing = 4 };
            memberSelectors.Add((choose, add));
            choose.SelectionChanged += (_, _) => add.IsEnabled = choose.SelectedItem is ProviderModelChoice;
            add.Click += (_, _) =>
            {
                if (choose.SelectedItem is not ProviderModelChoice choice)
                    return;
                if (competitionMembers.Concat(fallbackMembers).Any(entry => string.Equals(entry.ModelId, choice.Model.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    SetValidationMessage("此模型已在竞争组或保底组中。每个模型只能加入一个组。");
                    RefreshAvailableChoices();
                    return;
                }
                entries.Add(new RaceMemberEditorEntry(
                    new StoredRacePoolMember("race-pool-member-" + Guid.NewGuid().ToString("N"), pool?.Id ?? string.Empty,
                        choice.Model.Id, entries.Count * 10, true, stage), choice.Model, providerNames, availableProviderIds));
                validationMessage.Visibility = Visibility.Collapsed;
                RefreshAvailableChoices();
                RenderRows();
            };
            var addGrid = new Grid { ColumnSpacing = 8 };
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(add, 1);
            addGrid.Children.Add(choose);
            addGrid.Children.Add(add);
            section.Children.Add(addGrid);
            section.Children.Add(rows);

            void RenderRows()
            {
                rows.Children.Clear();
                for (var index = 0; index < entries.Count; index++)
                {
                    var capturedIndex = index;
                    var entry = entries[index];
                    var row = new StackPanel { Spacing = 4, Margin = new Thickness(0, 5, 0, 5) };
                    var state = new TextBlock { Text = $"{capturedIndex + 1}. {entry.Label}", TextWrapping = TextWrapping.Wrap, MinWidth = 120 };
                    if (!entry.ModelAvailable)
                        state.Text += "（模型不可用）";
                    row.Children.Add(state);
                    var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
                    var enabled = new ToggleSwitch { IsOn = entry.Member.IsEnabled, MinWidth = 44, OffContent = string.Empty, OnContent = string.Empty, VerticalAlignment = VerticalAlignment.Center };
                    ToolTipService.SetToolTip(enabled, "启用或停用此成员");
                    AutomationProperties.SetName(enabled, entry.Label + "，启用或停用");
                    enabled.Toggled += (_, _) => entry.Member = entry.Member with { IsEnabled = enabled.IsOn };
                    controls.Children.Add(enabled);
                    var up = new Button { Content = new SymbolIcon { Symbol = Symbol.Up }, Padding = new Thickness(7, 4, 7, 4), IsEnabled = capturedIndex > 0 };
                    ToolTipService.SetToolTip(up, "上移");
                    up.Click += (_, _) => MoveEntry(entries, capturedIndex, -1, RenderRows);
                    var down = new Button
                    {
                        Content = new SymbolIcon
                        {
                            Symbol = Symbol.Up,
                            RenderTransform = new RotateTransform { Angle = 180 },
                            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5)
                        },
                        Padding = new Thickness(7, 4, 7, 4),
                        IsEnabled = capturedIndex < entries.Count - 1
                    };
                    ToolTipService.SetToolTip(down, "下移");
                    down.Click += (_, _) => MoveEntry(entries, capturedIndex, 1, RenderRows);
                    controls.Children.Add(up);
                    controls.Children.Add(down);
                    var remove = new Button { Content = new SymbolIcon { Symbol = Symbol.Delete }, Padding = new Thickness(7, 4, 7, 4) };
                    ToolTipService.SetToolTip(remove, "移除此成员");
                    AutomationProperties.SetName(remove, entry.Label + "，移除");
                    remove.Click += (_, _) =>
                    {
                        entries.RemoveAt(capturedIndex);
                        validationMessage.Visibility = Visibility.Collapsed;
                        RefreshAvailableChoices();
                        RenderRows();
                    };
                    controls.Children.Add(remove);
                    row.Children.Add(controls);
                    rows.Children.Add(row);
                }
            }

            RenderRows();
            return section;
        }

        // Both selectors must exist before initializing their shared candidate list.
        RefreshAvailableChoices();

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

                if (competitionMembers.Count == 0)
                {
                    SetValidationMessage("竞争组至少需要一个已配置成员；保底组可以留空。");
                    return;
                }

                if (!RacePoolUiRules.HasUniqueMemberIds([competitionMembers.Select(static entry => entry.ModelId), fallbackMembers.Select(static entry => entry.ModelId)]))
                {
                    SetValidationMessage("同一个模型只能加入一个组。");
                    return;
                }

                var poolId = pool?.Id ?? "race-pool-" + Guid.NewGuid().ToString("N");
                var selected = competitionMembers.Select((entry, index) => entry.Member with { Priority = index * 10, Stage = RaceMemberStage.Competition })
                    .Concat(fallbackMembers.Select((entry, index) => entry.Member with { Priority = index * 10, Stage = RaceMemberStage.Fallback }))
                    .Select(member => member with { PoolId = poolId })
                    .ToArray();
                var storedPool = new StoredRacePool(poolId, pool?.Name ?? downstreamId + "-pool", unknownCapabilities.IsOn, selected,
                    fallbackMode.SelectedIndex == 1 ? RaceFallbackMode.Race : RaceFallbackMode.Serial,
                    internalReuse.IsOn, competitionSeconds, fallbackSeconds);
                var exposed = existing is null
                    ? new StoredExposedModel("exposed-model-" + Guid.NewGuid().ToString("N"), downstreamId,
                        string.IsNullOrWhiteSpace(displayName.Text) ? downstreamId : displayName.Text.Trim(),
                        ExposedModelKind.Race.ToString(), null, null, true, snapshot.ExposedModels.Count * 10, poolId)
                    : existing with
                    {
                        PublicModelId = downstreamId,
                        DisplayName = string.IsNullOrWhiteSpace(displayName.Text) ? downstreamId : displayName.Text.Trim()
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

    private static void MoveEntry(ObservableCollection<RaceMemberEditorEntry> entries, int index, int delta, Action refresh)
    {
        var target = index + delta;
        if (target < 0 || target >= entries.Count)
            return;
        entries.Move(index, target);
        refresh();
    }

    private sealed class ProviderModelChoice
    {
        private readonly string _providerName;

        public ProviderModelChoice(StoredProviderModel model, string providerName)
        {
            Model = model;
            _providerName = providerName;
        }

        public StoredProviderModel Model { get; }

        public override string ToString() => _providerName + "/" + Model.DisplayName;
    }

    private sealed class RaceMemberEditorEntry
    {
        private readonly StoredProviderModel? _model;
        private readonly IReadOnlyDictionary<string, string> _providerNames;
        private readonly IReadOnlySet<string> _availableProviderIds;
        public RaceMemberEditorEntry(StoredRacePoolMember member, StoredProviderModel? model, IReadOnlyDictionary<string, string> providerNames, IReadOnlySet<string> availableProviderIds)
        {
            Member = member;
            _model = model;
            _providerNames = providerNames;
            _availableProviderIds = availableProviderIds;
        }
        public StoredRacePoolMember Member { get; set; }
        public string ModelId => Member.ProviderModelId;
        public bool ModelAvailable => _model is { Enabled: true } && _availableProviderIds.Contains(_model.ProviderId);
        public string Label => _model is null ? "已删除模型 · " + ModelId : _providerNames.GetValueOrDefault(_model.ProviderId, "已删除供应商") + "/" + _model.DisplayName;
    }
}

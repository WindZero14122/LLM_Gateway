using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private static bool IsBailianNativeModelOwner(StoredProvider provider)
        => provider.Kind == ProviderKind.BailianTokenPlan &&
           BailianMediaProvider.HasFixedEndpoint(provider.Kind, provider.BaseUrl) &&
           provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle;

    private bool CanConfigureBailianNativeModels(StoredProvider provider)
        => IsBailianNativeModelOwner(provider) && provider.Enabled &&
           WindowsDpapiSecretProtector.IsProtectedEnvelope(provider.ProtectedApiKey) &&
           Providers.Any(card => card.Source.Id == provider.Id && card.Source.Enabled &&
               card.Source.CredentialRevision == provider.CredentialRevision &&
               card.Source.ProtectedApiKey == provider.ProtectedApiKey && card.HasConfiguredApiKey);

    internal static BailianNativeModel? FindBailianNativeIdentity(StoredProviderModel model)
        => BailianNativeModelCatalog.Models.FirstOrDefault(native =>
            string.Equals(model.Id, native.GetProviderModelId(model.ProviderId), StringComparison.OrdinalIgnoreCase));

    private async Task ShowBailianNativeModelEditorAsync(StoredProvider provider, StoredProviderModel? existing = null)
    {
        var snapshot = await _repository.LoadAsync();
        var owner = snapshot.Providers.FirstOrDefault(item => item.Id == provider.Id);
        if (owner is null || !IsBailianNativeModelOwner(owner))
        {
            await ShowMessageAsync("此供应商不支持添加原生模型", "仅百炼 Token Plan 的固定端点支持此处的原生模型。", null);
            return;
        }

        BailianNativeModel[] choices;
        if (existing is not null)
        {
            var existingId = existing.Id;
            existing = snapshot.ProviderModels.FirstOrDefault(model => model.Id == existingId && model.ProviderId == provider.Id);
            if (existing is null || FindBailianNativeIdentity(existing) is not { } native ||
                existing.PrimaryModelType != native.ModelType ||
                !string.Equals(existing.UpstreamModelId, native.UpstreamModelId, StringComparison.Ordinal))
            {
                await ShowMessageAsync("该记录不是可编辑的原生模型", "现有记录不会自动转换。可返回列表查看或停用该记录。", null);
                return;
            }
            choices = [native];
        }
        else
        {
            if (!CanConfigureBailianNativeModels(owner))
            {
                await ShowMessageAsync("暂不能添加原生模型", "请先为该 Token Plan 供应商配置 API Key 并启用，再添加原生模型。", null);
                return;
            }
            var occupiedIds = snapshot.ProviderModels.Select(static item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            choices = BailianNativeModelCatalog.Models
                .Where(native => !occupiedIds.Contains(native.GetProviderModelId(owner.Id))).ToArray();
            if (choices.Length == 0)
            {
                await ShowMessageAsync("原生模型已添加", "已停用的模型仍保留在列表中。可直接编辑或启用现有模型。", null);
                return;
            }
        }

        var typeBox = new ComboBox { Header = "模型类型", HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = existing is null };
        AutomationProperties.SetAutomationId(typeBox, "BailianNativeModelType");
        ModelEditorProtocolContext LabelContext(BailianNativeModel native) =>
            new(owner.Kind, owner.Protocol, owner.BaseUrl, new ModelEditorNativeProtocol(owner.Kind, native.ModelType, native.ProtocolDisplayName));
        foreach (var native in choices)
            typeBox.Items.Add(new ComboBoxItem
            {
                Content = ModelEditorProtocolLabels.ModelTypeLabel(native.ModelType, LabelContext(native)),
                Tag = native
            });

        var protocolBox = new ComboBox { Header = "该模型的请求协议", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(protocolBox, "BailianNativeModelProtocol");
        var nativeProtocolItem = new ComboBoxItem();
        protocolBox.Items.Add(nativeProtocolItem);
        protocolBox.SelectedIndex = 0;
        var customEditor = existing is null ? null : new CustomModelProtocolEditor(existing);
        if (existing is not null) CustomModelProtocolEditor.AddOption(protocolBox, existing.CustomConnectionJson is not null);
        var requestPaths = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(requestPaths, "BailianNativeRequestPaths");
        var upstreamBox = new TextBox { Header = "上游模型 ID", IsReadOnly = true };
        AutomationProperties.SetAutomationId(upstreamBox, "BailianNativeUpstreamId");
        var nameBox = new TextBox { Header = "显示名称（可选）", MaxLength = 256, Text = existing?.DisplayName ?? string.Empty };
        void UpdateDetails()
        {
            if (typeBox.SelectedItem is not ComboBoxItem { Tag: BailianNativeModel native }) return;
            nativeProtocolItem.Content = ModelEditorProtocolLabels.ProtocolLabel(native.ModelType, LabelContext(native), chosenProtocol: null);
            customEditor?.Refresh(protocolBox, native.ModelType);
            requestPaths.Visibility = CustomModelProtocolEditor.IsSelected(protocolBox) ? Visibility.Collapsed : Visibility.Visible;
            requestPaths.Text = $"网关入口：POST {native.EndpointPath}";
            if (native.ModelType == ModelType.VideoGeneration)
                requestPaths.Text += $"\n任务查询：GET {BailianMediaProvider.VideoTaskPath}<TASK_ID>";
            upstreamBox.Text = native.UpstreamModelId;
            nameBox.PlaceholderText = native.DisplayName;
        }

        typeBox.SelectionChanged += (_, _) => UpdateDetails();
        protocolBox.SelectionChanged += (_, _) => UpdateDetails();
        typeBox.SelectedIndex = 0;
        UpdateDetails();
        var fields = new StackPanel { Spacing = 8, Children = { typeBox, protocolBox } };
        if (customEditor is not null) fields.Children.Add(customEditor.Root);
        fields.Children.Add(requestPaths);
        fields.Children.Add(upstreamBox);
        fields.Children.Add(nameBox);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = existing is null ? "添加百炼原生模型" : "编辑百炼原生模型",
            PrimaryButtonText = existing is null ? "添加" : "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None,
            Content = new ScrollViewer { HorizontalScrollMode = ScrollMode.Disabled, Content = fields }
        };
        string? customConnection = null;
        if (customEditor is not null && existing is { PrimaryModelType: { } modelType } original)
            dialog.PrimaryButtonClick += (_, args) =>
                args.Cancel = !customEditor.TryBuild(protocolBox, modelType, original, _secretProtector, out customConnection);
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary ||
            typeBox.SelectedItem is not ComboBoxItem { Tag: BailianNativeModel selected })
            return;

        var name = string.IsNullOrWhiteSpace(nameBox.Text) ? selected.DisplayName : nameBox.Text.Trim();
        if (existing is not null && (customConnection is not null || existing.CustomConnectionJson is not null))
        {
            try
            {
                await _repository.SaveProviderModelConnectionAsync(existing,
                    existing with { DisplayName = name, CustomConnectionJson = customConnection });
            }
            catch (InvalidOperationException)
            {
                await ShowMessageAsync("模型未保存", "配置已变更或无效，请重新打开模型编辑后重试。", null);
                return;
            }
            await AfterSaveAsync();
            return;
        }
        if (existing is not null && string.Equals(existing.DisplayName, name, StringComparison.Ordinal))
            return;
        var saved = existing is null
            ? await _repository.TryAddBailianNativeModelAsync(owner, selected.ModelType, name)
            : await _repository.TryRenameBailianNativeModelAsync(owner.Id, selected.ModelType, name);
        if (!saved)
            await ShowMessageAsync("原生模型未保存", "供应商或模型已变更，请刷新后重试；不会覆盖已存在的记录。", null);
        await AfterSaveAsync();
    }
}

using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _specialApiGrantEditorOpen;

    private async void EditSpecialApiGrants_Click(object sender, RoutedEventArgs e)
    {
        if (_specialApiGrantEditorOpen || sender is not Button { Tag: StoredLocalApiKey selected }) return;
        _specialApiGrantEditorOpen = true;
        try
        {
            var key = (await _repository.LoadAsync()).LocalApiKeys.SingleOrDefault(
                current => string.Equals(current.Id, selected.Id, StringComparison.Ordinal));
            if (key is null) return;

            var setting = SpecialApiModelGrants.SettingKey;
            var original = await _repository.GetAppSettingAsync(setting);
            if (!SpecialApiModelGrants.TryRead(original, out var grants))
            {
                await ShowMessageAsync("无法读取特殊模型权限", "权限配置格式无效，原配置没有修改。", null);
                return;
            }

            var runtime = (Application.Current as App)?.GetEmbeddedGatewayServices()
                ?.GetService<GatewayRuntimeConfiguration>();
            if (runtime is not null && key.Enabled) await runtime.ReloadAsync();
            var existing = grants.Where(grant => string.Equals(grant.LocalKeyId, key.Id, StringComparison.Ordinal)).ToArray();
            var offered = runtime is null || !key.Enabled
                ? []
                : SpecialApiGrantCatalog.List(runtime, key.Id)
                    .Where(candidate => !grants.Any(current => SpecialApiGrantEdit.SameSelector(current, candidate.Grant)))
                    .ToArray();

            var body = new StackPanel { Spacing = 12 };
            body.Children.Add(new TextBlock
            {
                Text = "只授权你明确选择的模型和接口。不会添加新模型，也不会改变此 Key 的普通聊天权限。",
                TextWrapping = TextWrapping.Wrap
            });
            if (existing.Length > 0)
            {
                body.Children.Add(new TextBlock
                {
                    Text = "已保存的调用 ID（可选中复制）：使用对应接口的 ID，不能用显示名称。模型停用或变更后，旧权限不再生效。",
                    TextWrapping = TextWrapping.Wrap
                });
                var savedIds = new TextBlock
                {
                    Text = string.Join("\n", existing.OrderBy(grant => grant.PublicModelId, StringComparer.Ordinal)
                        .ThenBy(grant => grant.Operation, StringComparer.Ordinal)
                        .Select(grant => $"{grant.PublicModelId}  ·  {grant.Operation}")),
                    IsTextSelectionEnabled = true,
                    TextWrapping = TextWrapping.Wrap
                };
                AutomationProperties.SetAutomationId(savedIds, "KeySpecialGrantedModelIds");
                body.Children.Add(new ScrollViewer { MaxHeight = 112, Content = savedIds });
            }
            var choices = new ComboBox { Header = "选择一项操作", HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(choices, "KeySpecialGrantChoice");
            foreach (var candidate in offered)
                choices.Items.Add(CreateSpecialGrantChoice("授权 · " + candidate.Label, candidate.Grant, true));
            foreach (var grant in existing)
                choices.Items.Add(CreateSpecialGrantChoice("撤销 · " + grant.PublicModelId + " · " + grant.Operation, grant, false));
            if (runtime is null || !key.Enabled)
                body.Children.Add(new TextBlock
                {
                    Text = runtime is null ? "启动网关后可新增权限。已保存的权限仍可撤销。" : "此 Key 未启用，只可撤销已有权限。",
                    TextWrapping = TextWrapping.Wrap
                });
            if (choices.Items.Count == 0)
                body.Children.Add(new TextBlock { Text = "暂无可授权或可撤销的模型。", TextWrapping = TextWrapping.Wrap });
            else
                body.Children.Add(choices);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "特殊模型权限",
                Content = body,
                PrimaryButtonText = "确认更改",
                CloseButtonText = "取消",
                IsPrimaryButtonEnabled = false
            };
            choices.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choices.SelectedItem is ComboBoxItem;
            if (await GatewayDialog.ShowAsync(dialog) != ContentDialogResult.Primary ||
                choices.SelectedItem is not ComboBoxItem { Tag: ValueTuple<SpecialApiModelGrant, bool> choice }) return;

            var freshKey = (await _repository.LoadAsync()).LocalApiKeys.SingleOrDefault(
                current => string.Equals(current.Id, key.Id, StringComparison.Ordinal));
            if (freshKey is null) return;
            var (grantToChange, add) = choice;
            if (add)
            {
                if (runtime is null || !freshKey.Enabled || !ReferenceEquals(runtime,
                    (Application.Current as App)?.GetEmbeddedGatewayServices()?.GetService<GatewayRuntimeConfiguration>()))
                {
                    await ShowMessageAsync("无法新增权限", "网关或 Key 状态已变化。请重新打开权限面板。", null);
                    return;
                }
                await runtime.ReloadAsync();
                if (!SpecialApiGrantCatalog.List(runtime, key.Id).Any(row => row.Grant == grantToChange))
                {
                    await ShowMessageAsync("模型已变化", "此模型不再符合授权条件，未保存。", null);
                    return;
                }
            }

            if (!SpecialApiGrantEdit.TryApply(original, key.Id, grantToChange, add, out var updated))
            {
                await ShowMessageAsync("未保存权限", "权限配置未修改。请重新打开面板后重试。", null);
                return;
            }
            if (!await _repository.TrySetAppSettingsAsync(
                new Dictionary<string, string?> { [setting] = original },
                new Dictionary<string, string> { [setting] = updated! }))
            {
                await ShowMessageAsync("权限已变化", "另一处已更改权限。请重新打开面板后重试。", null);
                return;
            }
            await ShowMessageAsync("权限已保存", add ? "此 Key 已获得所选模型和接口的权限。" : "此 Key 的所选模型权限已撤销。", null);
        }
        catch (Exception)
        {
            await ShowMessageAsync("未能更改权限", "请重新打开权限面板核对。", null);
        }
        finally
        {
            _specialApiGrantEditorOpen = false;
        }
    }

    private static ComboBoxItem CreateSpecialGrantChoice(string text, SpecialApiModelGrant grant, bool add)
    {
        var item = new ComboBoxItem
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxLines = 3 },
            Tag = (grant, add)
        };
        AutomationProperties.SetName(item, text);
        return item;
    }
}

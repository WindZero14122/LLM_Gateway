using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private void ApiKeyEnvironment_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (sender is not Button { Tag: StoredLocalApiKey taggedKey })
        {
            return;
        }

        var key = _snapshot?.LocalApiKeys.FirstOrDefault(item => item.Id == taggedKey.Id) ?? taggedKey;
        if (!TryGetRawLocalApiKey(key, out var rawKey))
        {
            await ShowMessageAsync("无法保存到环境变量",
                "无法读取该 Key（可能是旧版创建或加密已失效）。请重新生成一个 Key。", null);
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"保存到环境变量：{key.Name}",
            CloseButtonText = "关闭",
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                Content = CreateLocalKeyEnvironmentContent(rawKey)
            }
        };
        AutomationProperties.SetAutomationId(dialog, "LocalApiKeyEnvironmentDialog");
        await GatewayDialog.ShowAsync(dialog);
    }, nameof(ApiKeyEnvironment_Click), ShowAsyncEventFailure);

    private void ApiKeyCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid cardGrid || double.IsNaN(e.NewSize.Width) || e.NewSize.Width <= 0)
        {
            return;
        }

        var details = cardGrid.FindName("ApiKeyCardDetails") as FrameworkElement;
        var toggle = cardGrid.FindName("ApiKeyToggleSwitch") as FrameworkElement;
        if (details is not null && toggle is not null)
        {
            var stackToggle = e.NewSize.Width < 480;
            var targetDetailsSpan = stackToggle ? 2 : 1;
            var targetToggleRow = stackToggle ? 1 : 0;
            var targetToggleCol = stackToggle ? 0 : 1;
            var targetToggleSpan = stackToggle ? 2 : 1;
            var targetAlignment = stackToggle ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            var targetMargin = stackToggle ? new Thickness(0, 8, 0, 0) : new Thickness(0);

            if (Grid.GetColumnSpan(details) != targetDetailsSpan ||
                Grid.GetRow(toggle) != targetToggleRow ||
                Grid.GetColumn(toggle) != targetToggleCol ||
                Grid.GetColumnSpan(toggle) != targetToggleSpan ||
                toggle.HorizontalAlignment != targetAlignment ||
                toggle.Margin != targetMargin)
            {
                Grid.SetColumnSpan(details, targetDetailsSpan);
                Grid.SetRow(toggle, targetToggleRow);
                Grid.SetColumn(toggle, targetToggleCol);
                Grid.SetColumnSpan(toggle, targetToggleSpan);
                toggle.HorizontalAlignment = targetAlignment;
                toggle.Margin = targetMargin;
            }
        }

        var renameButton = cardGrid.FindName("ApiKeyRenameButton") as FrameworkElement;
        var deleteButton = cardGrid.FindName("ApiKeyDeleteButton") as FrameworkElement;
        if (renameButton is not null && deleteButton is not null)
        {
            var wrapButtons = e.NewSize.Width < 360;
            var targetRow = wrapButtons ? 1 : 0;
            var targetRenameCol = wrapButtons ? 0 : 3;
            var targetDeleteCol = wrapButtons ? 1 : 4;

            if (Grid.GetRow(renameButton) != targetRow ||
                Grid.GetColumn(renameButton) != targetRenameCol ||
                Grid.GetRow(deleteButton) != targetRow ||
                Grid.GetColumn(deleteButton) != targetDeleteCol)
            {
                Grid.SetRow(renameButton, targetRow);
                Grid.SetColumn(renameButton, targetRenameCol);
                Grid.SetRow(deleteButton, targetRow);
                Grid.SetColumn(deleteButton, targetDeleteCol);
            }
        }
    }

    private StackPanel CreateLocalKeyEnvironmentContent(string rawKey)
    {
        var nameBox = new TextBox
        {
            Header = "环境变量名",
            Text = LocalApiKeyEnvironment.DefaultName,
            MaxLength = 64
        };
        AutomationProperties.SetAutomationId(nameBox, "LocalApiKeyEnvironmentVariableName");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var save = new Button { Content = "保存到当前用户" };
        AutomationProperties.SetAutomationId(save, "SaveLocalApiKeyToEnvironmentButton");
        save.Click += (_, _) =>
        {
            try
            {
                var name = LocalApiKeyEnvironment.NormalizeName(nameBox.Text);
                var result = LocalApiKeyEnvironment.Save(name, rawKey,
                    variable => Environment.GetEnvironmentVariable(variable, EnvironmentVariableTarget.User),
                    (variable, value) => Environment.SetEnvironmentVariable(variable, value, EnvironmentVariableTarget.User));
                status.Text = result switch
                {
                    LocalApiKeyEnvironmentResult.Saved => $"已保存到 {name}。重新打开需要使用它的应用或终端。",
                    LocalApiKeyEnvironmentResult.AlreadySaved => $"{name} 已经保存了这把 Key。",
                    LocalApiKeyEnvironmentResult.NameOccupied => "同名变量已有其他值。请换个名称；原值没有覆盖。",
                    LocalApiKeyEnvironmentResult.InvalidVariableName => "变量名请用字母、数字和下划线，以字母开头、以 _API_KEY 结尾。",
                    LocalApiKeyEnvironmentResult.InvalidKey => "只能保存网关生成的 Local API Key。",
                    _ => "无法确认保存成功，请在 Windows 用户环境变量中检查。"
                };
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                status.Text = "Windows 没有允许写入，请检查当前用户的权限。";
            }
        };
        nameBox.TextChanged += (_, _) => status.Text = string.Empty;
        return new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "Windows 会以明文保存到当前用户的环境变量；同一账号下的应用可能读到它。不会写入系统变量，也不会覆盖已有的其他 Key。",
                    TextWrapping = TextWrapping.Wrap
                },
                nameBox,
                save,
                status
            }
        };
    }
}

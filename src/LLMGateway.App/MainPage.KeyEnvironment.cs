using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private Expander CreateLocalKeyEnvironmentPanel(string rawKey, bool expanded = false)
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
        return new Expander
        {
            Header = "保存到环境变量",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = expanded,
            Content = new StackPanel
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
            }
        };
    }
}

using LLMGateway.Server.Mcp;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

internal sealed record McpCredentialDialogViewOptions(
    string FormatComboAutomationId,
    string RevealCheckBoxAutomationId,
    bool IncludeIssuedKeySection,
    string IntroText,
    Action<string> CopySecret,
    Action<Exception> OnActionError);

internal sealed class McpCredentialDialogBinding
{
    private readonly Action<string> _updateSecrets;

    internal McpCredentialDialogBinding(
        StackPanel content,
        McpCredentialDialogState state,
        ComboBox formatComboBox,
        CheckBox revealCheckBox,
        StackPanel codexEntryPanel,
        StackPanel dshEntryPanel,
        TextBlock configurationPreview,
        TextBlock? issuedRawKeyTextBlock,
        Action<string> updateSecrets)
    {
        Content = content;
        State = state;
        FormatComboBox = formatComboBox;
        RevealCheckBox = revealCheckBox;
        CodexEntryPanel = codexEntryPanel;
        DshEntryPanel = dshEntryPanel;
        ConfigurationPreview = configurationPreview;
        IssuedRawKeyTextBlock = issuedRawKeyTextBlock;
        _updateSecrets = updateSecrets;
    }

    public event Action<string>? PrimaryButtonTextChanged;

    public StackPanel Content { get; }
    public McpCredentialDialogState State { get; }
    public ComboBox FormatComboBox { get; }
    public CheckBox RevealCheckBox { get; }
    public StackPanel CodexEntryPanel { get; }
    public StackPanel DshEntryPanel { get; }
    public TextBlock ConfigurationPreview { get; }
    public TextBlock? IssuedRawKeyTextBlock { get; }

    internal void RaisePrimaryButtonTextChanged(string text) => PrimaryButtonTextChanged?.Invoke(text);

    internal void Refresh()
    {
        CodexEntryPanel.Visibility = State.ShowCodexPanel ? Visibility.Visible : Visibility.Collapsed;
        DshEntryPanel.Visibility = State.ShowDshPanel ? Visibility.Visible : Visibility.Collapsed;
        _updateSecrets(State.DisplayedConfigurationText);
        RaisePrimaryButtonTextChanged(State.PrimaryButtonText);
    }
}

internal static class McpCredentialDialogView
{
    public static McpCredentialDialogBinding Create(
        McpCredentialDialogState state,
        McpCredentialDialogViewOptions options)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);

        var content = new StackPanel { Spacing = 10 };
        TextBlock? issuedRawKeyTextBlock = null;

        if (options.IncludeIssuedKeySection)
        {
            content.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Warning,
                Title = "密钥仅显示这一次",
                Message = "关闭窗口后将无法再次查看，请立即复制密钥或配置。"
            });
            content.Children.Add(CreateSectionHeading("项目凭据"));
            issuedRawKeyTextBlock = CreateSecretTextBlock(state.DisplayedRawKey, "McpIssuedRawKeyTextBlock", "项目凭据密钥");
            content.Children.Add(issuedRawKeyTextBlock);
            content.Children.Add(CreateSectionHeading("MCP 客户端配置"));
        }

        content.Children.Add(new TextBlock
        {
            Text = options.IntroText,
            TextWrapping = TextWrapping.Wrap
        });

        var formatCombo = CreateFormatComboBox(options.FormatComboAutomationId, state.SelectedFormat);
        content.Children.Add(formatCombo);

        var (codexPanel, codexAuthTextBlock) = CreateCodexEntryPanel(state, options);
        content.Children.Add(codexPanel);

        var (dshPanel, dshSecretBlocks) = CreateDshEntryPanel(state, options);
        content.Children.Add(dshPanel);

        var reveal = new CheckBox
        {
            Content = McpCredentialDialogPresentation.DefaultRevealLabel,
            IsChecked = state.RevealSecret
        };
        AutomationProperties.SetAutomationId(reveal, options.RevealCheckBoxAutomationId);
        AutomationProperties.SetName(reveal, "显示配置中的密钥");
        content.Children.Add(reveal);

        var preview = CreateSecretTextBlock(state.DisplayedConfigurationText, "McpConfigPreviewTextBlock", "MCP 配置预览");
        content.Children.Add(preview);

        var binding = new McpCredentialDialogBinding(
            content,
            state,
            formatCombo,
            reveal,
            codexPanel,
            dshPanel,
            preview,
            issuedRawKeyTextBlock,
            displayedConfig =>
            {
                if (issuedRawKeyTextBlock is not null)
                    issuedRawKeyTextBlock.Text = state.DisplayedRawKey;
                codexAuthTextBlock.Text = state.DisplayedCodexAuthorizationLine;
                foreach (var (automationId, block) in dshSecretBlocks)
                {
                    var field = state.DshFields.FirstOrDefault(f => f.AutomationId == automationId);
                    if (field is not null)
                        block.Text = field.Value;
                }
                preview.Text = displayedConfig;
            });

        formatCombo.SelectionChanged += (_, _) =>
        {
            state.SelectedFormat = GetSelectedFormat(formatCombo);
            binding.Refresh();
        };

        reveal.Checked += (_, _) =>
        {
            state.RevealSecret = true;
            binding.Refresh();
        };

        reveal.Unchecked += (_, _) =>
        {
            state.RevealSecret = false;
            binding.Refresh();
        };

        binding.Refresh();
        return binding;
    }

    private static (StackPanel Panel, TextBlock AuthTextBlock) CreateCodexEntryPanel(
        McpCredentialDialogState state,
        McpCredentialDialogViewOptions options)
    {
        var panel = new StackPanel { Spacing = 6 };
        AutomationProperties.SetAutomationId(panel, "McpCodexEntryFields");
        panel.Children.Add(CreateSectionHeading("Codex 添加条目"));
        panel.Children.Add(new TextBlock
        {
            Text = McpCredentialDialogPresentation.CodexNavigationHint,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(CreateSecretTextBlock($"名称：{state.CodexEntry.ServerName}", "McpCodexField_Name", "Codex 服务器名称"));
        panel.Children.Add(CreateSecretTextBlock("传输：Streamable HTTP", "McpCodexField_Transport", "Codex 传输方式"));
        panel.Children.Add(CreateSecretTextBlock($"URL：{state.CodexEntry.Url}", "McpCodexField_Url", "Codex 服务器 URL"));
        var authBlock = CreateSecretTextBlock(
            state.DisplayedCodexAuthorizationLine,
            "McpCodexAuthorizationTextBlock",
            "Codex HTTP 标头");
        panel.Children.Add(authBlock);

        var copyAuth = new Button { Content = "复制 Authorization 值" };
        AutomationProperties.SetAutomationId(copyAuth, "McpCodexCopyAuthorizationButton");
        AutomationProperties.SetName(copyAuth, "复制 Codex Authorization 标头值");
        copyAuth.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(() =>
        {
            options.CopySecret(state.AuthorizationHeaderValue);
            return Task.CompletedTask;
        }, "McpCodexCopyAuthorization", options.OnActionError);
        panel.Children.Add(copyAuth);

        panel.Children.Add(new TextBlock
        {
            Text = McpCredentialDialogPresentation.CodexFooterHint,
            TextWrapping = TextWrapping.Wrap
        });
        return (panel, authBlock);
    }

    private static (StackPanel Panel, List<(string AutomationId, TextBlock Block)> SecretBlocks) CreateDshEntryPanel(
        McpCredentialDialogState state,
        McpCredentialDialogViewOptions options)
    {
        var panel = new StackPanel { Spacing = 8 };
        AutomationProperties.SetAutomationId(panel, "McpDshEntryFields");
        panel.Children.Add(CreateSectionHeading("DSH 添加条目"));
        panel.Children.Add(new TextBlock
        {
            Text = state.DshNavigationHint,
            TextWrapping = TextWrapping.Wrap
        });

        var secretBlocks = new List<(string AutomationId, TextBlock Block)>();
        foreach (var field in state.DshFields)
        {
            var fieldContainer = new StackPanel { Spacing = 2 };
            fieldContainer.Children.Add(new TextBlock
            {
                Text = field.Label,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });

            var valueBlock = CreateSecretTextBlock(field.Value, field.AutomationId, field.Label);
            fieldContainer.Children.Add(valueBlock);
            if (field.IsSecret)
                secretBlocks.Add((field.AutomationId, valueBlock));

            if (!string.IsNullOrEmpty(field.Hint))
            {
                fieldContainer.Children.Add(new TextBlock
                {
                    Text = field.Hint,
                    Opacity = 0.72,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            if (field.CopyButtonAutomationId is not null && field.CopyButtonLabel is not null && field.CopyPayload is not null)
            {
                var payload = field.CopyPayload;
                var actionName = field.CopyButtonAutomationId;
                var copyButton = new Button { Content = field.CopyButtonLabel };
                AutomationProperties.SetAutomationId(copyButton, field.CopyButtonAutomationId);
                AutomationProperties.SetName(copyButton, field.CopyButtonLabel);
                copyButton.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(() =>
                {
                    options.CopySecret(payload);
                    return Task.CompletedTask;
                }, actionName, options.OnActionError);
                fieldContainer.Children.Add(copyButton);
            }

            panel.Children.Add(fieldContainer);
        }

        panel.Children.Add(new TextBlock
        {
            Text = state.DshFooterHint,
            TextWrapping = TextWrapping.Wrap
        });
        return (panel, secretBlocks);
    }

    private static ComboBox CreateFormatComboBox(string automationId, McpConnectionFormat selectedFormat)
    {
        var combo = new ComboBox
        {
            Header = "客户端格式",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var selectedIndex = 0;
        for (var i = 0; i < McpCredentialDialogPresentation.FormatOptions.Count; i++)
        {
            var option = McpCredentialDialogPresentation.FormatOptions[i];
            combo.Items.Add(new ComboBoxItem { Content = option.DisplayName, Tag = option.Format });
            if (option.Format == selectedFormat)
                selectedIndex = i;
        }
        combo.SelectedIndex = selectedIndex;
        AutomationProperties.SetAutomationId(combo, automationId);
        AutomationProperties.SetName(combo, "选择客户端的 MCP 配置格式");
        return combo;
    }

    private static McpConnectionFormat GetSelectedFormat(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem { Tag: McpConnectionFormat selected }
            ? selected
            : McpConnectionFormat.CodexToml;

    private static TextBlock CreateSectionHeading(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap
    };

    // Use selectable TextBlock instead of read-only TextBox (WinUI 3 ContentDialog renders only first char in read-only TextBox).
    internal static TextBlock CreateSecretTextBlock(string value, string? automationId = null, string? automationName = null)
    {
        var block = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12
        };
        if (!string.IsNullOrEmpty(automationId))
            AutomationProperties.SetAutomationId(block, automationId);
        if (!string.IsNullOrEmpty(automationName))
            AutomationProperties.SetName(block, automationName);
        return block;
    }
}

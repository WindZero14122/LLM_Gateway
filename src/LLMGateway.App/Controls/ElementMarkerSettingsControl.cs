using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App.Controls;

public sealed class ElementMarkerSettingsControl : UserControl
{
    private readonly ToggleSwitch _toggle = new()
    {
        Header = "界面元素标记",
        IsEnabled = false
    };
    private readonly TextBlock _status = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed
    };
    private readonly Button _retry = new() { Content = "重试", Visibility = Visibility.Collapsed };
    private ElementMarkerSettings? _settings;
    private bool _rendering;

    public ElementMarkerSettingsControl()
    {
        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(_toggle);
        content.Children.Add(new TextBlock
        {
            Text = ElementMarkerInteraction.SettingsDescription,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.72
        });
        content.Children.Add(_status);
        content.Children.Add(_retry);
        Content = content;
        AutomationProperties.SetAutomationId(_toggle, "ElementMarkerEnabledSwitch");
        ToolTipService.SetToolTip(_toggle, ElementMarkerInteraction.SettingsToolTip);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        _toggle.Toggled += Toggle_Toggled;
        _retry.Click += (_, _) =>
        {
            if (_settings is { } settings)
                _ = UiAsyncEventGuard.RunSafeAsync(settings.LoadAsync, "ElementMarkerSettings.RetryLoad");
        };
        Unloaded += (_, _) => Disconnect();
    }

    internal void Connect(ElementMarkerSettings settings)
    {
        Disconnect();
        _settings = settings;
        settings.Changed += Render;
        Render();
    }

    private void Disconnect()
    {
        if (_settings is not { } settings) return;
        settings.Changed -= Render;
        _settings = null;
    }

    private void Toggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_rendering || _settings is not { IsLoaded: true, IsSaving: false } settings) return;
        var enabled = _toggle.IsOn;
        _ = UiAsyncEventGuard.RunSafeAsync(() => settings.SetEnabledAsync(enabled), "ElementMarkerSettings.Change");
    }

    private void Render()
    {
        if (_settings is not { } settings) return;
        _rendering = true;
        try
        {
            _toggle.IsOn = settings.IsEnabled;
            _toggle.IsEnabled = settings.IsLoaded && !settings.IsSaving;
            _retry.Visibility = settings.LoadFailed ? Visibility.Visible : Visibility.Collapsed;
            _status.Text = settings.LoadFailed
                ? "未能读取设置，快捷键已暂停。"
                : settings.SaveFailed
                    ? "未能保存设置，已恢复原状态。请重试。"
                    : string.Empty;
            _status.Visibility = _status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            _rendering = false;
        }
    }
}

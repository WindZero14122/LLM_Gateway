using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _updatingAgentProgressSwitch;

    private async void SettingsAgentProgressSwitch_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || Application.Current is not App app) return;
        var enabled = await app.GetAgentProgressEnabledAsync();
        if (!ReferenceEquals(toggle, SettingsAgentProgressSwitch)) return;
        ApplyAgentProgressSwitchState(toggle, enabled);
    }

    private async void SettingsAgentProgressSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingAgentProgressSwitch || sender is not ToggleSwitch { IsEnabled: true } toggle ||
            Application.Current is not App app) return;

        toggle.IsEnabled = false;
        var requested = toggle.IsOn;
        var enabled = false;
        var message = "";
        try
        {
            enabled = await app.SetAgentProgressEnabledAsync(requested);
            if (requested && !enabled) message = "未能开启本机进度上报。";
        }
        catch
        {
            enabled = await app.GetAgentProgressEnabledAsync();
            message = requested ? "未能保存开启设置，请重试。" :
                "本次运行已停用。设置未能保存，重启后请核对。";
        }

        if (!ReferenceEquals(toggle, SettingsAgentProgressSwitch)) return;
        SettingsAgentProgressStatus.Text = message;
        ApplyAgentProgressSwitchState(toggle, enabled);
    }

    private void ApplyAgentProgressSwitchState(ToggleSwitch toggle, bool enabled)
    {
        _updatingAgentProgressSwitch = true;
        try { toggle.IsOn = enabled; }
        finally
        {
            _updatingAgentProgressSwitch = false;
            toggle.IsEnabled = true;
        }
    }
    private async void SettingsSidebarPanel_Loaded(object sender, RoutedEventArgs e)
    {
        var choices = SettingsSidebarTabChoices;
        if (choices is null || choices.Children.Count != 0) return;
        try
        {
            var raw = await _repository.GetAppSettingAsync(SidebarTabStripLogic.HiddenSettingKey);
            if (!ReferenceEquals(choices, SettingsSidebarTabChoices) || choices.Children.Count != 0) return;
            var hidden = SidebarTabStripLogic.ParseHidden(raw);
            foreach (var tab in SidebarTabStripLogic.DefaultOrder)
            {
                var toggle = new ToggleSwitch
                {
                    Header = SidebarTabStripLogic.GetLabel(tab),
                    HeaderTemplate = (DataTemplate)Resources["SidebarTabChoiceHeaderTemplate"],
                    MinWidth = 0,
                    IsOn = !hidden.Contains(tab),
                    Tag = tab
                };
                AutomationProperties.SetAutomationId(toggle, "SidebarTabEnabled_" + SidebarTabStripLogic.ToId(tab));
                toggle.Toggled += (_, _) =>
                {
                    var any = choices.Children.OfType<ToggleSwitch>().Any(item => item.IsOn);
                    SaveSidebarTabSettingsButton.IsEnabled = any;
                    SidebarTabSettingsStatus.Text = any ? "" : "至少开启一个标签页才能保存。";
                };
                choices.Children.Add(toggle);
            }
            SaveSidebarTabSettingsButton.IsEnabled = true;
        }
        catch (Exception)
        {
            if (ReferenceEquals(choices, SettingsSidebarTabChoices))
                SidebarTabSettingsStatus.Text = "暂时无法读取侧边栏设置，请重新打开设置页后重试。";
        }
    }

    private async void SaveSidebarTabSettings_Click(object sender, RoutedEventArgs e)
    {
        var choices = SettingsSidebarTabChoices;
        var toggles = choices.Children.OfType<ToggleSwitch>().ToArray();
        if (toggles.Length != SidebarTabStripLogic.DefaultOrder.Count || !toggles.Any(item => item.IsOn)) return;
        var hidden = string.Join(",", toggles.Where(item => !item.IsOn)
            .Select(item => SidebarTabStripLogic.ToId((SidebarTab)item.Tag)));
        SaveSidebarTabSettingsButton.IsEnabled = false;
        foreach (var item in toggles) item.IsEnabled = false;
        try
        {
            await _repository.SetAppSettingAsync(SidebarTabStripLogic.HiddenSettingKey, hidden);
            ((App)Application.Current).ApplySidebarTabVisibility(hidden);
            if (ReferenceEquals(choices, SettingsSidebarTabChoices)) SidebarTabSettingsStatus.Text = "侧边栏设置已保存。";
        }
        catch (Exception)
        {
            if (ReferenceEquals(choices, SettingsSidebarTabChoices)) SidebarTabSettingsStatus.Text = "未能保存，请重试。";
        }
        finally
        {
            foreach (var item in toggles) item.IsEnabled = true;
            if (ReferenceEquals(choices, SettingsSidebarTabChoices)) SaveSidebarTabSettingsButton.IsEnabled = true;
        }
    }
}

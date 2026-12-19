using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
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

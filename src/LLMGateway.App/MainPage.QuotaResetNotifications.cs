using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _quotaResetSwitchLoadingOrLoaded;

    private void QuotaResetNotificationSwitch_Loaded(object sender, RoutedEventArgs e) =>
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (_quotaResetSwitchLoadingOrLoaded || sender is not ToggleSwitch toggle || Application.Current is not App app)
                return;

            _quotaResetSwitchLoadingOrLoaded = true;
            if (!await app.EnsureQuotaResetNotificationSettingLoadedAsync())
            {
                _quotaResetSwitchLoadingOrLoaded = false;
                await ShowMessageAsync("读取失败", "无法读取 OpenAI 额度重置提醒设置。", null);
                return;
            }
            toggle.IsOn = Program.QuotaResetNotificationsEnabled;
            toggle.IsEnabled = true;
        }, nameof(QuotaResetNotificationSwitch_Loaded), ShowAsyncEventFailure);

    private void QuotaResetNotificationSwitch_Toggled(object sender, RoutedEventArgs e) =>
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (sender is not ToggleSwitch { IsEnabled: true } toggle) return;
            var requested = toggle.IsOn;
            if (requested == Program.QuotaResetNotificationsEnabled) return;
            toggle.IsEnabled = false;
            try
            {
                await _repository.SetAppSettingAsync(Program.QuotaResetNotificationSettingKey, requested ? "true" : "false");
                Program.QuotaResetNotificationsEnabled = requested;
            }
            catch (Exception exception)
            {
                toggle.IsOn = Program.QuotaResetNotificationsEnabled;
                await ShowMessageAsync("保存失败", "无法保存 OpenAI 额度重置提醒设置，请重试。", exception);
            }
            finally
            {
                toggle.IsEnabled = true;
            }
        }, nameof(QuotaResetNotificationSwitch_Toggled), ShowAsyncEventFailure);
}

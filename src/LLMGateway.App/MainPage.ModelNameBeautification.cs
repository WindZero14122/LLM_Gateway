using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _modelNameBeautificationEnabled;
    private bool _modelNameBeautificationLoaded;
    private bool _modelNameBeautificationSwitchLoading;
    private bool _savingModelNameBeautification;

    private async Task<bool> EnsureModelNameBeautificationLoadedAsync()
    {
        if (_modelNameBeautificationLoaded)
        {
            return _modelNameBeautificationEnabled;
        }

        var value = await _repository.GetAppSettingAsync(ModelNameBeautificationSettings.SettingKey);
        _modelNameBeautificationEnabled = ModelNameBeautificationSettings.Parse(value);
        _modelNameBeautificationLoaded = true;
        return _modelNameBeautificationEnabled;
    }

    private void ModelNameBeautificationSwitch_Loaded(object sender, RoutedEventArgs e) =>
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (_modelNameBeautificationSwitchLoading || sender is not ToggleSwitch toggle)
                return;

            _modelNameBeautificationSwitchLoading = true;
            try
            {
                var enabled = await EnsureModelNameBeautificationLoadedAsync();
                toggle.IsOn = enabled;
                toggle.IsEnabled = true;
            }
            catch (Exception exception)
            {
                toggle.IsEnabled = false;
                await ShowMessageAsync("读取失败", "无法读取模型名称美化设置。", exception);
            }
            finally
            {
                _modelNameBeautificationSwitchLoading = false;
            }
        }, nameof(ModelNameBeautificationSwitch_Loaded), ShowAsyncEventFailure);

    private void ModelNameBeautificationSwitch_Toggled(object sender, RoutedEventArgs e) =>
        _ = UiAsyncEventGuard.RunSafeAsync(async () =>
        {
            if (_savingModelNameBeautification || sender is not ToggleSwitch { IsEnabled: true } toggle)
                return;

            var requested = toggle.IsOn;
            if (_modelNameBeautificationLoaded && requested == _modelNameBeautificationEnabled)
                return;

            _savingModelNameBeautification = true;
            toggle.IsEnabled = false;
            try
            {
                var snapshot = await _repository.LoadAsync();
                var updatedModels = snapshot.ProviderModels
                    .Select(model =>
                    {
                        var nextDisplayName = ModelNameBeautificationSettings.ApplyToggleToExisting(
                            model.DisplayName,
                            model.UpstreamModelId,
                            requested);
                        return string.Equals(nextDisplayName, model.DisplayName, StringComparison.Ordinal)
                            ? null
                            : model with { DisplayName = nextDisplayName };
                    })
                    .Where(static model => model is not null)
                    .Cast<Infrastructure.Persistence.StoredProviderModel>()
                    .ToArray();

                await _repository.SetAppSettingAsync(
                    ModelNameBeautificationSettings.SettingKey,
                    requested ? "true" : "false");

                foreach (var updatedModel in updatedModels)
                {
                    await _repository.UpsertProviderModelAsync(updatedModel);
                }

                _modelNameBeautificationEnabled = requested;
                _modelNameBeautificationLoaded = true;
                await AfterSaveAsync();

                if (ModelNameBeautificationStatus is not null)
                {
                    ModelNameBeautificationStatus.Text = updatedModels.Length == 0
                        ? (requested ? "已开启模型名称美化，当前没有需要调整的显示名称。" : "已关闭模型名称美化，当前没有需要恢复的显示名称。")
                        : (requested
                            ? $"已开启模型名称美化，已更新 {updatedModels.Length} 个模型的显示名称。"
                            : $"已关闭模型名称美化，已恢复 {updatedModels.Length} 个模型的原始显示名称。");
                    ModelNameBeautificationStatus.Visibility = Visibility.Visible;
                }
            }
            catch (Exception exception)
            {
                await ReloadAsync();
                toggle.IsOn = _modelNameBeautificationEnabled;
                await ShowMessageAsync("保存失败", "无法更新模型名称美化设置或模型显示名称，请重试。", exception);
            }
            finally
            {
                toggle.IsEnabled = true;
                _savingModelNameBeautification = false;
            }
        }, nameof(ModelNameBeautificationSwitch_Toggled), ShowAsyncEventFailure);
}

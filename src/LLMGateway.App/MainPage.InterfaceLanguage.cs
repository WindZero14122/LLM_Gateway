using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using LLMGateway.Server.Logging;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    internal InterfaceLanguagePreference LanguagePreference { get; }

    private bool _updatingLanguageSelector;
    private string? _interfaceLanguageError;

    private void InterfaceLanguageSelector_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox selector) return;

        _updatingLanguageSelector = true;
        try
        {
            if (selector.Items.Count == 0)
            {
                foreach (var option in InterfaceLanguage.Options)
                    selector.Items.Add(new ComboBoxItem { Content = option.Name, Tag = option.Id });
            }
        }
        finally { _updatingLanguageSelector = false; }
        RenderInterfaceLanguageSelector();
    }

    private async Task LoadInterfaceLanguageAsync()
    {
        if (LanguagePreference.IsLoaded || LanguagePreference.IsBusy) return;
        _interfaceLanguageError = null;
        try
        {
            var pending = LanguagePreference.LoadAsync();
            RenderInterfaceLanguageSelector();
            await pending;
        }
        catch (Exception exception)
        {
            _interfaceLanguageError = "无法读取界面语言，暂用简体中文。";
            App.WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, nameof(LoadInterfaceLanguageAsync));
        }
        finally { RenderInterfaceLanguageSelector(announceError: true); }
    }

    private void InterfaceLanguageRetry_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(
        LoadInterfaceLanguageAsync, nameof(InterfaceLanguageRetry_Click), ShowAsyncEventFailure);

    private void InterfaceLanguageSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLanguageSelector || !LanguagePreference.IsLoaded || LanguagePreference.IsBusy ||
            sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string id } } || id == LanguagePreference.Current.Id)
            return;

        _ = UiAsyncEventGuard.RunSafeAsync(() => SaveInterfaceLanguageAsync(id),
            nameof(InterfaceLanguageSelector_SelectionChanged), ShowAsyncEventFailure);
    }

    private async Task SaveInterfaceLanguageAsync(string id)
    {
        _interfaceLanguageError = null;
        try
        {
            var pending = LanguagePreference.SaveAsync(id);
            RenderInterfaceLanguageSelector();
            await pending;
        }
        catch (Exception exception)
        {
            _interfaceLanguageError = "无法保存界面语言，已保留原选择。请重试。";
            App.WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, exception, nameof(SaveInterfaceLanguageAsync));
        }
        finally { RenderInterfaceLanguageSelector(announceError: true); }
    }

    private void RenderInterfaceLanguageSelector(bool announceError = false)
    {
        if (InterfaceLanguageSelector is not { } selector || InterfaceLanguageError is not { } error ||
            InterfaceLanguageRetry is not { } retry) return;

        _updatingLanguageSelector = true;
        try
        {
            selector.IsEnabled = LanguagePreference.IsLoaded && !LanguagePreference.IsBusy;
            if (!LanguagePreference.IsBusy)
            {
                selector.SelectedItem = selector.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => Equals(item.Tag, LanguagePreference.Current.Id));
            }
            error.Text = _interfaceLanguageError ?? string.Empty;
            error.Visibility = _interfaceLanguageError is null ? Visibility.Collapsed : Visibility.Visible;
            retry.Visibility = _interfaceLanguageError is not null && !LanguagePreference.IsLoaded
                ? Visibility.Visible : Visibility.Collapsed;
            if (announceError && _interfaceLanguageError is not null && error.IsLoaded)
                RaiseLiveRegionChanged(error);
        }
        finally { _updatingLanguageSelector = false; }
    }
}

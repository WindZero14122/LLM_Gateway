using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace LLMGateway.App;

public sealed partial class SidebarBrowserPage : UserControl
{
    private string? _profilePath;
    private WebView2? _browser;
    private bool _initializing;
    private bool _closed;
    private string _displayedAddress = string.Empty;

    public SidebarBrowserPage() => InitializeComponent();

    internal void Initialize(string profilePath) => _profilePath = profilePath;

    internal void Shutdown()
    {
        _closed = true;
        ReleaseBrowser();
    }

    private void ReleaseBrowser()
    {
        if (_browser is not { } browser) return;
        _browser = null;
        BrowserHost.Children.Remove(browser);
        browser.Close();
        BackButton.IsEnabled = ForwardButton.IsEnabled = ReloadButton.IsEnabled = false;
    }

    private async void Go_Click(object sender, RoutedEventArgs e) => await NavigateAsync();

    private async void AddressBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await NavigateAsync();
    }

    private async Task NavigateAsync()
    {
        if (_initializing || _closed) return;
        if (!SidebarBrowserAddress.TryParse(AddressBox.Text, out var address))
        {
            ShowStatus("请输入有效的 HTTP 或 HTTPS 网址。");
            return;
        }

        _displayedAddress = AddressBox.Text;
        try
        {
            if (_browser is null)
            {
                _initializing = true;
                GoButton.IsEnabled = false;
                ShowStatus("正在启动浏览器…");
                var environment = await CoreWebView2Environment.CreateWithOptionsAsync(
                    null, _profilePath, new CoreWebView2EnvironmentOptions());
                if (_closed) return;
                var browser = new WebView2();
                AutomationProperties.SetName(browser, "网页内容");
                AutomationProperties.SetAutomationId(browser, "SidebarBrowserWebView");
                _browser = browser;
                BrowserHost.Children.Add(browser);
                await browser.EnsureCoreWebView2Async(environment);
                if (_closed) return;

                var core = browser.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.NavigationStarting += NavigationStarting;
                core.FrameNavigationStarting += (_, args) =>
                {
                    if (args.Uri is not ("about:blank" or "about:srcdoc") &&
                        !SidebarBrowserAddress.IsWebAddress(args.Uri)) args.Cancel = true;
                };
                core.NavigationCompleted += NavigationCompleted;
                core.SourceChanged += (_, _) => UpdateAddressAndHistory();
                core.HistoryChanged += (_, _) => UpdateAddressAndHistory();
                core.NewWindowRequested += NewWindowRequested;
                core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                core.ProcessFailed += (_, args) =>
                {
                    if (args.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_browser != browser || _closed) return;
                        ReleaseBrowser();
                        ShowStatus("浏览器已退出。点击打开以重试。");
                    });
                };
            }

            _browser.CoreWebView2.Navigate(address.AbsoluteUri);
        }
        catch (Exception) when (!_closed)
        {
            ReleaseBrowser();
            ShowStatus("无法打开网页。请确认已安装 Microsoft Edge WebView2 Runtime，然后重试。");
        }
        catch (Exception) when (_closed)
        {
            // Closing the window can cancel WebView2 initialization.
        }
        finally
        {
            _initializing = false;
            if (!_closed) GoButton.IsEnabled = true;
        }
    }

    private void NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!SidebarBrowserAddress.IsWebAddress(args.Uri)) args.Cancel = true;
    }

    private void NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (sender != _browser?.CoreWebView2) return;
        UpdateAddressAndHistory();
        if (args.IsSuccess) ShowStatus(null);
        else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            ShowStatus("网页加载失败。请检查网址或网络连接后重试。");
    }

    private void NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (args.IsUserInitiated && SidebarBrowserAddress.IsWebAddress(args.Uri))
            RunBrowserAction(core => core.Navigate(args.Uri));
    }

    private void UpdateAddressAndHistory()
    {
        if (_browser?.CoreWebView2 is not { } core || !SidebarBrowserAddress.IsWebAddress(core.Source)) return;
        if (AddressBox.Text == _displayedAddress || AddressBox.FocusState == FocusState.Unfocused)
            AddressBox.Text = core.Source;
        _displayedAddress = core.Source;
        BackButton.IsEnabled = core.CanGoBack;
        ForwardButton.IsEnabled = core.CanGoForward;
        ReloadButton.IsEnabled = true;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => RunBrowserAction(core => core.GoBack());
    private void Forward_Click(object sender, RoutedEventArgs e) => RunBrowserAction(core => core.GoForward());
    private void Reload_Click(object sender, RoutedEventArgs e) => RunBrowserAction(core => core.Reload());

    private void RunBrowserAction(Action<CoreWebView2> action)
    {
        if (_browser?.CoreWebView2 is not { } core) return;
        try { action(core); }
        catch (Exception) { ShowStatus("浏览器暂时无法完成操作，请重试。"); }
    }

    private void ShowStatus(string? message)
    {
        StatusText.Text = message ?? string.Empty;
        StatusText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }
}

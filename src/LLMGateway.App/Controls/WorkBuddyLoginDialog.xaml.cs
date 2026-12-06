using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace LLMGateway.App.Controls;

public sealed partial class WorkBuddyLoginDialog : ContentDialog
{
    private const string DefaultLoginUrl = "https://copilot.tencent.com/";
    private XamlRoot? _layoutRoot;
    private CoreWebView2? _coreWebView;
    private bool _initializationStarted;
    private bool _closed;

    public string? CapturedRefreshToken { get; private set; }
    public string? CapturedAccessToken { get; private set; }
    public string? CapturedUid { get; private set; }
    public string? CapturedDomain { get; private set; }

    public WorkBuddyLoginDialog()
    {
        InitializeComponent();
        Loaded += WorkBuddyLoginDialog_Loaded;
        Closed += WorkBuddyLoginDialog_Closed;
    }

    private void WorkBuddyLoginDialog_Loaded(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_closed || _initializationStarted) return;
        _initializationStarted = true;
        _layoutRoot = XamlRoot;
        if (_layoutRoot is not null)
        {
            UpdateLayoutForRoot(_layoutRoot);
            _layoutRoot.Changed += LayoutRoot_Changed;
        }

        try
        {
            await LoginWebView.EnsureCoreWebView2Async();
            if (_closed) return;
            _coreWebView = LoginWebView.CoreWebView2;
            _coreWebView.Settings.IsStatusBarEnabled = false;
            _coreWebView.WebResourceResponseReceived += CoreWebView2_WebResourceResponseReceived;
            LoginWebView.NavigationCompleted += LoginWebView_NavigationCompleted;
            LoginWebView.Source = new Uri(DefaultLoginUrl);
        }
        catch (Exception)
        {
            if (_closed) return;
            LoadingRing.IsActive = false;
            ManualRefreshTokenBox.PlaceholderText = "内置浏览器启动失败，请在此手动粘贴 RefreshToken。";
        }
    }, nameof(WorkBuddyLoginDialog_Loaded));

    private void LayoutRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateLayoutForRoot(sender);

    private void UpdateLayoutForRoot(XamlRoot root)
    {
        if (_closed || root.Size.Width <= 0 || root.Size.Height <= 0) return;
        // XamlRoot.Size is already in logical pixels, including the current display scaling.
        DialogLayout.Width = Math.Clamp(root.Size.Width - 72, 0, 1100);
        DialogLayout.Height = Math.Clamp(root.Size.Height - 152, 150, 720);
    }

    private void WorkBuddyLoginDialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        Loaded -= WorkBuddyLoginDialog_Loaded;
        Closed -= WorkBuddyLoginDialog_Closed;
        if (_layoutRoot is not null) _layoutRoot.Changed -= LayoutRoot_Changed;
        _layoutRoot = null;
        if (_coreWebView is not null)
            _coreWebView.WebResourceResponseReceived -= CoreWebView2_WebResourceResponseReceived;
        _coreWebView = null;
        LoginWebView.NavigationCompleted -= LoginWebView_NavigationCompleted;
        ManualRefreshTokenBox.Password = string.Empty;
        LoginWebView.Close();
    }

    private void LoginWebView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        LoadingRing.IsActive = false;
    }

    private void CoreWebView2_WebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_closed) return;
        var uri = e.Request.Uri;
        if (!uri.Contains("auth", StringComparison.OrdinalIgnoreCase) &&
            !uri.Contains("token", StringComparison.OrdinalIgnoreCase) &&
            !uri.Contains("login", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var stream = await e.Response.GetContentAsync();
            if (stream is null) return;

            using var netStream = System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(stream);
            using var reader = new StreamReader(netStream);
            var body = await reader.ReadToEndAsync();
            if (_closed || string.IsNullOrWhiteSpace(body) || !body.Contains("refreshToken", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            JsonElement target = root;

            if (root.TryGetProperty("data", out var dataEl))
            {
                target = dataEl;
            }
            else if (root.TryGetProperty("auth", out var authEl))
            {
                target = authEl;
            }

            if (target.TryGetProperty("refreshToken", out var rtProp) && !string.IsNullOrWhiteSpace(rtProp.GetString()))
            {
                CapturedRefreshToken = rtProp.GetString();
                if (target.TryGetProperty("accessToken", out var atProp))
                {
                    CapturedAccessToken = atProp.GetString();
                }
                if (target.TryGetProperty("uid", out var uidProp))
                {
                    CapturedUid = uidProp.GetString();
                }
                if (target.TryGetProperty("domain", out var domProp))
                {
                    CapturedDomain = domProp.GetString();
                }

                // UI 线程通知关闭对话框
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closed) Hide();
                });
            }
        }
        catch
        {
            // Ignore non-json or unparseable payloads
        }
    }, nameof(CoreWebView2_WebResourceResponseReceived));

    private void ManualRefreshTokenBox_PasswordChanged(object sender, RoutedEventArgs args)
    {
        IsPrimaryButtonEnabled = !_closed &&
            (!string.IsNullOrWhiteSpace(CapturedRefreshToken) || !string.IsNullOrWhiteSpace(ManualRefreshTokenBox.Password));
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(CapturedRefreshToken)) return;
        var manual = ManualRefreshTokenBox.Password.Trim();
        if (manual.Length == 0)
        {
            args.Cancel = true;
            return;
        }

        CapturedRefreshToken = manual;
    }
}

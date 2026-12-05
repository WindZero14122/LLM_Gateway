using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace LLMGateway.App.Controls;

public sealed partial class WorkBuddyLoginDialog : ContentDialog
{
    private const string DefaultLoginUrl = "https://copilot.tencent.com/";

    public string? CapturedRefreshToken { get; private set; }
    public string? CapturedAccessToken { get; private set; }
    public string? CapturedUid { get; private set; }
    public string? CapturedDomain { get; private set; }

    public WorkBuddyLoginDialog()
    {
        InitializeComponent();
        Loaded += WorkBuddyLoginDialog_Loaded;
    }

    private void WorkBuddyLoginDialog_Loaded(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            await LoginWebView.EnsureCoreWebView2Async();
            LoginWebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            LoginWebView.CoreWebView2.WebResourceResponseReceived += CoreWebView2_WebResourceResponseReceived;
            LoginWebView.NavigationCompleted += LoginWebView_NavigationCompleted;
            LoginWebView.Source = new Uri(DefaultLoginUrl);
        }
        catch (Exception ex)
        {
            LoadingRing.IsActive = false;
            ManualRefreshTokenBox.PlaceholderText = $"内置浏览器启动失败（{ex.Message}），请在此手动粘贴 RefreshToken。";
        }
    }, nameof(WorkBuddyLoginDialog_Loaded));

    private void LoginWebView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        LoadingRing.IsActive = false;
    }

    private void CoreWebView2_WebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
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
            if (string.IsNullOrWhiteSpace(body) || !body.Contains("refreshToken", StringComparison.OrdinalIgnoreCase))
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
                    Hide();
                });
            }
        }
        catch
        {
            // Ignore non-json or unparseable payloads
        }
    }, nameof(CoreWebView2_WebResourceResponseReceived));

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(CapturedRefreshToken))
        {
            var manual = ManualRefreshTokenBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(manual))
            {
                CapturedRefreshToken = manual;
            }
        }
    }

    private void ContentDialog_CloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
    }
}

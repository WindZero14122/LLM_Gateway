using System.Diagnostics;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Acp;
using LLMGateway.Core.Usage;
using LLMGateway.Server.Acp;
using Microsoft.AspNetCore.Http;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private bool _acpConfigurationDialogOpen;

    private async Task<IReadOnlyDictionary<string, ModelTestResult>> RunAcpModelTestsAsync(Provider provider, ProviderModel model, IReadOnlyCollection<string> keys)
    {
        var results = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
        var app = (App)Application.Current;
        var adapter = app.GetAcpApiAdapter();
        foreach (var key in keys)
        {
            if (key is not (TestCapabilityKeys.Text or TestCapabilityKeys.Streaming))
            {
                results[key] = ModelTestResult.Inconclusive(key, "ACP 暂不支持此项测试。", TestSource.ProviderInfo);
                continue;
            }
            var streaming = key == TestCapabilityKeys.Streaming;
            var raw = JsonSerializer.Serialize(new { model = model.ModelId, messages = new[] { new { role = "user", content = "Reply with exactly ACP_TEST_OK and nothing else." } }, stream = streaming });
            var context = new DefaultHttpContext();
            await using var output = new System.IO.MemoryStream(); context.Response.Body = output;
            var started = DateTimeOffset.UtcNow; var watch = Stopwatch.StartNew();
            var capture = new AcpExecutionCapture();
            var result = await adapter.ExecuteAsync(context, provider, raw, model.ModelId, model.ModelId, streaming, false, CancellationToken.None, capture);
            var text = "";
            if (result.IsSuccessStatusCode && result.Body is { } body)
            {
                if (streaming)
                {
                    foreach (var line in body.Split('\n').Where(l => l.StartsWith("data: {", StringComparison.Ordinal)))
                    {
                        using var document = JsonDocument.Parse(line[6..]);
                        if (document.RootElement.GetProperty("choices")[0].GetProperty("delta").TryGetProperty("content", out var part)) text += part.GetString();
                    }
                }
                else { using var document = JsonDocument.Parse(body); text = document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? ""; }
            }
            var passed = result.IsSuccessStatusCode && text.Trim() == "ACP_TEST_OK";
            results[key] = passed ? ModelTestResult.Passed(key, "ACP 响应正常。", TestSource.AutoTest, watch.ElapsedMilliseconds, rawRequest: raw, rawResponse: result.Body)
                : ModelTestResult.Inconclusive(key, "ACP 调用失败或返回内容不对。请检查本机登录状态和模型 ID。", TestSource.AutoTest, watch.ElapsedMilliseconds, rawRequest: raw, rawResponse: result.Body);
            try
            {
                var ledger = app.GetEmbeddedGatewayServices()?.GetService<IUsageLedger>();
                if (ledger is null)
                {
                    App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, null);
                    continue;
                }

                await ledger.RecordAsync(new UsageRecord("acp-test-" + Guid.NewGuid().ToString("N"), started, model.ModelId, streaming, result.StatusCode, watch.ElapsedMilliseconds,
                    capture.PromptSent ? [new UsageAttempt(provider.Id, model.Id, model.ModelId, result.StatusCode, result.IsSuccessStatusCode, false, result.Tokens, result.TimeToFirstMeaningfulOutputMilliseconds, watch.ElapsedMilliseconds)] : [],
                    result.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : capture.PromptSent ? LogicalRequestStatus.Failed : LogicalRequestStatus.Rejected));
            }
            catch (Exception exception)
            {
                App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            }
        }
        return results;
    }
    private void AddAcpProvider_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            await ShowAcpConfigurationAsync(null);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
    }, nameof(AddAcpProvider_Click), ShowAsyncEventFailure);

    private void ConfigureAcp_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        try
        {
            await ShowAcpConfigurationAsync(_currentProvider);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
        }
    }, nameof(ConfigureAcp_Click), ShowAsyncEventFailure);

    private async Task ShowAcpConfigurationAsync(StoredProvider? provider, string? newProviderId = null)
    {
        if (_acpConfigurationDialogOpen)
        {
            return;
        }

        _acpConfigurationDialogOpen = true;
        try
        {
            await ShowAcpConfigurationCoreAsync(provider, newProviderId);
        }
        catch (Exception exception)
        {
            App.WriteDiagnosticLog(LLMGateway.Server.Logging.GatewayLogEvent.ApplicationFailure, exception);
            GatewayInfoBar.Severity = InfoBarSeverity.Error;
            GatewayInfoBar.Title = "无法打开 ACP 本机配置";
            GatewayInfoBar.Message = "无法打开 ACP 配置窗口。请重试，或查看应用日志排查。";
            GatewayInfoBar.IsOpen = true;
        }
        finally
        {
            _acpConfigurationDialogOpen = false;
        }
    }

    private async Task ShowAcpConfigurationCoreAsync(StoredProvider? provider, string? newProviderId)
    {
        var store = new AcpAgentConfigurationStore(_dataDirectories);
        AcpAgentOptions current = new();
        string? loadError = null;
        if (provider is not null)
        {
            try { current = store.Load(provider.Id); }
            catch (Exception exception)
            {
                loadError = store.Exists(provider.Id)
                    ? $"读取本机 ACP 配置失败：{exception.Message}"
                    : null;
            }
        }
        var providerId = provider?.Id ?? newProviderId;
        var profileDirectory = providerId is null ? null : System.IO.Path.Combine(store.GetDirectory(providerId), "profile");
        var isAntigravity = string.Equals(providerId, BuiltInProviderCatalog.AntigravityAcpProviderId, StringComparison.OrdinalIgnoreCase);
        current = loadError is null
            ? AcpSetupDefaults.CreateOptionsForProvider(providerId, provider is null ? null : current)
            : current;
        var name = new TextBox { Header = "供应商名称", Text = provider?.Name ?? "Antigravity ACP" };
        var executable = new TextBox { Header = "ACP 可执行文件", Text = current.ExecutablePath, PlaceholderText = "未找到，请浏览选择" };
        var browse = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetAutomationId(browse, "AcpExecutableBrowse");
        AutomationProperties.SetName(browse, "浏览选择 ACP 可执行文件");
        var arguments = new TextBox { Header = "启动参数（JSON 数组）", Text = JsonSerializer.Serialize(current.Arguments) };
        var authentication = new ComboBox
        {
            Header = "登录方式",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var authenticationChoices = AcpSetupDefaults.AuthenticationChoices.ToList();
        var savedAuthentication = AcpSetupDefaults.ResolveAuthenticationChoice(current.AuthenticationMethod);
        if (!authenticationChoices.Contains(savedAuthentication))
        {
            authenticationChoices.Insert(0, savedAuthentication);
        }
        foreach (var choice in authenticationChoices)
        {
            authentication.Items.Add(choice.DisplayName);
        }
        authentication.SelectedIndex = AcpSetupDefaults.IndexOf(savedAuthentication, authenticationChoices);
        var concurrency = new NumberBox { Header = "最大并发（修改后重启网关）", Minimum = 1, Maximum = 20, Value = current.MaxConcurrency };
        var timeout = new NumberBox { Header = "请求超时（秒）", Minimum = 1, Maximum = 1800, Value = current.RequestTimeoutSeconds };
        var detail = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8,
            Text = isAntigravity
                ? "已自动查找本机 ACP CLI。网关使用独立配置目录，与日常 CLI 分开；修改后请保存并在独立目录中登录。"
                : "保存时会自动检测本机 ACP 可执行文件；自定义 Agent 可能需要手动选择文件和启动参数。"
        };
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(0, 0, 0, 8) };
        var executableRow = new Grid { ColumnSpacing = 8 };
        executableRow.ColumnDefinitions.Add(new ColumnDefinition());
        executableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        executableRow.Children.Add(executable);
        Grid.SetColumn(browse, 1);
        executableRow.Children.Add(browse);

        var controls = new List<FrameworkElement> { detail };
        if (loadError is not null)
        {
            var loadErrorText = new TextBlock
            {
                Text = loadError + " 请修复或备份原配置后再保存。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
            };
            AutomationProperties.SetAutomationId(loadErrorText, "AcpConfigurationLoadError");
            controls.Add(loadErrorText);
        }

        controls.Add(authentication);
        for (var index = 0; index < controls.Count; index++)
        {
            AutomationProperties.SetAutomationId(controls[index], "AcpConfiguration" + index);
            panel.Children.Add(controls[index]);
        }
        if (!isAntigravity)
        {
            panel.Children.Add(name);
        }
        var advancedPanel = new StackPanel { Spacing = 12 };
        advancedPanel.Children.Add(executableRow);
        advancedPanel.Children.Add(arguments);
        advancedPanel.Children.Add(concurrency);
        advancedPanel.Children.Add(timeout);
        if (profileDirectory is not null)
        {
            var profilePath = new TextBox
            {
                Header = "独立配置目录（登录时使用 --gemini-dir）",
                Text = profileDirectory,
                IsReadOnly = true
            };
            AutomationProperties.SetAutomationId(profilePath, "AcpIsolatedProfilePath");
            advancedPanel.Children.Add(profilePath);
        }

        var advanced = new Expander
        {
            Header = "高级设置",
            IsExpanded = false,
            Content = advancedPanel
        };
        panel.Children.Add(advanced);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap }; panel.Children.Add(error);
        AutomationProperties.SetAutomationId(executable, "AcpExecutablePath");
        AutomationProperties.SetAutomationId(arguments, "AcpArguments");
        AutomationProperties.SetAutomationId(concurrency, "AcpMaxConcurrency");
        AutomationProperties.SetAutomationId(timeout, "AcpRequestTimeout");
        AutomationProperties.SetAutomationId(error, "AcpConfigurationError");
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "ACP 本机配置", PrimaryButtonText = "保存", SecondaryButtonText = "测试握手", CloseButtonText = "取消",
            Content = new ScrollViewer { MaxHeight = 680, Content = panel }, DefaultButton = ContentDialogButton.Primary };
        browse.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(async () => {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
                var file = await picker.PickSingleFileAsync();
                if (file is not null)
                {
                    executable.Text = file.Path;
                }
            }
            catch (Exception exception)
            {
                error.Text = exception.Message;
            }

        }, "MainPage.Acp.BrowseAgentExecutable", ShowAsyncEventFailure);
        AcpAgentOptions Read() => current with
        {
            ExecutablePath = executable.Text.Trim(),
            Arguments = JsonSerializer.Deserialize<string[]>(arguments.Text) ?? [],
            AuthenticationMethod = authenticationChoices[
                authentication.SelectedIndex is >= 0 and var index && index < authenticationChoices.Count ? index : 0].Value,
            MaxConcurrency = (int)concurrency.Value,
            RequestTimeoutSeconds = (int)timeout.Value,
            UseIsolatedProfile = true
        };
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            Action? completeDeferral = null;
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
            var deferral = args.GetDeferral();
            var deferralCompleted = false;
            completeDeferral = () =>
            {
                if (deferralCompleted) return;
                deferralCompleted = true;
                deferral.Complete();
            };
            if (loadError is not null)
            {
                args.Cancel = true;
                error.Text = loadError + " 请先修复原配置再保存。";
                completeDeferral();
                return;
            }

            var detected = AcpSetupDefaults.FindPreferredExecutable(executable.Text);
            if (detected is not null && !string.Equals(executable.Text, detected, StringComparison.OrdinalIgnoreCase))
            {
                executable.Text = detected;
            }
            try
            {
                var options = Read(); options.Validate();
                if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("请填写供应商名称。");
                var snapshot = await _repository.LoadAsync();
                var providerId = provider?.Id ?? newProviderId ?? "provider-acp-" + Guid.NewGuid().ToString("N");
                var existing = snapshot.Providers.FirstOrDefault(candidate => string.Equals(candidate.Id, providerId, StringComparison.OrdinalIgnoreCase));
                var saved = (provider ?? existing) is { } currentProvider
                    ? currentProvider with { Name = name.Text.Trim() }
                    : new StoredProvider(providerId, name.Text.Trim(), "", "", true, snapshot.Providers.Count * 10, 20, 30, ProviderKind.AcpAgent);
                await AcpConfigurationTransaction.SaveAsync(
                    store,
                    saved.Id,
                    options,
                    () => _repository.UpsertProviderAsync(saved));
            }
            catch (Exception exception)
            {
                args.Cancel = true;
                error.Text = exception is ArgumentException or JsonException or AcpConfigurationTransactionException or AcpConfigurationStorageException
                    ? exception.Message
                    : "无法保存配置。请检查路径和数据目录权限后重试。";
            }
            finally { completeDeferral(); }
            }, "MainPage.Acp.AgentDialogClosing", exception =>
            {
                args.Cancel = true;
                completeDeferral?.Invoke();
                ShowAsyncEventFailure(exception);
            });
        };
        dialog.SecondaryButtonClick += (sender, args) =>
        {
            Action? completeDeferral = null;
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
            args.Cancel = true;
            var deferral = args.GetDeferral();
            var deferralCompleted = false;
            completeDeferral = () =>
            {
                if (deferralCompleted) return;
                deferralCompleted = true;
                deferral.Complete();
            };
            try { error.Text = await ProbeAcpAsync(Read()); }
            catch (Exception) { error.Text = "无法连接 ACP，请检查 CLI 路径和启动参数。"; }
            finally { completeDeferral(); }
            }, "MainPage.Acp.ProbeDialogClosing", exception =>
            {
                args.Cancel = true;
                completeDeferral?.Invoke();
                ShowAsyncEventFailure(exception);
            });
        };
        if (await GatewayDialog.ShowAsync(dialog) == ContentDialogResult.Primary) await AfterSaveAsync();
    }
    private async Task<string> ProbeAcpAsync(AcpAgentOptions options)
    {
        options.Validate();
        var directory = _dataDirectories.GetFilePath(System.IO.Path.Combine("acp", "probe", Guid.NewGuid().ToString("N")));
        System.IO.Directory.CreateDirectory(directory);
        var profile = AcpAgentOptions.ResolveProfileDirectory(directory, options);
        var start = new ProcessStartInfo(options.ExecutablePath) { WorkingDirectory = directory };
        foreach (var arg in options.Arguments) start.ArgumentList.Add(arg);
        foreach (var arg in new[] { "--gemini-dir", profile, "--disable-telemetry", "--include-default-customizations=false" }) start.ArgumentList.Add(arg);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.StartupTimeoutSeconds));
        await using var client = new AcpProcessClient(start);
        var result = await client.RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { }, clientInfo = new { name = "LLMGateway probe", version = "0.73.8" } }, timeout.Token);
        return result.GetProperty("protocolVersion").GetInt32() == 1 ? "ACP v1 连接成功（尚未测试登录和模型）。" : "不支持该 ACP 协议版本。";
    }
}

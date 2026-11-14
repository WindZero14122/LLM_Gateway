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

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private async Task<IReadOnlyDictionary<string, ModelTestResult>> RunAcpModelTestsAsync(Provider provider, ProviderModel model, IReadOnlyCollection<string> keys)
    {
        var results = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
        var adapter = ((App)Application.Current).GetAcpApiAdapter();
        foreach (var key in keys)
        {
            if (key is not (TestCapabilityKeys.Text or TestCapabilityKeys.Streaming))
            {
                results[key] = ModelTestResult.Inconclusive(key, "ACP 文字配置暂不支持此项测试。", TestSource.ProviderInfo);
                continue;
            }
            var streaming = key == TestCapabilityKeys.Streaming;
            var raw = JsonSerializer.Serialize(new { model = model.ModelId, messages = new[] { new { role = "user", content = "Reply with exactly ACP_TEST_OK and nothing else." } }, stream = streaming });
            var context = new DefaultHttpContext();
            await using var output = new System.IO.MemoryStream(); context.Response.Body = output;
            var started = DateTimeOffset.UtcNow; var watch = Stopwatch.StartNew();
            var result = await adapter.ExecuteAsync(context, provider, raw, model.ModelId, model.ModelId, streaming, false, CancellationToken.None);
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
            results[key] = passed ? ModelTestResult.Passed(key, "ACP 正文精确匹配。", TestSource.AutoTest, watch.ElapsedMilliseconds, rawRequest: raw, rawResponse: result.Body)
                : ModelTestResult.Inconclusive(key, "ACP 调用失败或正文不匹配；请检查本机认证和精确模型 ID。", TestSource.AutoTest, watch.ElapsedMilliseconds, rawRequest: raw, rawResponse: result.Body);
            await _usageLedger.RecordAsync(new UsageRecord("acp-test-" + Guid.NewGuid().ToString("N"), started, model.ModelId, streaming, result.StatusCode, watch.ElapsedMilliseconds,
                [new UsageAttempt(provider.Id, model.Id, model.ModelId, result.StatusCode, result.IsSuccessStatusCode, false, result.Tokens, result.TimeToFirstMeaningfulOutputMilliseconds, watch.ElapsedMilliseconds)],
                result.IsSuccessStatusCode ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed));
        }
        return results;
    }
    private async void AddAcpProvider_Click(object sender, RoutedEventArgs e) => await ShowAcpConfigurationAsync(null);
    private async void ConfigureAcp_Click(object sender, RoutedEventArgs e) => await ShowAcpConfigurationAsync(_currentProvider);
    private async Task ShowAcpConfigurationAsync(StoredProvider? provider, string? newProviderId = null)
    {
        var store = new AcpAgentConfigurationStore(_dataDirectories);
        AcpAgentOptions current = new();
        if (provider is not null) { try { current = store.Load(provider.Id); } catch (Exception) { } }
        var name = new TextBox { Header = "供应商名称", Text = provider?.Name ?? "Antigravity ACP" };
        var executable = new TextBox { Header = "官方 CLI 完整路径", Text = current.ExecutablePath, PlaceholderText = @"D:\Tools\agy.exe" };
        var arguments = new TextBox { Header = "启动参数（JSON 数组）", Text = JsonSerializer.Serialize(current.Arguments) };
        var authentication = new ComboBox { Header = "认证方式", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "cached", "gemini-api-key", "agent-platform" }, SelectedItem = current.AuthenticationMethod };
        var concurrency = new NumberBox { Header = "最大并发（修改后重启网关）", Minimum = 1, Maximum = 8, Value = current.MaxConcurrency };
        var timeout = new NumberBox { Header = "请求超时（秒）", Minimum = 1, Maximum = 1800, Value = current.RequestTimeoutSeconds };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "支持文字 Chat / Responses 与流式输出。工具、图片和生成参数尚未开放。角色作为带标签的上下文传递。CLI 使用独立配置；默认 API Key 从网关进程的 GEMINI_API_KEY 环境变量读取。cached 复用 CLI 缓存，可能关联系统密钥环；仅在明确确认登录账号后使用。CLI 自身可能保存会话历史。" };
        var panel = new StackPanel { Spacing = 12 };
        var controls = new FrameworkElement[] { detail, name, executable, arguments, authentication, concurrency, timeout };
        for (var index = 0; index < controls.Length; index++)
        {
            AutomationProperties.SetAutomationId(controls[index], "AcpConfiguration" + index);
            panel.Children.Add(controls[index]);
        }
        if (provider is not null)
            panel.Children.Add(new TextBox { Header = "独立配置目录（登录时使用 --gemini-dir）", Text = System.IO.Path.Combine(store.GetDirectory(provider.Id), "profile"), IsReadOnly = true });
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap }; panel.Children.Add(error);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "ACP 本机配置", PrimaryButtonText = "保存", SecondaryButtonText = "测试握手", CloseButtonText = "取消",
            Content = new ScrollViewer { MaxHeight = 620, Content = panel }, DefaultButton = ContentDialogButton.Primary };
        AcpAgentOptions Read() => current with { ExecutablePath = executable.Text.Trim(), Arguments = JsonSerializer.Deserialize<string[]>(arguments.Text) ?? [],
            AuthenticationMethod = authentication.SelectedItem as string ?? "gemini-api-key", MaxConcurrency = (int)concurrency.Value, RequestTimeoutSeconds = (int)timeout.Value };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var options = Read(); options.Validate();
                if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("请填写供应商名称。");
                var snapshot = await _repository.LoadAsync();
                var providerId = provider?.Id ?? newProviderId ?? "provider-acp-" + Guid.NewGuid().ToString("N");
                var existing = snapshot.Providers.FirstOrDefault(candidate => string.Equals(candidate.Id, providerId, StringComparison.OrdinalIgnoreCase));
                var saved = (provider ?? existing) is { } currentProvider
                    ? currentProvider with { Name = name.Text.Trim() }
                    : new StoredProvider(providerId, name.Text.Trim(), "", "", true, snapshot.Providers.Count * 10, 2, null, ProviderKind.AcpAgent);
                store.Save(saved.Id, options);
                await _repository.UpsertProviderAsync(saved);
            }
            catch (Exception exception) { args.Cancel = true; error.Text = exception is ArgumentException or JsonException ? exception.Message : "本机配置未保存，请检查路径和数据目录。"; }
            finally { deferral.Complete(); }
        };
        dialog.SecondaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try { error.Text = await ProbeAcpAsync(Read()); }
            catch (Exception) { error.Text = "ACP 握手失败，请检查 CLI 路径和参数。此测试不会登录或调用模型。"; }
            finally { deferral.Complete(); }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await AfterSaveAsync();
    }
    private async Task<string> ProbeAcpAsync(AcpAgentOptions options)
    {
        options.Validate();
        var directory = _dataDirectories.GetFilePath(System.IO.Path.Combine("acp", "probe", Guid.NewGuid().ToString("N")));
        System.IO.Directory.CreateDirectory(directory);
        var start = new ProcessStartInfo(options.ExecutablePath) { WorkingDirectory = directory };
        foreach (var arg in options.Arguments) start.ArgumentList.Add(arg);
        foreach (var arg in new[] { "--gemini-dir", directory, "--disable-telemetry", "--include-default-customizations=false" }) start.ArgumentList.Add(arg);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.StartupTimeoutSeconds));
        await using var client = new AcpProcessClient(start);
        var result = await client.RequestAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { }, clientInfo = new { name = "LLMGateway probe", version = "0.73.1" } }, timeout.Token);
        return result.GetProperty("protocolVersion").GetInt32() == 1 ? "ACP v1 握手成功。尚未验证登录、模型推理和工具隔离。" : "该 ACP 协议版本暂不支持。";
    }
}

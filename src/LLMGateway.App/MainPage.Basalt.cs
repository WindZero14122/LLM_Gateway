using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.Basalt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private BasaltProcessManager? GetBasaltManager()
        => (Application.Current as App)?.GetEmbeddedGatewayServices()?.GetService<BasaltProcessManager>();

    private void ConfigureBasalt_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_currentProvider is not { Kind: ProviderKind.Basalt } provider) return;
        if (HasPendingProviderDetails() && !await SaveCurrentProviderDetailsAsync()) return;
        if (GetBasaltManager() is not { } manager)
        {
            await ShowMessageAsync("Basalt", "请先启动网关。", null);
            return;
        }

        var current = await manager.ReadConfigurationAsync(provider.Id);
        var executable = new TextBox { Header = "Basalt 可执行文件", IsReadOnly = true, Text = current?.ExecutablePath ?? "" };
        var advanced = new TextBox
        {
            Header = "Basalt JSON（server / engine / models）", Text = current?.ConfigurationJson ?? BasaltManagedConfiguration.InitialJson,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 150, MaxHeight = 315, MaxLength = 262_144
        };
        var models = new ComboBox { Header = "配置中的模型", HorizontalAlignment = HorizontalAlignment.Stretch };
        var alias = new TextBox { Header = "模型别名", MaxLength = 128 };
        var context = new NumberBox { Header = "上下文上限（token，可留空使用 Basalt 默认值）", Minimum = 1, Maximum = 1048576 };
        var kv = new TextBox { Header = "KV 格式（留空用默认值）", PlaceholderText = "int8、fp16 等" };
        var gpu = new TextBox { Header = "GPU（留空用默认值）", PlaceholderText = "0、0,1 或 all" };
        var vision = new TextBox { Header = "视觉模式（留空用默认值）", PlaceholderText = "off、dynamic、cpu 或 GPU 编号" };
        var running = new NumberBox { Header = "并发槽（留空用默认值）", Minimum = 1, Maximum = 64 };
        var spec = new NumberBox { Header = "推测解码步数（0 关闭，留空用默认值）", Minimum = 0, Maximum = 128 };
        var status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = manager.CanDispatch(provider.Id, provider.BaseUrl) ? "网关托管中" : "尚未启动"
        };
        AutomationProperties.SetAutomationId(status, "BasaltManagedStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(executable, "BasaltExecutable");
        AutomationProperties.SetAutomationId(advanced, "BasaltAdvancedConfiguration");
        AutomationProperties.SetAutomationId(models, "BasaltConfiguredModels");

        Button ButtonFor(string title, string id, Func<Task> action)
        {
            var button = new Button { Content = title };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(action, id, ShowAsyncEventFailure);
            return button;
        }

        async Task<string?> PickAsync(string filter)
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(filter);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
            return (await picker.PickSingleFileAsync())?.Path;
        }

        JsonObject Parse() => JsonNode.Parse(advanced.Text) as JsonObject ?? throw new JsonException("需要 JSON 对象。");
        JsonArray Entries(JsonObject root) => root["models"] as JsonArray ?? throw new JsonException("需要 models 数组。");
        void Report(string text) { status.Text = text; RaiseLiveRegionChanged(status); }
        var json = new JsonSerializerOptions { WriteIndented = true };
        void RefreshModelChoices(int selected)
        {
            models.Items.Clear();
            try
            {
                foreach (var item in Entries(Parse()))
                    models.Items.Add(item?["alias"]?.GetValue<string>() ?? "（未命名）");
                models.SelectedIndex = Math.Clamp(selected, -1, models.Items.Count - 1);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }
        }
        models.SelectionChanged += (_, _) =>
        {
            if (models.SelectedIndex < 0) return;
            try
            {
                var entry = Entries(Parse())[models.SelectedIndex]!.AsObject();
                alias.Text = entry["alias"]?.GetValue<string>() ?? "";
                context.Value = entry["max-context"]?.GetValue<int>() ?? double.NaN;
                kv.Text = entry["kv"]?.ToString() ?? "";
                gpu.Text = entry["gpu"]?.ToString() ?? "";
                vision.Text = entry["vision"]?.ToString() ?? "";
                running.Value = entry["max-running"]?.GetValue<int>() ?? double.NaN;
                spec.Value = entry["spec"]?.GetValue<int>() ?? double.NaN;
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentOutOfRangeException) { }
        };
        advanced.LostFocus += (_, _) => RefreshModelChoices(models.SelectedIndex);
        RefreshModelChoices(0);

        var browse = ButtonFor("选择 basalt.exe", "BasaltPickExecutable", async () =>
        {
            if (await PickAsync(".exe") is { } path) executable.Text = path;
        });
        var add = ButtonFor("添加模型文件", "BasaltPickModel", async () =>
        {
            if (await PickAsync(".basalt") is not { } path) return;
            try
            {
                var root = Parse();
                var rows = Entries(root);
                var stem = new string(Path.GetFileNameWithoutExtension(path).ToLowerInvariant()
                    .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').Take(96).ToArray());
                if (stem.Length == 0) stem = "model";
                var used = rows.Select(row => row?["alias"]?.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var proposed = stem;
                for (var suffix = 2; used.Contains(proposed); suffix++) proposed = stem + "-" + suffix;
                var row = new JsonObject { ["alias"] = proposed, ["model"] = path };
                if (stem.StartsWith("qwen4-35b-a3b", StringComparison.Ordinal))
                {
                    row["kv"] = "int8";
                    row["max-running"] = 1;
                    row["spec"] = 0;
                }
                rows.Add(row);
                advanced.Text = root.ToJsonString(json);
                RefreshModelChoices(rows.Count - 1);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                Report("请先修正高级 JSON，再添加模型。");
            }
        });
        void WriteSelectedModel()
        {
            var selected = models.SelectedIndex;
            if (selected < 0) return;
            var root = Parse();
            var row = Entries(root)[selected]!.AsObject();
            row["alias"] = alias.Text.Trim();
            PutNumber("max-context", context.Value);
            PutNumber("max-running", running.Value);
            PutNumber("spec", spec.Value);
            PutText("kv", kv.Text);
            PutText("gpu", gpu.Text);
            PutText("vision", vision.Text);
            advanced.Text = root.ToJsonString(json);
            RefreshModelChoices(selected);

            void PutText(string name, string value)
            {
                if (string.IsNullOrWhiteSpace(value)) row.Remove(name);
                else row[name] = value.Trim();
            }
            void PutNumber(string name, double value)
            {
                if (double.IsNaN(value)) row.Remove(name);
                else if (!double.IsInteger(value)) throw new ArgumentException("请输入整数模型参数。");
                else row[name] = checked((int)value);
            }
        }
        var update = ButtonFor("写入所选模型", "BasaltUpdateModel", () =>
        {
            try { WriteSelectedModel(); }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or OverflowException)
            {
                Report("请检查模型参数或高级 JSON。");
            }
            return Task.CompletedTask;
        });
        var remove = ButtonFor("从运行配置移除", "BasaltRemoveModel", () =>
        {
            try
            {
                var selected = models.SelectedIndex;
                if (selected < 0) return Task.CompletedTask;
                var root = Parse();
                Entries(root).RemoveAt(selected);
                advanced.Text = root.ToJsonString(json);
                RefreshModelChoices(Math.Max(0, selected - 1));
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
            {
                Report("请检查高级 JSON。");
            }
            return Task.CompletedTask;
        });
        var edits = new StackPanel { Spacing = 9, Children = { executable, browse, add, models, alias, context, gpu, kv, vision, running, spec, update, remove, advanced } };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Basalt 托管配置", PrimaryButtonText = "应用并启动",
            SecondaryButtonText = "停止", CloseButtonText = "关闭",
            Content = new ScrollViewer { MaxHeight = 635, Content = new StackPanel { Spacing = 10, Children = { status, edits } } }
        };
        var busy = false;
        var refresh = false;
        void SetBusy(bool value)
        {
            busy = value;
            edits.IsHitTestVisible = !value;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = !value;
        }

        dialog.PrimaryButtonClick += (dialogSender, args) =>
        {
            args.Cancel = true;
            if (busy) return;
            var deferral = args.GetDeferral();
            SetBusy(true);
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
                try
                {
                    Report("正在校验配置并启动。只做短推理测试，请勿关闭网关。");
                    var available = await manager.ApplyAsync(provider.Id, new BasaltManagedConfiguration(executable.Text, advanced.Text));
                    var snapshot = await _repository.LoadAsync();
                    var existing = snapshot.ProviderModels.Where(m => m.ProviderId == provider.Id).ToArray();
                    var usable = available.Select(m => m.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var missing in existing.Where(m => m.Enabled && !usable.Contains(m.UpstreamModelId)))
                        await _repository.UpsertProviderModelAsync(missing with { Enabled = false });
                    var sort = existing.Length * 10;
                    foreach (var model in available)
                    {
                        var old = existing.FirstOrDefault(m => string.Equals(m.UpstreamModelId, model.Alias, StringComparison.OrdinalIgnoreCase));
                        if (old is not null)
                        {
                            if (model.Context.HasValue && old.ContextWindowTokens != model.Context)
                                await _repository.UpsertProviderModelAsync(old with { ContextWindowTokens = model.Context });
                            continue;
                        }
                        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                            "pm-" + Guid.NewGuid().ToString("N"), provider.Id, model.Alias, model.Alias,
                            "{}", true, sort += 10, ContextWindowTokens: model.Context));
                    }
                    refresh = true;
                    Report($"已启动，短推理通过；已同步 {available.Count} 个模型。");
                }
                catch (ArgumentException exception) { Report(exception.Message); }
                catch (JsonException) { Report("JSON 配置格式无效。"); }
                catch (InvalidOperationException exception) when (exception.Message.StartsWith("Basalt", StringComparison.Ordinal) ||
                    exception.Message.StartsWith("Save and enable", StringComparison.Ordinal)) { Report(exception.Message); }
                catch (Exception) { Report("未能完成应用。请检查端口、模型文件与显存；没有接管任何外部实例。"); }
                finally { SetBusy(false); deferral.Complete(); }
            }, "MainPage.Basalt.Apply", ShowAsyncEventFailure);
        };
        dialog.SecondaryButtonClick += (dialogSender, args) =>
        {
            args.Cancel = true;
            if (busy) return;
            var deferral = args.GetDeferral();
            SetBusy(true);
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
                try { await manager.StopAsync(provider.Id); Report("已停止托管实例。"); }
                catch (InvalidOperationException) { Report("实例仍在处理请求，未停止。"); }
                finally { SetBusy(false); deferral.Complete(); }
            }, "MainPage.Basalt.Stop", ShowAsyncEventFailure);
        };
        dialog.Closing += (_, args) => args.Cancel = busy;
        await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);
        if (refresh) await AfterSaveAsync();
    }, nameof(ConfigureBasalt_Click), ShowAsyncEventFailure);
}

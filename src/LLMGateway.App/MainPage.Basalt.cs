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
        var baselinePath = executable.Text;
        var baselineJson = advanced.Text;
        var loadedJson = advanced.Text;
        var loadedIndex = -1;
        var loading = false;
        var revertingSelection = false;
        var modelFields = new Control[] { alias, context, kv, gpu, vision, running, spec };
        var loadedFields = ReadFields();

        (string Alias, double Context, string Kv, string Gpu, string Vision, double Slots, double Spec) ReadFields()
            => (alias.Text, context.Value, kv.Text, gpu.Text, vision.Text, running.Value, spec.Value);

        bool HasFieldEdits() => loadedIndex >= 0 && !ReadFields().Equals(loadedFields);
        bool HasDraft() => HasFieldEdits() || executable.Text != baselinePath || advanced.Text != baselineJson;

        void LoadFields(int index)
        {
            loading = true;
            try
            {
                var row = index >= 0 ? Entries(Parse())[index] as JsonObject : null;
                alias.Text = ReadString(row?["alias"]);
                context.Value = ReadNumber(row?["max-context"]);
                kv.Text = row?["kv"]?.ToString() ?? "";
                gpu.Text = row?["gpu"]?.ToString() ?? "";
                vision.Text = row?["vision"]?.ToString() ?? "";
                running.Value = ReadNumber(row?["max-running"]);
                spec.Value = ReadNumber(row?["spec"]);
                loadedIndex = row is null ? -1 : index;
                loadedFields = ReadFields();
                foreach (var field in modelFields) field.IsEnabled = loadedIndex >= 0;
                advanced.IsReadOnly = false;
            }
            finally { loading = false; }

            static string ReadString(JsonNode? node)
                => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
            static double ReadNumber(JsonNode? node)
                => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : double.NaN;
        }

        void RefreshModelChoices(int selected)
        {
            revertingSelection = true;
            try
            {
                models.Items.Clear();
                foreach (var item in Entries(Parse()))
                {
                    var name = (item as JsonObject)?["alias"] as JsonValue;
                    models.Items.Add(name is not null && name.TryGetValue<string>(out var text) ? text : "（未命名）");
                }
                models.SelectedIndex = models.Items.Count > 0 ? Math.Clamp(selected, 0, models.Items.Count - 1) : -1;
                LoadFields(models.SelectedIndex);
            }
            catch (JsonException)
            {
                models.Items.Clear();
                LoadFields(-1);
            }
            finally
            {
                loadedJson = advanced.Text;
                revertingSelection = false;
            }
        }

        models.SelectionChanged += (_, _) =>
        {
            if (revertingSelection) return;
            if (HasFieldEdits())
            {
                revertingSelection = true;
                try { models.SelectedIndex = loadedIndex; }
                finally { revertingSelection = false; }
                Report("请先将当前模型参数写入草稿，再切换模型。");
                return;
            }
            LoadFields(models.SelectedIndex);
        };
        void OnFieldsChanged()
        {
            if (!loading) advanced.IsReadOnly = HasFieldEdits();
        }
        alias.TextChanged += (_, _) => OnFieldsChanged();
        kv.TextChanged += (_, _) => OnFieldsChanged();
        gpu.TextChanged += (_, _) => OnFieldsChanged();
        vision.TextChanged += (_, _) => OnFieldsChanged();
        context.ValueChanged += (_, _) => OnFieldsChanged();
        running.ValueChanged += (_, _) => OnFieldsChanged();
        spec.ValueChanged += (_, _) => OnFieldsChanged();
        advanced.LostFocus += (_, _) =>
        {
            if (advanced.Text != loadedJson) RefreshModelChoices(models.SelectedIndex);
        };
        RefreshModelChoices(0);

        var browse = ButtonFor("选择 basalt.exe", "BasaltPickExecutable", async () =>
        {
            if (await PickAsync(".exe") is { } path) executable.Text = path;
        });
        var add = ButtonFor("添加模型文件", "BasaltPickModel", async () =>
        {
            if (!TryStageModel()) return;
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
        bool TryStageModel(bool reportSuccess = false)
        {
            if (!HasFieldEdits()) return true;
            try
            {
                var edited = ReadFields();
                var root = Parse();
                var row = Entries(root)[loadedIndex]!.AsObject();
                if (edited.Alias != loadedFields.Alias) row["alias"] = edited.Alias.Trim();
                if (!edited.Context.Equals(loadedFields.Context)) PutNumber("max-context", edited.Context);
                if (!edited.Slots.Equals(loadedFields.Slots)) PutNumber("max-running", edited.Slots);
                if (!edited.Spec.Equals(loadedFields.Spec)) PutNumber("spec", edited.Spec);
                if (edited.Kv != loadedFields.Kv) PutText("kv", edited.Kv);
                if (edited.Gpu != loadedFields.Gpu) PutText("gpu", edited.Gpu);
                if (edited.Vision != loadedFields.Vision) PutText("vision", edited.Vision);
                advanced.Text = root.ToJsonString(json);
                RefreshModelChoices(loadedIndex);
                if (reportSuccess) Report("已写入草稿。点击「应用并启动」后才会生效。");
                return true;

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
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or OverflowException)
            {
                Report("无法写入草稿，请检查模型参数和高级 JSON。");
                return false;
            }
        }
        var update = ButtonFor("写入模型草稿", "BasaltUpdateModel", () =>
        {
            if (loadedIndex < 0) Report("请先添加或选择一个模型。");
            else if (!HasFieldEdits()) Report("当前模型参数已与草稿一致。");
            else _ = TryStageModel(reportSuccess: true);
            return Task.CompletedTask;
        });
        var remove = ButtonFor("从草稿移除模型", "BasaltRemoveModel", () =>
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
        StackPanel Section(string heading, params UIElement[] children)
        {
            var label = new TextBlock
            {
                Text = heading, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
            };
            var panel = new StackPanel { Spacing = 8, Children = { label } };
            foreach (var child in children) panel.Children.Add(child);
            return panel;
        }

        var controls = new Control[] { executable, browse, add, models, alias, context, gpu, kv, vision, running, spec, update, remove, advanced };
        var advancedSection = new Expander
        {
            Header = "高级 JSON", Content = advanced, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = false
        };
        var hint = new TextBlock
        {
            Text = "更改先保存在此窗口的草稿中，点击「应用并启动」后生效。移除配置不会删除模型文件。",
            TextWrapping = TextWrapping.Wrap
        };
        var progress = new ProgressRing { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var keepEditing = new Button { Content = "继续编辑" };
        var discard = new Button { Content = "放弃草稿并关闭" };
        var closePrompt = new StackPanel
        {
            Spacing = 8, Visibility = Visibility.Collapsed,
            Children =
            {
                new TextBlock { Text = "有尚未应用的更改。要放弃这份草稿吗？", TextWrapping = TextWrapping.Wrap },
                keepEditing, discard
            }
        };
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 18,
                Children =
                {
                    Section("运行状态", status, progress, closePrompt, hint),
                    Section("Basalt 程序", executable, browse),
                    Section("模型", models, add, alias, remove),
                    Section("常用推理参数", context, gpu, kv, vision, running, spec, update),
                    advancedSection
                }
            }
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Basalt 托管配置", PrimaryButtonText = "应用并启动",
            SecondaryButtonText = "停止托管", CloseButtonText = "关闭", Content = scroll
        };
        var busy = false;
        var refresh = false;
        var discardConfirmed = false;
        keepEditing.Click += (_, _) =>
        {
            closePrompt.Visibility = Visibility.Collapsed;
            _ = browse.Focus(FocusState.Programmatic);
        };
        discard.Click += (_, _) =>
        {
            discardConfirmed = true;
            dialog.Hide();
        };
        void SetBusy(bool value)
        {
            busy = value;
            closePrompt.Visibility = Visibility.Collapsed;
            foreach (var control in controls) control.IsEnabled = !value;
            foreach (var field in modelFields) field.IsEnabled = !value && loadedIndex >= 0;
            dialog.IsPrimaryButtonEnabled = dialog.IsCloseButtonEnabled = !value;
            dialog.IsSecondaryButtonEnabled = !value;
            progress.IsActive = value;
            progress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (value) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        SetBusy(false);
        dialog.PrimaryButtonClick += (dialogSender, args) =>
        {
            args.Cancel = true;
            if (busy || !TryStageModel()) return;
            var deferral = args.GetDeferral();
            SetBusy(true);
            _ = UiAsyncEventGuard.RunSafeAsync(async () =>
            {
                var appliedThisRun = false;
                try
                {
                    Report("正在校验配置并启动。只做短推理测试，请勿关闭网关。");
                    var available = await manager.ApplyAsync(provider.Id, new BasaltManagedConfiguration(executable.Text, advanced.Text));
                    appliedThisRun = true;
                    baselinePath = executable.Text;
                    baselineJson = advanced.Text;
                    refresh = true;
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
                    Report($"已启动，短推理通过；已同步 {available.Count} 个模型。");
                }
                catch (ArgumentException exception) { Report(exception.Message); }
                catch (JsonException) { Report("JSON 配置格式无效。"); }
                catch (InvalidOperationException exception) when (exception.Message.StartsWith("Basalt", StringComparison.Ordinal) ||
                    exception.Message.StartsWith("Save and enable", StringComparison.Ordinal)) { Report(exception.Message); }
                catch (Exception)
                {
                    Report(appliedThisRun
                        ? "运行配置已应用，但网关模型列表未同步完成。可再次点击「应用并启动」重试。"
                        : "未能完成应用。请检查端口、模型文件与显存；没有接管任何外部实例。");
                }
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
        dialog.Closing += (dialogSender, args) =>
        {
            args.Cancel = busy || (!discardConfirmed && HasDraft());
            if (busy || !args.Cancel) return;
            closePrompt.Visibility = Visibility.Visible;
            _ = scroll.ChangeView(null, 0, null, disableAnimation: true);
            _ = keepEditing.Focus(FocusState.Programmatic);
        };
        await GatewayDialog.ShowWorkAsync(dialog, XamlRoot, maximumWidth: 580);
        if (refresh) await AfterSaveAsync();
    }, nameof(ConfigureBasalt_Click), ShowAsyncEventFailure);
}

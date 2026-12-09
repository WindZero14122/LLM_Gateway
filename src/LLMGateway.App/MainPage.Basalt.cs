using System.Globalization;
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

public sealed record BasaltModelCardTarget(string ProviderId, string Alias);
public sealed record BasaltPendingModelCard(BasaltModelCardTarget Target, string Detail)
{
    public string Alias => Target.Alias;
    public string AutomationId => "BasaltPendingModel-" + Alias;
    public string RemoveAutomationId => "BasaltRemovePendingModel-" + Alias;
    public string RemoveName => "移除待应用模型 " + Alias;
}

public sealed partial class MainPage
{
    private BasaltProcessManager? GetBasaltManager()
        => (Application.Current as App)?.GetEmbeddedGatewayServices()?.GetService<BasaltProcessManager>();

    private string? _basaltEditorProviderId;
    private bool _basaltEditorBusy;
    private Func<bool>? _basaltHasDraft;
    private Action? _basaltDiscardDraft;
    private Action? _basaltRefreshRuntimeState;
    private Action? _basaltRefreshPendingCards;
    private Func<Task>? _basaltAddModel;
    private Func<string, Task>? _basaltRemoveModel;

    private void ResetBasaltEditor()
    {
        _basaltEditorProviderId = null;
        _basaltHasDraft = null;
        _basaltDiscardDraft = null;
        _basaltRefreshRuntimeState = null;
        _basaltRefreshPendingCards = null;
        BasaltPendingModelCards.ItemsSource = null;
        BasaltPendingModelCards.Visibility = Visibility.Collapsed;
        _basaltAddModel = null;
        _basaltRemoveModel = null;
        BasaltAddModelButton.IsEnabled = false;
        BasaltManagedEditorHost.Content = null;
    }

    private async Task<bool> ResolveBasaltDraftAsync()
    {
        if (_basaltEditorBusy) return false;
        if (_basaltHasDraft?.Invoke() != true) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "放弃 Basalt 草稿？",
            Content = "本次未保存的修改会丢弃。已保存的程序和模型文件不受影响。",
            PrimaryButtonText = "放弃草稿",
            CloseButtonText = "继续编辑",
            DefaultButton = ContentDialogButton.Close
        };
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return false;
        _basaltDiscardDraft?.Invoke();
        return true;
    }

    private void BasaltAddModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_basaltEditorBusy || _basaltAddModel is not { } add) return;
        _ = UiAsyncEventGuard.RunSafeAsync(add, nameof(BasaltAddModelButton_Click), ShowAsyncEventFailure);
    }

    private void BasaltRemovePendingModel_Click(object sender, RoutedEventArgs e)
    {
        if (_basaltEditorBusy || _basaltRemoveModel is not { } remove ||
            sender is not Button { Tag: BasaltModelCardTarget target } ||
            target.ProviderId != _currentProviderId || target.ProviderId != _basaltEditorProviderId) return;
        _ = UiAsyncEventGuard.RunSafeAsync(() => remove(target.Alias), nameof(BasaltRemovePendingModel_Click), ShowAsyncEventFailure);
    }

    private async Task LoadBasaltEditorAsync(StoredProvider provider)
    {
        if (_basaltEditorProviderId == provider.Id) return;
        ResetBasaltEditor();
        if (provider.Kind != ProviderKind.Basalt) return;

        _basaltEditorProviderId = provider.Id;
        var loadingNotice = new TextBlock { Text = "正在读取托管配置…", TextWrapping = TextWrapping.Wrap };
        BasaltManagedEditorHost.Content = loadingNotice;

        // The notice also identifies this load if the user leaves and reopens the same provider.
        bool IsCurrentLoad() => ReferenceEquals(BasaltManagedEditorHost.Content, loadingNotice) && _currentProvider?.Id == provider.Id;

        BasaltManagedConfiguration? current;
        BasaltManagedConfiguration? draft;
        try
        {
            current = await BasaltProcessManager.ReadConfigurationAsync(_dataDirectories, provider.Id);
            draft = await BasaltProcessManager.ReadSetupDraftAsync(_dataDirectories, provider.Id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            if (IsCurrentLoad())
            {
                loadingNotice.Text = "无法读取托管配置。请检查配置文件后，返回供应商列表再打开详情。";
                AutomationProperties.SetLiveSetting(loadingNotice, AutomationLiveSetting.Polite);
                RaiseLiveRegionChanged(loadingNotice);
            }
            return;
        }
        if (!IsCurrentLoad()) return;

        var executable = new TextBox { Header = "Basalt 可执行文件", IsReadOnly = true, Text = (draft ?? current)?.ExecutablePath ?? "" };
        var lastAppliedJson = current?.ConfigurationJson ?? BasaltManagedConfiguration.InitialJson;
        var advanced = new TextBox
        {
            Header = "Basalt JSON（server / engine / models）",
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 150, MaxHeight = 315, MaxLength = 262_144
        };
        // Set Text only after AcceptsReturn is enabled; single-line TextBox truncates multiline JSON.
        var lastSavedJson = draft?.ConfigurationJson ?? lastAppliedJson;
        advanced.Text = lastSavedJson;
        var models = new ComboBox { Header = "配置中的模型", HorizontalAlignment = HorizontalAlignment.Stretch };
        var alias = new TextBox { Header = "模型别名", MaxLength = 128 };
        var context = Choice("上下文上限", [("", "继承默认"), .. ModelContextWindowTiers.Options.Select(
            tier => (tier.TokenCount.ToString(CultureInfo.InvariantCulture), tier.Label.ToUpperInvariant()))]);
        ToolTipService.SetToolTip(context, "长上下文会增加内存占用；如果启动慢或内存不足，可选更低档位。");
        var kv = Choice("KV 格式", ("", "继承默认"), ("fp16", "FP16"), ("int8", "INT8"), ("fp8", "FP8"),
            ("nvfp4", "NVFP4"), ("q4_0", "Q4_0"), ("k8v4", "K8V4"), ("k8v5", "K8V5（实验）"));
        ToolTipService.SetToolTip(kv, "可用格式取决于模型和显卡。");
        var gpu = Choice("GPU", ("", "继承默认"), ("0", "GPU 0"), ("1", "GPU 1"),
            ("0,1", "GPU 0 和 1"), ("all", "所有 GPU"));
        ToolTipService.SetToolTip(gpu, "编号以 Basalt 为准。其他组合可在高级 JSON 中设置。");
        const string visionGpuChoice = "\u0000gpu";
        var vision = Choice("视觉模式", ("", "继承默认"), ("off", "关闭（off）"),
            ("dynamic", "动态（dynamic）"), ("cpu", "CPU"), (visionGpuChoice, "指定 GPU"));
        var visionGpu = new NumberBox
        {
            Header = "视觉 GPU 编号", Minimum = 0, Maximum = int.MaxValue,
            PlaceholderText = "从 0 开始", Visibility = Visibility.Collapsed
        };
        var running = new NumberBox { Header = "并发槽（留空用默认值）", Minimum = 1, Maximum = 64 };
        var spec = new NumberBox { Header = "推测解码步数（0 关闭，留空用默认值）", Minimum = 0, Maximum = 128 };
        var status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = ""
        };
        AutomationProperties.SetAutomationId(status, "BasaltManagedStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(executable, "BasaltExecutable");
        AutomationProperties.SetAutomationId(advanced, "BasaltAdvancedConfiguration");
        AutomationProperties.SetAutomationId(models, "BasaltConfiguredModels");
        AutomationProperties.SetAutomationId(context, "BasaltContextWindow");
        AutomationProperties.SetAutomationId(gpu, "BasaltGpu");
        AutomationProperties.SetAutomationId(kv, "BasaltKvFormat");
        AutomationProperties.SetAutomationId(vision, "BasaltVisionMode");
        AutomationProperties.SetAutomationId(visionGpu, "BasaltVisionGpuIndex");

        static ComboBox Choice(string header, params (string Value, string Label)[] choices)
        {
            var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var item in choices)
                combo.Items.Add(new ComboBoxItem { Content = item.Label, Tag = item.Value });
            combo.SelectedIndex = 0;
            return combo;
        }

        static string ChoiceValue(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        static void SelectChoice(ComboBox box, string value, int knownChoices)
        {
            while (box.Items.Count > knownChoices) box.Items.RemoveAt(box.Items.Count - 1);
            var index = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == value);
            if (index is null)
            {
                index = new ComboBoxItem { Content = "当前自定义值：" + value, Tag = value };
                box.Items.Add(index);
            }
            box.SelectedItem = index;
        }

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
        var modelFields = new Control[] { alias, context, kv, gpu, vision, visionGpu, running, spec };
        var contextChoices = context.Items.Count;
        var gpuChoices = gpu.Items.Count;
        var kvChoices = kv.Items.Count;
        var visionChoices = vision.Items.Count;
        var loadedFields = ReadFields();

        string ReadVisionValue()
        {
            var value = ChoiceValue(vision);
            if (value != visionGpuChoice) return value;
            var index = visionGpu.Value;
            return double.IsInteger(index) && index is >= 0 and <= int.MaxValue
                ? ((int)index).ToString(CultureInfo.InvariantCulture) : visionGpuChoice;
        }

        (string Alias, string Context, string Kv, string Gpu, string Vision, double Slots, double Spec) ReadFields()
            => (alias.Text, ChoiceValue(context), ChoiceValue(kv), ChoiceValue(gpu), ReadVisionValue(), running.Value, spec.Value);

        bool HasFieldEdits() => loadedIndex >= 0 && !ReadFields().Equals(loadedFields);
        bool HasDraft() => HasFieldEdits() || executable.Text != baselinePath || advanced.Text != baselineJson;

        async Task<bool> PersistSetupAsync(bool executableOnly = false, string? replacementJson = null)
        {
            try
            {
                var candidate = new BasaltManagedConfiguration(executable.Text,
                    executableOnly ? lastSavedJson : replacementJson ?? advanced.Text);
                await BasaltProcessManager.SaveSetupDraftAsync(_dataDirectories, provider.Id, candidate);
                baselinePath = candidate.ExecutablePath;
                lastSavedJson = candidate.ConfigurationJson;
                if (replacementJson is not null) advanced.Text = replacementJson;
                if (!executableOnly) baselineJson = advanced.Text;
                RefreshPendingCards();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
            {
                Report("配置未保存，当前选择仍保留在页面。请检查配置和数据目录后再试。");
                return false;
            }
        }

        void LoadFields(int index)
        {
            loading = true;
            try
            {
                var row = index >= 0 ? Entries(Parse())[index] as JsonObject : null;
                alias.Text = ReadString(row?["alias"]);
                var contextValue = row?["max-context"];
                SelectChoice(context, double.IsNaN(ReadNumber(contextValue)) ? ""
                    : ReadNumber(contextValue).ToString(CultureInfo.InvariantCulture), contextChoices);
                SelectChoice(kv, row?["kv"]?.ToString() ?? "", kvChoices);
                SelectChoice(gpu, row?["gpu"]?.ToString() ?? "", gpuChoices);
                var visionValue = row?["vision"]?.ToString() ?? "";
                var hasIndex = int.TryParse(visionValue, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue);
                visionGpu.Value = hasIndex ? indexValue : double.NaN;
                SelectChoice(vision, hasIndex ? visionGpuChoice : visionValue, visionChoices);
                visionGpu.Visibility = hasIndex ? Visibility.Visible : Visibility.Collapsed;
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
                Report("请先保存当前模型参数，再切换模型。");
                return;
            }
            LoadFields(models.SelectedIndex);
        };
        void OnFieldsChanged()
        {
            if (!loading) advanced.IsReadOnly = HasFieldEdits();
        }
        alias.TextChanged += (_, _) => OnFieldsChanged();
        kv.SelectionChanged += (_, _) => OnFieldsChanged();
        gpu.SelectionChanged += (_, _) => OnFieldsChanged();
        vision.SelectionChanged += (_, _) =>
        {
            visionGpu.Visibility = ChoiceValue(vision) == visionGpuChoice ? Visibility.Visible : Visibility.Collapsed;
            OnFieldsChanged();
        };
        visionGpu.ValueChanged += (_, _) => OnFieldsChanged();
        context.SelectionChanged += (_, _) => OnFieldsChanged();
        running.ValueChanged += (_, _) => OnFieldsChanged();
        spec.ValueChanged += (_, _) => OnFieldsChanged();
        advanced.LostFocus += (_, _) =>
        {
            if (advanced.Text != loadedJson) RefreshModelChoices(models.SelectedIndex);
        };
        RefreshModelChoices(0);

        var progress = new ProgressRing { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left };
        Action updateButtons = static () => { };
        var browse = ButtonFor("选择 basalt.exe", "BasaltPickExecutable", async () =>
        {
            await RunEditorActionAsync(async () =>
            {
                if (await PickAsync(".exe") is not { } path) return;
                if (!string.Equals(Path.GetFileName(path), "basalt.exe", StringComparison.OrdinalIgnoreCase))
                {
                    Report("请选择 Basalt 安装目录中的 basalt.exe。");
                    return;
                }
                executable.Text = path;
                if (await PersistSetupAsync(executableOnly: true))
                    Report("Basalt 程序路径已保存。不用先启动即可保留。");
            }, showProgress: false);
        });
        _basaltAddModel = () => RunEditorActionAsync(async () =>
        {
            if (await PickAsync(".basalt") is not { } path) return;
            var recovered = false;
            if (!BasaltManagedConfiguration.TryReadDraft(advanced.Text, out var root))
            {
                if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out root) &&
                    !BasaltManagedConfiguration.TryReadDraft(lastAppliedJson, out root))
                {
                    Report("没有可恢复的有效配置，当前设置和模型文件均未更改。");
                    return;
                }
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "恢复上次的配置并添加模型？",
                    Content = "当前高级配置无法读取。继续会放弃未保存的修改，再把选中的文件加到上次的有效配置中。不会删除模型文件，也不会启动。",
                    PrimaryButtonText = "恢复并添加",
                    CloseButtonText = "保留草稿",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;
                recovered = true;
            }
            try
            {
                if (!recovered)
                {
                    if (!TryStageModel()) return;
                    root = BasaltManagedConfiguration.ReadDraft(advanced.Text);
                }
                if (Entries(root).Count >= 24)
                {
                    Report("最多可配置 24 个模型，请先移除一个模型。");
                    return;
                }
                var filled = BasaltManagedConfiguration.AddDraftModel(root, path);
                advanced.Text = root.ToJsonString(json);
                RefreshModelChoices(Entries(root).Count - 1);
                models.StartBringIntoView();
                if (!await PersistSetupAsync()) return;
                Report(filled
                    ? "模型已保存，并已预填起步参数。准备好后可点击「应用并启动」。"
                    : "模型已保存。准备好后可点击「应用并启动」。");
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
            {
                Report("无法添加模型，当前高级配置未被替换。请检查模型文件和草稿。");
            }
        }, showProgress: false);
        bool TryStageModel()
        {
            if (!HasFieldEdits()) return true;
            try
            {
                var edited = ReadFields();
                var root = Parse();
                var row = Entries(root)[loadedIndex]!.AsObject();
                if (edited.Alias != loadedFields.Alias) row["alias"] = edited.Alias.Trim();
                if (edited.Context != loadedFields.Context)
                {
                    if (edited.Context.Length == 0) row.Remove("max-context");
                    else row["max-context"] = int.Parse(edited.Context, CultureInfo.InvariantCulture);
                }
                if (!edited.Slots.Equals(loadedFields.Slots)) PutNumber("max-running", edited.Slots);
                if (!edited.Spec.Equals(loadedFields.Spec)) PutNumber("spec", edited.Spec);
                if (edited.Kv != loadedFields.Kv) PutText("kv", edited.Kv);
                if (edited.Gpu != loadedFields.Gpu) PutText("gpu", edited.Gpu);
                if (edited.Vision != loadedFields.Vision)
                {
                    if (edited.Vision == visionGpuChoice)
                    {
                        Report("请输入从 0 开始的视觉 GPU 整数编号。");
                        return false;
                    }
                    if (int.TryParse(edited.Vision, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue))
                        row["vision"] = indexValue;
                    else PutText("vision", edited.Vision);
                }
                advanced.Text = root.ToJsonString(json);
                RefreshModelChoices(loadedIndex);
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
        var update = ButtonFor("保存配置", "BasaltUpdateModel", () => RunEditorActionAsync(async () =>
        {
            if (TryStageModel() && await PersistSetupAsync())
                Report("配置已保存，尚未应用到托管实例。");
        }, showProgress: false));
        var fill = ButtonFor("补齐起步参数", "BasaltFillStarterDefaults", () =>
        {
            if (loadedIndex < 0)
            {
                Report("请先添加或选择一个模型。");
                return Task.CompletedTask;
            }
            if (!TryStageModel()) return Task.CompletedTask;
            if (!BasaltManagedConfiguration.TryReadDraft(advanced.Text, out var root))
            {
                Report("当前配置无法读取，未更改参数。");
                return Task.CompletedTask;
            }
            if (!BasaltManagedConfiguration.FillStarterDefaults(root, Entries(root)[loadedIndex]!.AsObject()))
            {
                Report("没有可补齐的参数。已配置的值和 Basalt 默认值保持不变。");
                return Task.CompletedTask;
            }
            advanced.Text = root.ToJsonString(json);
            RefreshModelChoices(loadedIndex);
            Report("已补齐起步参数，原有配置不变。点击「应用并启动」后生效。");
            return Task.CompletedTask;
        });
        _basaltRemoveModel = aliasToRemove => RunEditorActionAsync(async () =>
        {
            if (HasDraft())
            {
                Report("还有未保存的修改。请先保存配置，再移除模型。");
                return;
            }
            if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var root))
            {
                Report("已保存配置无法读取，模型未移除。");
                return;
            }
            var selectedAlias = models.SelectedItem as string;
            if (!BasaltManagedConfiguration.RemoveDraftModel(root, aliasToRemove))
            {
                Report("这个模型已不在保存的配置里。");
                return;
            }
            if (!await PersistSetupAsync(replacementJson: root.ToJsonString(json))) return;
            var selected = 0;
            foreach (var entry in Entries(root))
            {
                if (string.Equals(entry?["alias"]?.GetValue<string>(), selectedAlias, StringComparison.OrdinalIgnoreCase))
                    break;
                selected++;
            }
            RefreshModelChoices(selected);
            Report(GetBasaltManager()?.CanDispatch(provider.Id, provider.BaseUrl) == true
                ? "已移除模型，原文件未删除。重新应用配置后，运行中的实例才会更新。"
                : "已移除模型并保存，原文件未删除。");
        }, showProgress: false);
        var remove = ButtonFor("移除模型", "BasaltRemoveModel", () =>
            models.SelectedItem is string selected && _basaltRemoveModel is { } removeSelected
                ? removeSelected(selected) : Task.CompletedTask);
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

        var hint = new TextBlock
        {
            Text = "程序和模型文件选中即保存。点击「应用并启动」才会运行，不必编辑高级 JSON。",
            TextWrapping = TextWrapping.Wrap
        };
        var advancedSection = new Expander
        {
            Header = "高级 JSON", Content = advanced, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = false
        };
        var apply = ButtonFor("应用并启动", "BasaltApply", () => RunEditorActionAsync(async () =>
        {
            if (!TryStageModel() || !await PersistSetupAsync()) return;
            if (HasPendingProviderDetails() && !await SaveCurrentProviderDetailsAsync())
            {
                Report("请先保存供应商设置，再应用托管配置。");
                return;
            }
            if (GetBasaltManager() is not { } manager)
            {
                Report("请先启动网关。");
                return;
            }
            var appliedThisRun = false;
            try
            {
                Report("正在校验配置并启动。只做短推理测试，请勿关闭网关。");
                var available = await manager.ApplyAsync(provider.Id, new BasaltManagedConfiguration(executable.Text, advanced.Text));
                appliedThisRun = true;
                baselinePath = executable.Text;
                lastAppliedJson = baselineJson = advanced.Text;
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
                await AfterSaveAsync();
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
                    : "配置已保存，但未能启动。请检查端口、模型文件与显存。");
            }
        }));
        apply.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var stop = ButtonFor("停止托管", "BasaltStop", () => RunEditorActionAsync(async () =>
        {
            if (GetBasaltManager() is not { } manager) return;
            try { await manager.StopAsync(provider.Id); Report("已停止托管实例。"); }
            catch (InvalidOperationException) { Report("实例仍在处理请求，未停止。"); }
        }));
        var controls = new Control[] { browse, models, alias, context, gpu, kv, vision, visionGpu, running, spec, update, fill, remove, advanced };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { apply, stop } };
        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Section("运行状态", status, actions, progress, hint),
                Section("Basalt 程序", executable, browse),
                Section("模型草稿", models, alias, remove),
                Section("常用推理参数", context, gpu, kv, vision, visionGpu, running, spec, fill, update),
                advancedSection
            }
        };

        async Task RunEditorActionAsync(Func<Task> action, bool showProgress = true)
        {
            if (_basaltEditorBusy || _basaltEditorProviderId != provider.Id) return;
            _basaltEditorBusy = true;
            progress.IsActive = showProgress;
            progress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
            updateButtons();
            try { await action(); }
            finally
            {
                _basaltEditorBusy = false;
                progress.IsActive = false;
                progress.Visibility = Visibility.Collapsed;
                updateButtons();
            }
        }

        updateButtons = () =>
        {
            var manager = GetBasaltManager();
            foreach (var control in controls) control.IsEnabled = !_basaltEditorBusy;
            foreach (var field in modelFields) field.IsEnabled = !_basaltEditorBusy && loadedIndex >= 0;
            BasaltAddModelButton.IsEnabled = !_basaltEditorBusy;
            BasaltPendingModelCards.IsEnabled = !_basaltEditorBusy;
            remove.IsEnabled = !_basaltEditorBusy && loadedIndex >= 0;
            apply.IsEnabled = !_basaltEditorBusy && manager is not null;
            stop.IsEnabled = !_basaltEditorBusy && manager?.CanDispatch(provider.Id, provider.BaseUrl) == true;
        };

        void RefreshPendingCards()
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var candidates = BasaltManagedConfiguration.ListPendingModels(lastSavedJson, lastAppliedJson,
                ProviderModels.Where(item => item.Source.ProviderId == provider.Id).Select(item => item.Source.UpstreamModelId));
            BasaltPendingModelCards.ItemsSource = candidates.Select(candidate => new BasaltPendingModelCard(
                new BasaltModelCardTarget(provider.Id, candidate.Alias),
                candidate.Context is int limit ? $"{candidate.FileName} · 上下文 {limit:N0}" : candidate.FileName)).ToArray();
            BasaltPendingModelCards.Visibility = candidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void RefreshRuntimeState()
        {
            updateButtons();
            if (!_basaltEditorBusy)
                Report(GetBasaltManager() is not { } manager ? "网关未启动。仍可编辑草稿。" :
                    manager.CanDispatch(provider.Id, provider.BaseUrl) ? "网关托管中" : "尚未启动");
        }

        _basaltHasDraft = HasDraft;
        _basaltDiscardDraft = () =>
        {
            executable.Text = baselinePath;
            advanced.Text = baselineJson;
            RefreshModelChoices(0);
            RefreshRuntimeState();
        };
        _basaltRefreshRuntimeState = RefreshRuntimeState;
        _basaltRefreshPendingCards = RefreshPendingCards;
        BasaltManagedEditorHost.Content = body;
        RefreshPendingCards();
        progress.Visibility = Visibility.Collapsed;
        RefreshRuntimeState();
    }
}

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
public sealed record BasaltPendingModelCard(BasaltModelCardTarget Target, string Detail, BasaltPendingModelChange Change)
{
    public string Alias => Target.Alias;
    public string AutomationId => "BasaltPendingModel-" + Alias;
    public string RemoveAutomationId => "BasaltRemovePendingModel-" + Alias;
    public string RemoveName => "从配置移除模型 " + Alias;
    public Visibility RemoveVisibility => Change == BasaltPendingModelChange.Removed ? Visibility.Collapsed : Visibility.Visible;
    public string StatusText => Change switch
    {
        BasaltPendingModelChange.Modified => "已修改 · 待生效",
        BasaltPendingModelChange.Removed => "待移除",
        _ => "新增 · 待应用"
    };
}

public sealed partial class MainPage
{
    private BasaltProcessManager? GetBasaltManager()
        => (Application.Current as App)?.GetEmbeddedGatewayServices()?.GetService<BasaltProcessManager>();

    private HashSet<string> BasaltRunningAliases(StoredProvider provider)
        => (GetBasaltManager()?.GetRunningModels(provider.Id, provider.BaseUrl) ?? [])
            .Select(model => model.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private bool CanTestBasaltModels(StoredProvider provider)
    {
        var running = BasaltRunningAliases(provider);
        return provider.Enabled && _snapshot?.ProviderModels.Any(model => model.ProviderId == provider.Id &&
            model.Enabled && running.Contains(model.UpstreamModelId)) == true;
    }

    private void RefreshBasaltTestButton()
    {
        if (_currentProvider is not { Kind: ProviderKind.Basalt } provider) return;
        var testable = CanTestBasaltModels(provider);
        if (!Equals(ProviderTestAllModelsButton.Content, "测试中…"))
            ProviderTestAllModelsButton.IsEnabled = testable && !_basaltEditorBusy;
        BasaltTestUnavailableHint.Visibility = testable ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string BasaltApplyErrorMessage(Exception exception) => exception switch
    {
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }
            => "托管端口已被占用。请释放该端口，或用空闲端口新建托管供应商，再重试。",
        JsonException => "高级 JSON 格式无效。请修正后重试。",
        InvalidOperationException { Message: "Save and enable the managed Basalt provider first." }
            => "请保存并启用这个 Basalt 供应商后再重试。",
        InvalidOperationException { Message: "The local Basalt credential is missing." }
            => "托管凭据缺失。请重新保存供应商设置后重试。",
        InvalidOperationException { Message: "Basalt rejected the new settings; the previous instance was restored." }
            => "新配置未生效，上一版实例已恢复。草稿已保留，请检查模型和参数后重试。",
        InvalidOperationException { Message: "Basalt start failed and the previous instance could not be started." }
            => "新旧实例均未能启动。草稿已保留，请检查程序、模型文件与可用内存后重试。",
        UnauthorizedAccessException => "无法访问程序、模型或数据目录。请检查访问权限后重试。",
        OperationCanceledException => "等待 Basalt 就绪超时。请检查模型能否加载；若资源不足，降低上下文后重试。",
        _ => "托管配置未能应用。草稿已保留，请检查程序、模型文件和参数后重试。"
    };

    private readonly HashSet<string> _basaltCatalogSyncPending = new(StringComparer.OrdinalIgnoreCase);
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
        var lastAppliedPath = current?.ExecutablePath ?? "";
        bool SyncPending() => _basaltCatalogSyncPending.Contains(provider.Id);
        var applyFailed = false;
        var pendingCount = 0;
        Action updateButtons = static () => { };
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
        var runtimeStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(runtimeStatus, "BasaltRuntimeState");
        AutomationProperties.SetLiveSetting(runtimeStatus, AutomationLiveSetting.Polite);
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
            if (!loading)
            {
                advanced.IsReadOnly = HasFieldEdits();
                updateButtons();
            }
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
        advanced.TextChanged += (_, _) => { if (!loading) updateButtons(); };
        advanced.LostFocus += (_, _) =>
        {
            if (advanced.Text != loadedJson) RefreshModelChoices(models.SelectedIndex);
        };
        RefreshModelChoices(0);

        var progress = new ProgressRing { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left };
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
        var update = ButtonFor("保存草稿", "BasaltUpdateModel", () => RunEditorActionAsync(async () =>
        {
            if (TryStageModel() && await PersistSetupAsync())
                Report("草稿已保存。运行中的配置没有改变。");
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
                Report("还有未保存的修改。请先保存草稿，再移除模型。");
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
                ? Entries(root).Count == 0
                    ? "草稿已无模型，原文件未删除。请选择「停止托管」，或添加新模型再应用。"
                    : "已从草稿移除模型，原文件未删除。应用更改并重启后才会从运行实例移除。"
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
            Text = "选中文件即保存草稿。改参数后可直接应用，无需先点「保存草稿」。",
            TextWrapping = TextWrapping.Wrap
        };
        var advancedSection = new Expander
        {
            Header = "高级 JSON", Content = advanced, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = false
        };
        async Task SyncCatalogAsync(IReadOnlyList<BasaltManagedModel> available)
        {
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
            _basaltCatalogSyncPending.Remove(provider.Id);
            RefreshPendingCards();
        }

        bool HasLaunchModels() => BasaltManagedConfiguration.TryReadDraft(advanced.Text, out var root) && Entries(root).Count > 0;
        bool HasAppliedChanges() => HasFieldEdits() || executable.Text != lastAppliedPath ||
            !string.Equals(advanced.Text, lastAppliedJson, StringComparison.Ordinal);

        var apply = ButtonFor("应用并启动", "BasaltApply", () => RunEditorActionAsync(async () =>
        {
            if (!TryStageModel()) return;
            if (!HasLaunchModels())
            {
                Report("请添加模型并检查配置，再应用。");
                return;
            }
            if (!await PersistSetupAsync()) return;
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

            if (!File.Exists(executable.Text))
            {
                Report("找不到 Basalt 程序。请重新选择 basalt.exe 后重试。");
                return;
            }
            if (Entries(Parse()).Any(entry => !File.Exists(entry!["model"]!.GetValue<string>())))
            {
                Report("找不到至少一个模型文件。请移除失效的条目并重新添加模型文件后重试。");
                return;
            }

            IReadOnlyList<BasaltManagedModel> available;
            try
            {
                Report("正在校验配置并验证推理，请勿关闭网关。");
                available = await manager.ApplyAsync(provider.Id, new BasaltManagedConfiguration(executable.Text, advanced.Text));
            }
            catch (Exception exception)
            {
                applyFailed = true;
                Report(BasaltApplyErrorMessage(exception));
                return;
            }

            applyFailed = false;
            _basaltCatalogSyncPending.Add(provider.Id);
            lastAppliedPath = executable.Text;
            lastAppliedJson = advanced.Text;
            try
            {
                await SyncCatalogAsync(available);
                Report($"已生效，短推理验证通过；已同步 {available.Count} 个模型。");
            }
            catch (Exception)
            {
                Report("实例已启动，但模型列表未同步。可点「重试同步」，不必重新加载模型。");
            }
        }));
        var retrySync = ButtonFor("重试同步", "BasaltRetrySync", () => RunEditorActionAsync(async () =>
        {
            var active = _currentProvider?.Id == provider.Id ? _currentProvider! : provider;
            var modelsToSync = GetBasaltManager()?.GetRunningModels(active.Id, active.BaseUrl);
            if (!SyncPending() || modelsToSync is not { Count: > 0 })
            {
                Report("没有可同步的运行实例，请先应用并启动。");
                return;
            }

            try
            {
                await SyncCatalogAsync(modelsToSync);
                Report($"模型列表已同步（{modelsToSync.Count} 个），未重新加载模型。");
            }
            catch (Exception)
            {
                Report("实例仍在运行，但模型列表未同步。请稍后重试同步。");
            }
        }));
        apply.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var stop = ButtonFor("停止托管", "BasaltStop", () => RunEditorActionAsync(async () =>
        {
            if (GetBasaltManager() is not { } manager) return;
            try { await manager.StopAsync(provider.Id); Report("已停止托管实例。"); }
            catch (InvalidOperationException) { Report("实例仍在处理请求或暂不可达。请等待请求结束，再试停止托管。"); }
        }));
        var controls = new Control[] { browse, models, alias, context, gpu, kv, vision, visionGpu, running, spec, update, fill, remove, advanced };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { apply, retrySync, stop } };
        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Section("运行状态", runtimeStatus, status, actions, progress, hint),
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

        bool IsManagedRunning()
        {
            var active = _currentProvider?.Id == provider.Id ? _currentProvider! : provider;
            return GetBasaltManager()?.CanDispatch(active.Id, active.BaseUrl) == true;
        }

        updateButtons = () =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var ready = !_basaltEditorBusy;
            var runningNow = IsManagedRunning();
            foreach (var control in controls) control.IsEnabled = ready;
            foreach (var field in modelFields) field.IsEnabled = ready && loadedIndex >= 0;
            BasaltAddModelButton.IsEnabled = ready;
            BasaltPendingModelCards.IsEnabled = ready;
            remove.IsEnabled = ready && loadedIndex >= 0;
            fill.IsEnabled = ready && loadedIndex >= 0;
            update.IsEnabled = ready && HasDraft();
            apply.Content = applyFailed ? "重试应用" : runningNow ? "应用更改并重启" : "应用并启动";
            apply.IsEnabled = ready && GetBasaltManager() is not null && executable.Text.Length > 0 &&
                HasLaunchModels() && (!runningNow || HasAppliedChanges());
            retrySync.Visibility = runningNow && SyncPending() ? Visibility.Visible : Visibility.Collapsed;
            retrySync.IsEnabled = ready;
            stop.IsEnabled = ready && runningNow;
            RefreshBasaltTestButton();
            if (ready) UpdateRuntimeSummary(runningNow);
        };

        void RefreshPendingCards()
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var candidates = BasaltManagedConfiguration.ListPendingModels(lastSavedJson, lastAppliedJson,
                ProviderModels.Where(item => item.Source.ProviderId == provider.Id).Select(item => item.Source.UpstreamModelId));
            pendingCount = candidates.Count;
            BasaltPendingModelCards.ItemsSource = candidates.Select(candidate => new BasaltPendingModelCard(
                new BasaltModelCardTarget(provider.Id, candidate.Alias),
                candidate.Context is int limit ? $"{candidate.FileName} · 上下文 {limit:N0}" : candidate.FileName, candidate.Change)).ToArray();
            BasaltPendingModelCards.Visibility = pendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshBasaltTestButton();
        }

        void UpdateRuntimeSummary(bool runningNow)
        {
            var text = GetBasaltManager() is null ? "网关未启动。可先保存草稿，启动网关后再应用。" :
                runningNow && SyncPending() ? "托管实例已启动，模型列表待同步。" :
                runningNow && HasAppliedChanges() && !HasLaunchModels() ? "网关托管中 · 请停止托管，或补全有效的模型配置再应用。" :
                runningNow && pendingCount > 0 ? $"网关托管中 · {pendingCount} 项模型变更待生效" :
                runningNow && HasAppliedChanges() ? "网关托管中 · 有配置变更待生效" :
                runningNow ? "网关托管中 · 配置已生效" :
                pendingCount > 0 ? $"尚未启动 · {pendingCount} 项模型变更待应用" : "尚未启动";
            if (runtimeStatus.Text == text) return;
            runtimeStatus.Text = text;
            RaiseLiveRegionChanged(runtimeStatus);
        }

        _basaltHasDraft = HasDraft;
        _basaltDiscardDraft = () =>
        {
            executable.Text = baselinePath;
            advanced.Text = baselineJson;
            RefreshModelChoices(0);
            updateButtons();
        };
        _basaltRefreshRuntimeState = () => updateButtons();
        _basaltRefreshPendingCards = RefreshPendingCards;
        BasaltManagedEditorHost.Content = body;
        RefreshPendingCards();
        progress.Visibility = Visibility.Collapsed;
        updateButtons();
    }
}

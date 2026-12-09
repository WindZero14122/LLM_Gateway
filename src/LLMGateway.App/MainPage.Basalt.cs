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
    private Action<string>? _basaltSelectModelForEdit;
    private Func<string?, Task>? _basaltOnActiveModelChanged;
    private Action? _basaltNotifyLockedToggle;

    private void ResetBasaltEditor()
    {
        _basaltEditorProviderId = null;
        _basaltHasDraft = null;
        _basaltDiscardDraft = null;
        _basaltRefreshRuntimeState = null;
        _basaltRefreshPendingCards = null;
        _basaltAddModel = null;
        _basaltRemoveModel = null;
        _basaltSelectModelForEdit = null;
        _basaltOnActiveModelChanged = null;
        _basaltNotifyLockedToggle = null;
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
        var lastAppliedActiveAlias = current?.ActiveModelAlias;
        var activeAlias = draft?.ActiveModelAlias ?? current?.ActiveModelAlias;
        bool SyncPending() => _basaltCatalogSyncPending.Contains(provider.Id);
        var applyFailed = false;
        var pendingCount = 0;
        Action updateButtons = static () => { };
        Action refreshCards = static () => { };
        var advanced = new TextBox
        {
            Header = "Basalt JSON（server / engine / models）",
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 150, MaxHeight = 315, MaxLength = 262_144
        };
        // Set Text only after AcceptsReturn is enabled; single-line TextBox truncates multiline JSON.
        var lastSavedJson = draft?.ConfigurationJson ?? lastAppliedJson;
        advanced.Text = lastSavedJson;
        var currentModelLabel = new TextBlock
        {
            Text = "尚未添加模型，请点击右侧「添加模型文件」",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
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
        AutomationProperties.SetAutomationId(currentModelLabel, "BasaltCurrentModelLabel");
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
        var baselineActiveAlias = activeAlias;
        var loadedJson = advanced.Text;
        var loadedIndex = -1;
        var loadedAlias = "";
        var loading = false;
        var modelFields = new Control[] { alias, context, kv, gpu, vision, visionGpu, running, spec };
        var contextChoices = context.Items.Count;
        var gpuChoices = gpu.Items.Count;
        var kvChoices = kv.Items.Count;
        var visionChoices = vision.Items.Count;
        var loadedFields = ReadFields();
        var pendingAliasRenames = new List<(string OldAlias, string NewAlias)>();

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

        async Task ApplyPendingRenamesToRepositoryAsync()
        {
            if (pendingAliasRenames.Count == 0) return;
            var snapshot = await _repository.LoadAsync();
            var existing = snapshot.ProviderModels.Where(m => m.ProviderId == provider.Id).ToArray();
            var changed = false;
            foreach (var (oldAlias, newAlias) in pendingAliasRenames)
            {
                var target = existing.FirstOrDefault(m => string.Equals(m.UpstreamModelId, oldAlias, StringComparison.OrdinalIgnoreCase));
                if (target is null) continue;
                var nextDisplayName = string.Equals(target.DisplayName, oldAlias, StringComparison.OrdinalIgnoreCase)
                    ? newAlias
                    : target.DisplayName;
                var updated = target with { UpstreamModelId = newAlias, DisplayName = nextDisplayName };
                await _repository.UpsertProviderModelAsync(updated);
                existing = existing.Select(m => m.Id == updated.Id ? updated : m).ToArray();
                changed = true;
            }
            pendingAliasRenames.Clear();
            if (changed) await AfterSaveAsync();
        }

        async Task<bool> PersistSetupAsync(bool executableOnly = false, string? replacementJson = null)
        {
            try
            {
                var candidate = new BasaltManagedConfiguration(executable.Text,
                    executableOnly ? lastSavedJson : replacementJson ?? advanced.Text, activeAlias);
                await BasaltProcessManager.SaveSetupDraftAsync(_dataDirectories, provider.Id, candidate);
                baselinePath = candidate.ExecutablePath;
                lastSavedJson = candidate.ConfigurationJson;
                baselineActiveAlias = activeAlias;
                if (replacementJson is not null) advanced.Text = replacementJson;
                if (!executableOnly) baselineJson = advanced.Text;
                await ApplyPendingRenamesToRepositoryAsync();
                refreshCards();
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
                var entries = Entries(Parse());
                var row = index >= 0 && index < entries.Count ? entries[index] as JsonObject : null;
                loadedAlias = ReadString(row?["alias"]);
                alias.Text = loadedAlias;
                currentModelLabel.Text = row is null
                    ? "尚未添加模型，请点击右侧「添加模型文件」"
                    : $"当前编辑模型：{loadedAlias}";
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
            try
            {
                var count = Entries(Parse()).Count;
                var targetIndex = count > 0 ? Math.Clamp(selected, 0, count - 1) : -1;
                LoadFields(targetIndex);
            }
            catch (JsonException)
            {
                LoadFields(-1);
            }
            finally
            {
                loadedJson = advanced.Text;
            }
        }

        void SelectModelByAlias(string targetAlias)
        {
            try
            {
                var entries = Entries(Parse());
                for (var i = 0; i < entries.Count; i++)
                {
                    if (string.Equals(entries[i]?["alias"]?.GetValue<string>(), targetAlias, StringComparison.OrdinalIgnoreCase))
                    {
                        LoadFields(i);
                        refreshCards();
                        updateButtons();
                        return;
                    }
                }
            }
            catch (JsonException) { }
        }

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
            if (advanced.Text != loadedJson)
            {
                RefreshModelChoices(loadedIndex);
                refreshCards();
            }
        };
        var initialIndex = 0;
        if (!string.IsNullOrWhiteSpace(activeAlias) && BasaltManagedConfiguration.TryReadDraft(advanced.Text, out var initialRoot))
        {
            var initialEntries = Entries(initialRoot);
            for (var i = 0; i < initialEntries.Count; i++)
            {
                if (string.Equals(initialEntries[i]?["alias"]?.GetValue<string>(), activeAlias, StringComparison.OrdinalIgnoreCase))
                {
                    initialIndex = i;
                    break;
                }
            }
        }
        RefreshModelChoices(initialIndex);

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
                var addedEntry = Entries(root)[^1]!.AsObject();
                var addedAlias = addedEntry["alias"]!.GetValue<string>();
                var addedContext = addedEntry["max-context"] is JsonValue cv && cv.TryGetValue<int>(out var ctx) && ctx > 0
                    ? ctx : (int?)null;
                var shouldEnable = string.IsNullOrWhiteSpace(activeAlias) &&
                    !(_snapshot?.ProviderModels.Any(m => m.ProviderId == provider.Id && m.Enabled) ?? false);
                if (shouldEnable) activeAlias = addedAlias;
                advanced.Text = root.ToJsonString(json);
                RefreshModelChoices(Entries(root).Count - 1);
                if (!await PersistSetupAsync()) return;
                var existingModels = (await _repository.LoadAsync()).ProviderModels.Where(m => m.ProviderId == provider.Id).ToArray();
                if (!existingModels.Any(m => string.Equals(m.UpstreamModelId, addedAlias, StringComparison.OrdinalIgnoreCase)))
                {
                    await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                        "pm-" + Guid.NewGuid().ToString("N"), provider.Id, addedAlias, addedAlias,
                        "{}", shouldEnable, existingModels.Length * 10 + 10, ContextWindowTokens: addedContext));
                    await AfterSaveAsync();
                }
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
                var oldAlias = loadedFields.Alias;
                var newAlias = edited.Alias.Trim();
                if (edited.Alias != oldAlias)
                {
                    row["alias"] = newAlias;
                    if (!string.IsNullOrWhiteSpace(oldAlias) && !string.Equals(oldAlias, newAlias, StringComparison.OrdinalIgnoreCase))
                    {
                        pendingAliasRenames.Add((oldAlias, newAlias));
                        if (string.Equals(activeAlias, oldAlias, StringComparison.OrdinalIgnoreCase))
                            activeAlias = newAlias;
                    }
                }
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
            if (GetBasaltManager()?.GetRunningModels(provider.Id, provider.BaseUrl)
                .Any(m => string.Equals(m.Alias, aliasToRemove, StringComparison.OrdinalIgnoreCase)) == true)
            {
                Report("模型正在运行中，请先点击左侧「停止托管」后再移除。");
                await ShowMessageAsync("模型正在运行中", "当前模型正在运行。请先点击左侧「停止托管」关闭当前实例，再移除模型。", null);
                return;
            }
            if (HasFieldEdits())
            {
                Report("还有未保存的修改。请先保存草稿，再移除模型。");
                return;
            }
            if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var root))
            {
                Report("已保存配置无法读取，模型未移除。");
                return;
            }
            var existingModel = _snapshot?.ProviderModels.FirstOrDefault(m =>
                m.ProviderId == provider.Id && string.Equals(m.UpstreamModelId, aliasToRemove, StringComparison.OrdinalIgnoreCase));
            if (!await ConfirmDeleteAsync($"移除模型“{existingModel?.DisplayName ?? aliasToRemove}”？",
                "仅从 Basalt 配置和网关模型列表中移除，不会删除磁盘上的 .basalt 文件。"))
            {
                return;
            }
            var previousAlias = loadedAlias;
            if (!BasaltManagedConfiguration.RemoveDraftModel(root, aliasToRemove))
            {
                if (existingModel is not null)
                {
                    await _repository.DeleteProviderModelAsync(existingModel.Id);
                    await AfterSaveAsync();
                }
                Report("已移除模型并保存，原文件未删除。");
                return;
            }
            if (string.Equals(activeAlias, aliasToRemove, StringComparison.OrdinalIgnoreCase))
                activeAlias = null;
            if (!await PersistSetupAsync(replacementJson: root.ToJsonString(json))) return;
            if (existingModel is not null)
            {
                await _repository.DeleteProviderModelAsync(existingModel.Id);
                await AfterSaveAsync();
            }
            var selected = 0;
            if (!string.Equals(previousAlias, aliasToRemove, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var entry in Entries(root))
                {
                    if (string.Equals(entry?["alias"]?.GetValue<string>(), previousAlias, StringComparison.OrdinalIgnoreCase))
                        break;
                    selected++;
                }
            }
            RefreshModelChoices(selected);
            Report("已移除模型并保存，原文件未删除。");
        }, showProgress: false);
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
                    if (!old.Enabled || (model.Context.HasValue && old.ContextWindowTokens != model.Context))
                        await _repository.UpsertProviderModelAsync(old with
                        {
                            Enabled = true,
                            ContextWindowTokens = model.Context ?? old.ContextWindowTokens
                        });
                    continue;
                }
                await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                    "pm-" + Guid.NewGuid().ToString("N"), provider.Id, model.Alias, model.Alias,
                    "{}", true, sort += 10, ContextWindowTokens: model.Context));
            }
            await AfterSaveAsync();
            _basaltCatalogSyncPending.Remove(provider.Id);
            refreshCards();
        }

        bool HasLaunchModels() => BasaltManagedConfiguration.TryReadDraft(advanced.Text, out var root) && Entries(root).Count > 0;
        bool HasActiveLaunchModel() => !string.IsNullOrWhiteSpace(activeAlias) &&
            BasaltManagedConfiguration.TryReadDraft(advanced.Text, out var root) &&
            Entries(root).Any(entry => string.Equals(entry?["alias"]?.GetValue<string>(), activeAlias, StringComparison.OrdinalIgnoreCase));
        bool HasAppliedChanges() => HasFieldEdits() || executable.Text != lastAppliedPath ||
            !string.Equals(activeAlias, lastAppliedActiveAlias, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(advanced.Text, lastAppliedJson, StringComparison.Ordinal);

        var apply = ButtonFor("应用并启动", "BasaltApply", () => RunEditorActionAsync(async () =>
        {
            if (!TryStageModel()) return;
            if (!HasLaunchModels())
            {
                Report("请先点击右侧「添加模型文件」添加模型，再应用。");
                return;
            }
            if (!HasActiveLaunchModel())
            {
                Report("请先在右侧开启一个要使用的模型。");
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
            var activeModelEntry = Entries(Parse())
                .OfType<JsonObject>()
                .FirstOrDefault(entry => string.Equals(entry["alias"]?.GetValue<string>(), activeAlias, StringComparison.OrdinalIgnoreCase));
            var activeModelPath = activeModelEntry?["model"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(activeModelPath) || !File.Exists(activeModelPath))
            {
                Report("找不到当前启用模型的 .basalt 文件。请移除失效的条目并重新添加模型文件后重试。");
                return;
            }

            IReadOnlyList<BasaltManagedModel> available;
            try
            {
                Report("正在校验配置并验证推理，请勿关闭网关。");
                available = await manager.ApplyAsync(provider.Id, new BasaltManagedConfiguration(executable.Text, advanced.Text, activeAlias));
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
            lastAppliedActiveAlias = activeAlias;
            try
            {
                await SyncCatalogAsync(available);
                Report($"已生效，短推理验证通过；当前模型 {activeAlias}。");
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
        var controls = new Control[] { browse, alias, context, gpu, kv, vision, visionGpu, running, spec, update, fill, advanced };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { apply, retrySync, stop } };
        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Section("运行状态", runtimeStatus, status, actions, progress, hint),
                Section("Basalt 程序", executable, browse),
                Section("模型草稿", currentModelLabel, alias),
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

        refreshCards = () =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var active = _currentProvider?.Id == provider.Id ? _currentProvider! : provider;
            var runningNow = IsManagedRunning();
            var runningAliases = BasaltRunningAliases(active);
            var savedMap = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            if (BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var savedRoot))
            {
                foreach (var entry in Entries(savedRoot).OfType<JsonObject>())
                {
                    var key = entry["alias"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(key)) savedMap[key] = entry;
                }
            }
            var appliedMap = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            if (BasaltManagedConfiguration.TryReadDraft(lastAppliedJson, out var appliedRoot))
            {
                foreach (var entry in Entries(appliedRoot).OfType<JsonObject>())
                {
                    var key = entry["alias"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(key)) appliedMap[key] = entry;
                }
            }

            var pendingItems = 0;
            foreach (var card in ProviderModels.Where(item => item.Source.ProviderId == provider.Id))
            {
                var aliasKey = card.Source.UpstreamModelId;
                var isModelRunning = runningNow && runningAliases.Contains(aliasKey);
                savedMap.TryGetValue(aliasKey, out var savedEntry);
                appliedMap.TryGetValue(aliasKey, out var appliedEntry);

                BasaltPendingModelChange? change = null;
                if (savedEntry is null)
                    change = BasaltPendingModelChange.Removed;
                else if (appliedEntry is null)
                    change = BasaltPendingModelChange.Added;
                else if (!JsonNode.DeepEquals(savedEntry, appliedEntry))
                    change = BasaltPendingModelChange.Modified;

                if (change is not null) pendingItems++;

                var fileName = savedEntry?["model"] is JsonValue mv && mv.TryGetValue<string>(out var filePath)
                    ? Path.GetFileName(filePath)
                    : appliedEntry?["model"] is JsonValue amv && amv.TryGetValue<string>(out var appliedPath)
                        ? Path.GetFileName(appliedPath)
                        : null;
                var draftContext = savedEntry?["max-context"] is JsonValue cv && cv.TryGetValue<int>(out var ctx) && ctx > 0
                    ? ctx
                    : (int?)null;
                var isSelectedForEdit = !string.IsNullOrWhiteSpace(loadedAlias) &&
                    string.Equals(aliasKey, loadedAlias, StringComparison.OrdinalIgnoreCase);

                card.ApplyBasaltState(runningNow, isModelRunning, change, fileName, draftContext, isSelectedForEdit);
            }

            pendingCount = pendingItems;
            RefreshBasaltTestButton();
        };

        updateButtons = () =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var ready = !_basaltEditorBusy;
            var runningNow = IsManagedRunning();
            foreach (var control in controls) control.IsEnabled = ready;
            foreach (var field in modelFields) field.IsEnabled = ready && loadedIndex >= 0;
            BasaltAddModelButton.IsEnabled = ready;
            fill.IsEnabled = ready && loadedIndex >= 0;
            update.IsEnabled = ready && HasDraft();
            apply.Content = applyFailed ? "重试应用" : runningNow ? "应用更改并重启" : "应用并启动";
            apply.IsEnabled = ready && GetBasaltManager() is not null && executable.Text.Length > 0 &&
                HasLaunchModels() && HasActiveLaunchModel() && (!runningNow || HasAppliedChanges());
            retrySync.Visibility = runningNow && SyncPending() ? Visibility.Visible : Visibility.Collapsed;
            retrySync.IsEnabled = ready;
            stop.IsEnabled = ready && runningNow;
            refreshCards();
            if (ready) UpdateRuntimeSummary(runningNow);
        };

        void UpdateRuntimeSummary(bool runningNow)
        {
            var text = GetBasaltManager() is null ? "网关未启动。可先保存草稿，启动网关后再应用。" :
                runningNow && SyncPending() ? "托管实例已启动，模型列表待同步。" :
                runningNow && HasAppliedChanges() && !HasLaunchModels() ? "网关托管中 · 请停止托管，或补全有效的模型配置再应用。" :
                !HasLaunchModels() ? "尚未启动 · 请点击右侧「添加模型文件」" :
                !HasActiveLaunchModel() ? (runningNow ? "网关托管中 · 请在右侧开启一个要使用的模型" : "尚未启动 · 请在右侧开启一个要使用的模型") :
                runningNow && pendingCount > 0 ? $"网关托管中 · 当前模型 {lastAppliedActiveAlias ?? activeAlias} · 有配置变更待生效" :
                runningNow && HasAppliedChanges() ? "网关托管中 · 有配置变更待生效" :
                runningNow ? $"网关托管中 · 当前模型 {lastAppliedActiveAlias ?? activeAlias}" :
                pendingCount > 0 ? $"尚未启动 · 已选择模型 {activeAlias}" : $"尚未启动 · 已选择模型 {activeAlias}";
            if (runtimeStatus.Text == text) return;
            runtimeStatus.Text = text;
            RaiseLiveRegionChanged(runtimeStatus);
        }

        _basaltHasDraft = HasDraft;
        _basaltDiscardDraft = () =>
        {
            executable.Text = baselinePath;
            advanced.Text = baselineJson;
            activeAlias = baselineActiveAlias;
            pendingAliasRenames.Clear();
            RefreshModelChoices(0);
            updateButtons();
        };
        _basaltRefreshRuntimeState = () => updateButtons();
        _basaltRefreshPendingCards = refreshCards;
        _basaltSelectModelForEdit = targetAlias =>
        {
            if (_basaltEditorBusy || _basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            if (string.Equals(targetAlias, loadedAlias, StringComparison.OrdinalIgnoreCase)) return;
            if (HasFieldEdits())
            {
                Report("请先保存当前模型参数，再切换编辑模型。");
                status.StartBringIntoView();
                return;
            }
            SelectModelByAlias(targetAlias);
        };
        _basaltOnActiveModelChanged = async newActiveAlias =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            activeAlias = newActiveAlias;
            await PersistSetupAsync(executableOnly: true);
            if (!string.IsNullOrWhiteSpace(newActiveAlias) && !HasFieldEdits())
                SelectModelByAlias(newActiveAlias);
            updateButtons();
        };
        _basaltNotifyLockedToggle = () =>
        {
            Report("请先点击左侧「停止托管」关闭当前实例，再切换模型。");
        };

        async Task EnsureDraftModelsSyncedAsync()
        {
            if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var savedRoot)) return;
            var entries = Entries(savedRoot).OfType<JsonObject>().ToArray();
            if (entries.Length == 0) return;

            var snapshot = await _repository.LoadAsync();
            var existing = snapshot.ProviderModels.Where(m => m.ProviderId == provider.Id).ToArray();
            var runningAliases = BasaltRunningAliases(provider);
            string? resolvedActive = null;

            if (runningAliases.Count > 0)
            {
                resolvedActive = entries
                    .Select(e => e["alias"]?.GetValue<string>())
                    .FirstOrDefault(a => !string.IsNullOrWhiteSpace(a) && runningAliases.Contains(a!));
            }
            if (resolvedActive is null && !string.IsNullOrWhiteSpace(activeAlias) &&
                entries.Any(e => string.Equals(e["alias"]?.GetValue<string>(), activeAlias, StringComparison.OrdinalIgnoreCase)))
            {
                resolvedActive = entries
                    .Select(e => e["alias"]?.GetValue<string>())
                    .FirstOrDefault(a => string.Equals(a, activeAlias, StringComparison.OrdinalIgnoreCase));
            }
            if (resolvedActive is null)
            {
                var firstEnabled = existing.FirstOrDefault(m => m.Enabled &&
                    entries.Any(e => string.Equals(e["alias"]?.GetValue<string>(), m.UpstreamModelId, StringComparison.OrdinalIgnoreCase)));
                if (firstEnabled is not null)
                    resolvedActive = firstEnabled.UpstreamModelId;
                else if (existing.Length == 0)
                    resolvedActive = entries[0]["alias"]?.GetValue<string>();
            }

            activeAlias = resolvedActive;
            baselineActiveAlias = resolvedActive;

            var changed = false;
            var sort = existing.Length * 10;
            foreach (var entry in entries)
            {
                var entryAlias = entry["alias"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(entryAlias)) continue;
                var shouldEnable = !string.IsNullOrWhiteSpace(resolvedActive) &&
                    string.Equals(entryAlias, resolvedActive, StringComparison.OrdinalIgnoreCase);
                var contextLimit = entry["max-context"] is JsonValue cv && cv.TryGetValue<int>(out var ctx) && ctx > 0
                    ? ctx : (int?)null;
                if (!existing.Any(m => string.Equals(m.UpstreamModelId, entryAlias, StringComparison.OrdinalIgnoreCase)))
                {
                    await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                        "pm-" + Guid.NewGuid().ToString("N"), provider.Id, entryAlias, entryAlias,
                        "{}", shouldEnable, sort += 10, ContextWindowTokens: contextLimit));
                    changed = true;
                }
            }
            foreach (var row in existing)
            {
                var shouldEnable = !string.IsNullOrWhiteSpace(resolvedActive) &&
                    string.Equals(row.UpstreamModelId, resolvedActive, StringComparison.OrdinalIgnoreCase);
                if (row.Enabled != shouldEnable)
                {
                    await _repository.UpsertProviderModelAsync(row with { Enabled = shouldEnable });
                    changed = true;
                }
            }

            if (changed)
            {
                await AfterSaveAsync();
            }
            if (!string.IsNullOrWhiteSpace(resolvedActive) && !HasFieldEdits() &&
                !string.Equals(loadedAlias, resolvedActive, StringComparison.OrdinalIgnoreCase))
            {
                SelectModelByAlias(resolvedActive);
            }
        }

        BasaltManagedEditorHost.Content = body;
        await EnsureDraftModelsSyncedAsync();
        if (!IsCurrentLoad()) return;
        progress.Visibility = Visibility.Collapsed;
        updateButtons();
    }
}

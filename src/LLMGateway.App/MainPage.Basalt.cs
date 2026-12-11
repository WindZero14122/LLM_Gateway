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
    private sealed record BasaltFormAutomationIds(
        string Context,
        string Gpu,
        string Kv,
        string Vision,
        string VisionGpu,
        string Running,
        string Spec,
        string Advanced);

    private sealed record BasaltModelSaveResult(
        bool Succeeded,
        string? ErrorMessage = null,
        string? SavedAlias = null,
        int? SavedContextTokens = null, Func<Task>? RevertSaveAsync = null);

    private sealed class BasaltModelEditSession(
        UIElement root,
        Action<string, bool> setStatus,
        Func<Task<BasaltModelSaveResult>> saveAsync)
    {
        public UIElement Root { get; } = root;
        public void SetError(string message) => setStatus(message, true);
        public Func<Task<BasaltModelSaveResult>> SaveAsync { get; } = saveAsync;
    }

    private sealed class BasaltParameterForm
    {
        private const string VisionGpuChoice = "\u0000gpu";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly ComboBox _context;
        private readonly ComboBox _gpu;
        private readonly ComboBox _kv;
        private readonly ComboBox _vision;
        private readonly NumberBox _visionGpu;
        private readonly NumberBox _running;
        private readonly NumberBox _spec;
        private readonly Control[] _structuredFields;
        private readonly int _contextChoices;
        private readonly int _gpuChoices;
        private readonly int _kvChoices;
        private readonly int _visionChoices;
        private readonly Action _onChanged;

        private bool _loading;
        private bool _jsonValid = true;
        private string _baselineJson = "{}";
        private string _loadedJson = "{}";
        private (string Context, string Kv, string Gpu, string Vision, double Slots, double Spec) _loadedFields;

        public BasaltParameterForm(
            string advancedHeader,
            BasaltFormAutomationIds ids,
            Action onChanged,
            double advancedMinHeight = 140,
            double advancedMaxHeight = 280)
        {
            _onChanged = onChanged;

            _context = CreateChoice("上下文上限", [("", "默认"), .. ModelContextWindowTiers.Options.Select(
                tier => (tier.TokenCount.ToString(CultureInfo.InvariantCulture), tier.Label.ToUpperInvariant()))]);
            ToolTipService.SetToolTip(_context, "长上下文会增加内存占用；如果启动慢或内存不足，可选更低档位。");

            _kv = CreateChoice("KV 格式", ("", "默认"), ("fp16", "FP16"), ("int8", "INT8"), ("fp8", "FP8"),
                ("nvfp4", "NVFP4"), ("q4_0", "Q4_0"), ("k8v4", "K8V4"), ("k8v5", "K8V5（实验）"));
            ToolTipService.SetToolTip(_kv, "可用格式取决于模型和显卡。");

            _gpu = CreateChoice("GPU", ("", "默认"), ("0", "GPU 0"), ("1", "GPU 1"),
                ("0,1", "GPU 0 和 1"), ("all", "所有 GPU"));
            ToolTipService.SetToolTip(_gpu, "编号以 Basalt 为准。其他组合可在高级 JSON 中设置。");

            _vision = CreateChoice("视觉模式", ("", "默认"), ("off", "关闭（off）"),
                ("dynamic", "动态（dynamic）"), ("cpu", "CPU"), (VisionGpuChoice, "指定 GPU"));

            _visionGpu = new NumberBox
            {
                Header = "视觉 GPU 编号",
                Minimum = 0,
                Maximum = int.MaxValue,
                PlaceholderText = "从 0 开始",
                Visibility = Visibility.Collapsed
            };
            _running = new NumberBox { Header = "并发槽（留空用默认值）", Minimum = 1, Maximum = 64 };
            _spec = new NumberBox { Header = "推测解码步数（0 关闭，留空用默认值）", Minimum = 0, Maximum = 128 };

            AdvancedBox = new TextBox
            {
                Header = advancedHeader,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = advancedMinHeight,
                MaxHeight = advancedMaxHeight,
                MaxLength = 262_144
            };
            AdvancedExpander = new Expander
            {
                Header = "高级 JSON",
                Content = AdvancedBox,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false
            };

            AutomationProperties.SetAutomationId(_context, ids.Context);
            AutomationProperties.SetAutomationId(_gpu, ids.Gpu);
            AutomationProperties.SetAutomationId(_kv, ids.Kv);
            AutomationProperties.SetAutomationId(_vision, ids.Vision);
            AutomationProperties.SetAutomationId(_visionGpu, ids.VisionGpu);
            AutomationProperties.SetAutomationId(_running, ids.Running);
            AutomationProperties.SetAutomationId(_spec, ids.Spec);
            AutomationProperties.SetAutomationId(AdvancedBox, ids.Advanced);

            _structuredFields = [_context, _gpu, _kv, _vision, _visionGpu, _running, _spec];
            _contextChoices = _context.Items.Count;
            _gpuChoices = _gpu.Items.Count;
            _kvChoices = _kv.Items.Count;
            _visionChoices = _vision.Items.Count;

            FieldsPanel = new StackPanel
            {
                Spacing = 8,
                Children = { _context, _gpu, _kv, _vision, _visionGpu, _running, _spec }
            };

            _context.SelectionChanged += (_, _) => HandleFieldsChanged();
            _gpu.SelectionChanged += (_, _) => HandleFieldsChanged();
            _kv.SelectionChanged += (_, _) => HandleFieldsChanged();
            _vision.SelectionChanged += (_, _) =>
            {
                _visionGpu.Visibility = ChoiceValue(_vision) == VisionGpuChoice ? Visibility.Visible : Visibility.Collapsed;
                HandleFieldsChanged();
            };
            _visionGpu.ValueChanged += (_, _) => HandleFieldsChanged();
            _running.ValueChanged += (_, _) => HandleFieldsChanged();
            _spec.ValueChanged += (_, _) => HandleFieldsChanged();

            AdvancedBox.TextChanged += (_, _) =>
            {
                if (!_loading) _onChanged();
            };
            AdvancedBox.LostFocus += (_, _) =>
            {
                if (_loading || AdvancedBox.Text == _loadedJson) return;
                if (JsonNode.Parse(AdvancedBox.Text) is JsonObject parsed)
                {
                    LoadFieldsFromObject(parsed);
                    _loadedJson = AdvancedBox.Text;
                    _jsonValid = true;
                }
                else
                {
                    _jsonValid = false;
                    foreach (var field in _structuredFields) field.IsEnabled = false;
                }
                _onChanged();
            };
        }

        public StackPanel FieldsPanel { get; }
        public Expander AdvancedExpander { get; }
        public TextBox AdvancedBox { get; }

        public void Load(JsonObject parameters, bool resetBaseline = false)
        {
            var formatted = parameters.ToJsonString(JsonOptions);
            _loading = true;
            try
            {
                AdvancedBox.Text = formatted;
            }
            finally
            {
                _loading = false;
            }
            LoadFieldsFromObject(parameters);
            _loadedJson = formatted;
            _jsonValid = true;
            if (resetBaseline) _baselineJson = formatted;
        }

        public void MarkSaved(JsonObject savedParameters) => Load(savedParameters, resetBaseline: true);

        public void ResetToBaseline()
        {
            if (TryParseObject(_baselineJson, out var parsed))
            {
                Load(parsed, resetBaseline: true);
                return;
            }
            Load(new JsonObject(), resetBaseline: true);
        }

        public bool HasFieldEdits() => _jsonValid && !ReadFields().Equals(_loadedFields);

        public bool HasUnsavedEdits() => HasFieldEdits() || AdvancedBox.Text != _baselineJson;

        public void SetEnabled(bool enabled)
        {
            AdvancedBox.IsEnabled = enabled;
            foreach (var field in _structuredFields)
                field.IsEnabled = enabled && _jsonValid;
        }

        public bool TryStage(string sectionName, out JsonObject staged, out string? errorMessage)
        {
            staged = null!;
            errorMessage = null;

            JsonObject root;
            try
            {
                root = JsonNode.Parse(AdvancedBox.Text) as JsonObject
                    ?? throw new JsonException("高级 JSON 必须是 JSON 对象。");
            }
            catch (JsonException)
            {
                errorMessage = "高级 JSON 格式无效，请修正后再保存。";
                return false;
            }

            if (!HasFieldEdits())
            {
                staged = root;
                return true;
            }

            try
            {
                var edited = ReadFields();
                if (edited.Context != _loadedFields.Context)
                {
                    if (edited.Context.Length == 0) root.Remove("max-context");
                    else root["max-context"] = int.Parse(edited.Context, CultureInfo.InvariantCulture);
                }
                if (!edited.Slots.Equals(_loadedFields.Slots)) PutNumber("max-running", edited.Slots);
                if (!edited.Spec.Equals(_loadedFields.Spec)) PutNumber("spec", edited.Spec);
                if (edited.Kv != _loadedFields.Kv) PutText("kv", edited.Kv);
                if (edited.Gpu != _loadedFields.Gpu) PutText("gpu", edited.Gpu);
                if (edited.Vision != _loadedFields.Vision)
                {
                    if (edited.Vision == VisionGpuChoice)
                    {
                        errorMessage = "请输入从 0 开始的视觉 GPU 整数编号。";
                        return false;
                    }
                    if (int.TryParse(edited.Vision, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue))
                        root["vision"] = indexValue;
                    else
                        PutText("vision", edited.Vision);
                }

                Load(root, resetBaseline: false);
                staged = root;
                return true;

                void PutText(string name, string value)
                {
                    if (string.IsNullOrWhiteSpace(value)) root.Remove(name);
                    else root[name] = value.Trim();
                }

                void PutNumber(string name, double value)
                {
                    if (double.IsNaN(value)) root.Remove(name);
                    else if (!double.IsInteger(value) || value < int.MinValue || value > int.MaxValue)
                    {
                        var explanation = name switch
                        {
                            "max-running" => "应为 1–64 的整数。",
                            "spec" => "应为 0–128 的整数。",
                            _ => "应为整数。"
                        };
                        throw new BasaltParameterException($"配置参数 {sectionName}.{name} 无效：{explanation}");
                    }
                    else
                        root[name] = checked((int)value);
                }
            }
            catch (BasaltParameterException ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or OverflowException)
            {
                errorMessage = "无法写入配置，请检查参数格式和高级 JSON。";
                return false;
            }
        }

        public bool TryBuildPreviewObject(out JsonObject preview)
        {
            preview = null!;
            if (!TryParseObject(AdvancedBox.Text, out var copy))
                return false;

            if (!HasFieldEdits())
            {
                preview = copy;
                return true;
            }

            var edited = ReadFields();
            if (edited.Context != _loadedFields.Context)
            {
                if (edited.Context.Length == 0) copy.Remove("max-context");
                else if (int.TryParse(edited.Context, NumberStyles.None, CultureInfo.InvariantCulture, out var ctx))
                    copy["max-context"] = ctx;
            }
            if (!edited.Slots.Equals(_loadedFields.Slots))
            {
                if (double.IsNaN(edited.Slots)) copy.Remove("max-running");
                else if (double.IsInteger(edited.Slots) && edited.Slots is >= int.MinValue and <= int.MaxValue)
                    copy["max-running"] = checked((int)edited.Slots);
                else return false;
            }
            if (!edited.Spec.Equals(_loadedFields.Spec))
            {
                if (double.IsNaN(edited.Spec)) copy.Remove("spec");
                else if (double.IsInteger(edited.Spec) && edited.Spec is >= int.MinValue and <= int.MaxValue)
                    copy["spec"] = checked((int)edited.Spec);
                else return false;
            }
            if (edited.Kv != _loadedFields.Kv)
            {
                if (string.IsNullOrWhiteSpace(edited.Kv)) copy.Remove("kv");
                else copy["kv"] = edited.Kv.Trim();
            }
            if (edited.Gpu != _loadedFields.Gpu)
            {
                if (string.IsNullOrWhiteSpace(edited.Gpu)) copy.Remove("gpu");
                else copy["gpu"] = edited.Gpu.Trim();
            }
            if (edited.Vision != _loadedFields.Vision)
            {
                if (edited.Vision == VisionGpuChoice) return false;
                if (string.IsNullOrWhiteSpace(edited.Vision)) copy.Remove("vision");
                else if (int.TryParse(edited.Vision, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue))
                    copy["vision"] = indexValue;
                else
                    copy["vision"] = edited.Vision.Trim();
            }

            preview = copy;
            return true;
        }

        private void HandleFieldsChanged()
        {
            if (_loading) return;
            AdvancedBox.IsReadOnly = HasFieldEdits();
            _onChanged();
        }

        private void LoadFieldsFromObject(JsonObject row)
        {
            _loading = true;
            try
            {
                var contextValue = row["max-context"];
                SelectChoice(_context, double.IsNaN(ReadNumber(contextValue))
                    ? ""
                    : ReadNumber(contextValue).ToString(CultureInfo.InvariantCulture), _contextChoices);
                SelectChoice(_kv, ReadScalarOrJson(row["kv"]), _kvChoices);
                SelectChoice(_gpu, ReadScalarOrJson(row["gpu"]), _gpuChoices);

                var visionValue = ReadScalarOrJson(row["vision"]);
                var hasIndex = int.TryParse(visionValue, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue);
                _visionGpu.Value = hasIndex ? indexValue : double.NaN;
                SelectChoice(_vision, hasIndex ? VisionGpuChoice : visionValue, _visionChoices);
                _visionGpu.Visibility = hasIndex ? Visibility.Visible : Visibility.Collapsed;

                _running.Value = ReadNumber(row["max-running"]);
                _spec.Value = ReadNumber(row["spec"]);
                _loadedFields = ReadFields();
                AdvancedBox.IsReadOnly = false;
            }
            finally
            {
                _loading = false;
            }

            static double ReadNumber(JsonNode? node)
                => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : double.NaN;

            static string ReadScalarOrJson(JsonNode? node)
            {
                if (node is null) return "";
                if (node is JsonValue value)
                {
                    if (value.TryGetValue<string>(out var text)) return text;
                    return value.ToJsonString();
                }
                return node.ToJsonString();
            }
        }

        private (string Context, string Kv, string Gpu, string Vision, double Slots, double Spec) ReadFields()
            => (ChoiceValue(_context), ChoiceValue(_kv), ChoiceValue(_gpu), ReadVisionValue(), _running.Value, _spec.Value);

        private string ReadVisionValue()
        {
            var value = ChoiceValue(_vision);
            if (value != VisionGpuChoice) return value;
            var index = _visionGpu.Value;
            return double.IsInteger(index) && index is >= 0 and <= int.MaxValue
                ? ((int)index).ToString(CultureInfo.InvariantCulture)
                : VisionGpuChoice;
        }

        private static bool TryParseObject(string text, out JsonObject parsed)
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject obj)
                {
                    parsed = obj;
                    return true;
                }
            }
            catch (JsonException) { }
            parsed = null!;
            return false;
        }

        private static ComboBox CreateChoice(string header, params (string Value, string Label)[] choices)
        {
            var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var item in choices)
                combo.Items.Add(new ComboBoxItem { Content = item.Label, Tag = item.Value });
            combo.SelectedIndex = 0;
            return combo;
        }

        private static string ChoiceValue(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        private static void SelectChoice(ComboBox box, string value, int knownChoices)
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
    }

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
        BasaltParameterException parameterException => parameterException.Message,
        JsonException => "高级 JSON 格式无效。请修正后重试。",
        InvalidOperationException { Message: "Save and enable the managed Basalt provider first." }
            => "请保存并启用这个 Basalt 供应商后再重试。",
        InvalidOperationException { Message: "The local Basalt credential is missing." }
            => "托管凭据缺失。请重新保存供应商设置后重试。",
        InvalidOperationException { Message: "Basalt rejected the new settings; the previous instance was restored." }
            => "新配置未生效，上一版实例已恢复。当前配置已保留，请检查模型和参数后重试。",
        InvalidOperationException { Message: "Basalt start failed and the previous instance could not be started." }
            => "新旧实例均未能启动。当前配置已保留，请检查程序、模型文件与可用内存后重试。",
        UnauthorizedAccessException => "无法访问程序、模型或数据目录。请检查访问权限后重试。",
        OperationCanceledException => "等待 Basalt 就绪超时。请检查模型能否加载；若资源不足，降低上下文后重试。",
        _ => "托管配置未能应用。当前配置已保留，请检查程序、模型文件和参数后重试。"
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
    private Func<string?, Task>? _basaltOnActiveModelChanged;
    private Action? _basaltNotifyLockedToggle;
    private Func<bool, Task>? _basaltSetUseModelConfiguration;
    private Func<Task>? _basaltToggleDeploy;
    private Func<StoredProviderModel, BasaltModelEditSession?>? _basaltCreateModelEditSession;

    private void ResetBasaltEditor()
    {
        _basaltEditorProviderId = null;
        _basaltHasDraft = null;
        _basaltDiscardDraft = null;
        _basaltRefreshRuntimeState = null;
        _basaltRefreshPendingCards = null;
        _basaltAddModel = null;
        _basaltRemoveModel = null;
        _basaltOnActiveModelChanged = null;
        _basaltNotifyLockedToggle = null;
        _basaltSetUseModelConfiguration = null;
        _basaltToggleDeploy = null;
        _basaltCreateModelEditSession = null;
        BasaltAddModelButton.IsEnabled = false;
        BasaltSourceProviderButton.IsEnabled = false;
        BasaltSourceModelButton.IsEnabled = false;
        BasaltSourceProviderButton.IsChecked = false;
        BasaltSourceModelButton.IsChecked = false;
        BasaltDeployToggleButton.IsEnabled = false;
        BasaltDeployToggleButton.Content = "部署";
        BasaltManagedEditorHost.Content = null;
    }

    private BasaltModelEditSession? TryCreateBasaltModelEditSession(StoredProvider provider, StoredProviderModel model)
    {
        if (_basaltEditorProviderId != provider.Id || _basaltCreateModelEditSession is not { } create)
            return null;
        return create(model);
    }

    private async Task<bool> ResolveBasaltDraftAsync()
    {
        if (_basaltEditorBusy) return false;
        if (_basaltHasDraft?.Invoke() != true) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "放弃未保存的 Basalt 修改？",
            Content = "本次未保存的修改会丢弃。已保存的程序和模型文件不受影响。",
            PrimaryButtonText = "放弃修改",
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

    private void BasaltSourceProviderButton_Click(object sender, RoutedEventArgs e)
    {
        BasaltSourceProviderButton.IsChecked = true;
        BasaltSourceModelButton.IsChecked = false;
        if (_basaltEditorBusy || _basaltSetUseModelConfiguration is not { } setMode)
        {
            _basaltRefreshRuntimeState?.Invoke();
            return;
        }
        _ = UiAsyncEventGuard.RunSafeAsync(() => setMode(false), nameof(BasaltSourceProviderButton_Click), ShowAsyncEventFailure);
    }

    private void BasaltSourceModelButton_Click(object sender, RoutedEventArgs e)
    {
        BasaltSourceModelButton.IsChecked = true;
        BasaltSourceProviderButton.IsChecked = false;
        if (_basaltEditorBusy || _basaltSetUseModelConfiguration is not { } setMode)
        {
            _basaltRefreshRuntimeState?.Invoke();
            return;
        }
        _ = UiAsyncEventGuard.RunSafeAsync(() => setMode(true), nameof(BasaltSourceModelButton_Click), ShowAsyncEventFailure);
    }

    private void BasaltDeployToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_basaltEditorBusy || _basaltToggleDeploy is not { } toggle) return;
        _ = UiAsyncEventGuard.RunSafeAsync(toggle, nameof(BasaltDeployToggleButton_Click), ShowAsyncEventFailure);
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

        BasaltManagedConfiguration? rawCurrent;
        BasaltManagedConfiguration? rawDraft;
        try
        {
            rawCurrent = await BasaltProcessManager.ReadConfigurationAsync(_dataDirectories, provider.Id);
            rawDraft = await BasaltProcessManager.ReadSetupDraftAsync(_dataDirectories, provider.Id);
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

        var current = rawCurrent?.NormalizeProfiles();
        var draft = rawDraft?.NormalizeProfiles();
        var effective = draft ?? current;

        var json = new JsonSerializerOptions { WriteIndented = true };
        var lastSavedJson = effective?.ConfigurationJson ?? BasaltManagedConfiguration.InitialProfilesJson;
        var lastAppliedPath = current?.ExecutablePath ?? "";
        var lastAppliedJson = current?.ConfigurationJson ?? BasaltManagedConfiguration.InitialProfilesJson;
        var lastAppliedActiveAlias = current?.ActiveModelAlias;
        var lastAppliedUseModelConfig = current?.UseModelConfiguration;
        var activeAlias = effective?.ActiveModelAlias;
        var useModelConfig = effective?.UseModelConfiguration ?? false;
        var migratedEngineScopes = effective?.MigratedEngineScopesJson;
        var pendingCount = 0;

        bool SyncPending() => _basaltCatalogSyncPending.Contains(provider.Id);
        Action updateButtons = static () => { };
        Action refreshCards = static () => { };

        var executable = new TextBox
        {
            Header = "Basalt 可执行文件",
            IsReadOnly = true,
            Text = effective?.ExecutablePath ?? "",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(executable, "BasaltExecutable");
        var baselinePath = executable.Text;

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "" };
        var runtimeStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(runtimeStatus, "BasaltRuntimeState");
        AutomationProperties.SetLiveSetting(runtimeStatus, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(status, "BasaltManagedStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressRing { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };

        void Report(string text)
        {
            status.Text = text;
            RaiseLiveRegionChanged(status);
        }

        static JsonArray Entries(JsonObject root)
            => root["models"] as JsonArray ?? throw new JsonException("需要 models 数组。");

        static JsonObject ExtractEngine(string configJson)
        {
            if (BasaltManagedConfiguration.TryReadDraft(configJson, out var parsed) && parsed["engine"] is JsonObject eng)
                return eng.DeepClone().AsObject();
            if (TryParseJsonObject(configJson, out var fallbackRoot) && fallbackRoot["engine"] is JsonObject fallbackEng)
                return fallbackEng.DeepClone().AsObject();
            return new JsonObject();
        }

        static JsonObject ExtractModelParameters(JsonObject entry)
        {
            var copy = new JsonObject();
            foreach (var (key, value) in entry)
            {
                if (!string.Equals(key, "alias", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(key, "model", StringComparison.OrdinalIgnoreCase))
                {
                    copy[key] = value?.DeepClone();
                }
            }
            return copy;
        }

        static bool TryParseJsonObject(string raw, out JsonObject parsed)
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonObject obj)
                {
                    parsed = obj;
                    return true;
                }
            }
            catch (JsonException) { }
            parsed = null!;
            return false;
        }

        static Button ButtonFor(string title, string id, Action<Button>? configure, Func<Task> action, Action<Exception> onError)
        {
            var button = new Button { Content = title };
            AutomationProperties.SetAutomationId(button, id);
            configure?.Invoke(button);
            button.Click += (_, _) => _ = UiAsyncEventGuard.RunSafeAsync(action, id, onError);
            return button;
        }

        async Task<string?> PickAsync(string filter)
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(filter);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
            return (await picker.PickSingleFileAsync())?.Path;
        }

        var supplierForm = new BasaltParameterForm(
            "Basalt 供应商 JSON（engine）",
            new BasaltFormAutomationIds(
                Context: "BasaltContextWindow",
                Gpu: "BasaltGpu",
                Kv: "BasaltKvFormat",
                Vision: "BasaltVisionMode",
                VisionGpu: "BasaltVisionGpuIndex",
                Running: "BasaltMaxRunning",
                Spec: "BasaltSpeculativeSteps",
                Advanced: "BasaltAdvancedConfiguration"),
            onChanged: () => updateButtons());
        supplierForm.Load(ExtractEngine(lastSavedJson), resetBaseline: true);

        bool HasDraft() => supplierForm.HasUnsavedEdits() || executable.Text != baselinePath;

        async Task<bool> PersistSetupAsync(string? nextConfigJson = null, bool? nextUseModelConfig = null)
        {
            var targetJson = nextConfigJson ?? lastSavedJson;
            var targetMode = nextUseModelConfig ?? useModelConfig;
            try
            {
                var candidate = new BasaltManagedConfiguration(executable.Text, targetJson, activeAlias, targetMode, migratedEngineScopes);
                await BasaltProcessManager.SaveSetupDraftAsync(_dataDirectories, provider.Id, candidate);
                baselinePath = candidate.ExecutablePath;
                lastSavedJson = candidate.ConfigurationJson;
                useModelConfig = candidate.UseModelConfiguration ?? false;
                refreshCards();
                return true;
            }
            catch (BasaltParameterException ex)
            {
                Report(ex.Message);
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
            {
                Report("配置未保存，当前选择仍保留在页面。请检查配置和数据目录后再试。");
                return false;
            }
        }

        var browse = ButtonFor("选择", "BasaltPickExecutable", button =>
        {
            button.VerticalAlignment = VerticalAlignment.Bottom;
            AutomationProperties.SetName(button, "选择 Basalt 可执行文件");
        }, () => RunEditorActionAsync(async () =>
        {
            if (await PickAsync(".exe") is not { } path) return;
            if (!string.Equals(Path.GetFileName(path), "basalt.exe", StringComparison.OrdinalIgnoreCase))
            {
                Report("请选择 Basalt 安装目录中的 basalt.exe。");
                return;
            }
            executable.Text = path;
            if (await PersistSetupAsync())
                Report("Basalt 程序路径已保存。不用先部署即可保留。");
        }, showProgress: false), ShowAsyncEventFailure);

        var executableRow = new Grid { ColumnSpacing = 8 };
        executableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        executableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(executable, 0);
        Grid.SetColumn(browse, 1);
        executableRow.Children.Add(executable);
        executableRow.Children.Add(browse);

        var update = ButtonFor("保存配置", "BasaltUpdateModel", null, () => RunEditorActionAsync(async () =>
        {
            if (!supplierForm.TryStage("engine", out var stagedEngine, out var stageError))
            {
                Report(stageError ?? "无法写入配置，请检查参数格式和高级 JSON。");
                return;
            }

            JsonObject root;
            try
            {
                root = BasaltManagedConfiguration.ReadDraft(lastSavedJson);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                Report("无法读取现有配置结构，供应商配置未保存。");
                return;
            }

            root["engine"] = stagedEngine;
            if (await PersistSetupAsync(nextConfigJson: root.ToJsonString(json)))
            {
                supplierForm.MarkSaved(stagedEngine);
                Report("供应商配置已保存，尚未应用到运行中的实例。");
            }
        }, showProgress: false), ShowAsyncEventFailure);

        _basaltAddModel = () => RunEditorActionAsync(async () =>
        {
            if (await PickAsync(".basalt") is not { } path) return;
            var recovered = false;
            if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var root))
            {
                if (!BasaltManagedConfiguration.TryReadDraft(lastAppliedJson, out root))
                    root = BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialProfilesJson);
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "恢复上次的有效配置并添加模型？",
                    Content = "已保存的配置文件结构无法读取。继续会从上次的有效配置恢复并添加选中的模型。不会删除模型文件，也不会启动。",
                    PrimaryButtonText = "恢复并添加",
                    CloseButtonText = "保留当前修改",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;
                recovered = true;
            }

            try
            {
                if (Entries(root).Count >= 24)
                {
                    Report("最多可配置 24 个模型，请先移除一个模型。");
                    return;
                }

                // Keep unsaved left supplierForm edits intact; adding a model writes into root["models"] with independent defaults.
                var filled = BasaltManagedConfiguration.AddDraftModel(root, path, inheritGlobalSettings: false);
                var addedEntry = Entries(root)[^1]!.AsObject();
                var addedAlias = addedEntry["alias"]!.GetValue<string>();
                var addedContext = addedEntry["max-context"] is JsonValue cv && cv.TryGetValue<int>(out var ctx) && ctx > 0
                    ? ctx : (int?)null;
                var shouldEnable = string.IsNullOrWhiteSpace(activeAlias) &&
                    !(_snapshot?.ProviderModels.Any(m => m.ProviderId == provider.Id && m.Enabled) ?? false);
                var previousActiveAlias = activeAlias;
                if (shouldEnable) activeAlias = addedAlias;

                if (!await PersistSetupAsync(nextConfigJson: root.ToJsonString(json)))
                {
                    if (shouldEnable && !recovered) activeAlias = previousActiveAlias;
                    return;
                }

                var existingModels = (await _repository.LoadAsync()).ProviderModels.Where(m => m.ProviderId == provider.Id).ToArray();
                if (!existingModels.Any(m => string.Equals(m.UpstreamModelId, addedAlias, StringComparison.OrdinalIgnoreCase)))
                {
                    await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                        "pm-" + Guid.NewGuid().ToString("N"), provider.Id, addedAlias, addedAlias,
                        "{}", shouldEnable, existingModels.Length * 10 + 10, ContextWindowTokens: addedContext));
                    await AfterSaveAsync();
                }

                Report(filled
                    ? "模型已保存，并已预填独立起步参数。准备好后可点击上方「部署」。"
                    : "模型已保存。准备好后可点击上方「部署」。");
            }
            catch (BasaltParameterException exception)
            {
                Report(exception.Message);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
            {
                Report("无法添加模型，当前配置未被替换。请检查模型文件和参数。");
            }
        }, showProgress: false);

        _basaltRemoveModel = aliasToRemove => RunEditorActionAsync(async () =>
        {
            if (GetBasaltManager()?.GetRunningModels(provider.Id, provider.BaseUrl)
                .Any(m => string.Equals(m.Alias, aliasToRemove, StringComparison.OrdinalIgnoreCase)) == true)
            {
                Report("模型正在运行中，请先点击左侧「卸载」后再移除。");
                await ShowMessageAsync("模型正在运行中", "当前模型正在运行。请先在左侧点击「卸载」关闭当前实例，再移除模型。", null);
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
            var previousActive = activeAlias;
            var previousScopes = migratedEngineScopes;
            migratedEngineScopes = BasaltManagedConfiguration.RenameMigratedEngineScope(
                migratedEngineScopes, aliasToRemove, null);
            if (string.Equals(activeAlias, aliasToRemove, StringComparison.OrdinalIgnoreCase))
                activeAlias = null;
            if (!await PersistSetupAsync(nextConfigJson: root.ToJsonString(json)))
            {
                migratedEngineScopes = previousScopes;
                activeAlias = previousActive;
                return;
            }
            if (existingModel is not null)
            {
                await _repository.DeleteProviderModelAsync(existingModel.Id);
                await AfterSaveAsync();
            }
            Report("已移除模型并保存，原文件未删除。");
        }, showProgress: false);

        _basaltCreateModelEditSession = model =>
        {
            if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var currentRoot))
                return null;

            var entries = Entries(currentRoot);
            var targetIndex = -1;
            JsonObject? targetEntry = null;
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i] is JsonObject candidate &&
                    string.Equals(candidate["alias"]?.GetValue<string>(), model.UpstreamModelId, StringComparison.OrdinalIgnoreCase))
                {
                    targetIndex = i;
                    targetEntry = candidate;
                    break;
                }
            }

            if (targetIndex < 0 || targetEntry is null)
            {
                var missingNotice = new TextBlock
                {
                    Text = "未在 Basalt 配置中找到此模型条目，无法编辑推理参数。",
                    TextWrapping = TextWrapping.Wrap
                };
                return new BasaltModelEditSession(
                    missingNotice,
                    static (_, _) => { },
                    () => Task.FromResult(new BasaltModelSaveResult(false, "未在 Basalt 配置中找到此模型条目。")));
            }

            var isThisModelRunning = BasaltRunningAliases(provider).Contains(model.UpstreamModelId);
            var existingModelPath = targetEntry["model"]?.GetValue<string>() ?? "";

            var aliasBox = new TextBox
            {
                Header = "模型别名",
                Text = targetEntry["alias"]?.GetValue<string>() ?? model.UpstreamModelId,
                MaxLength = 128,
                IsEnabled = !isThisModelRunning
            };
            AutomationProperties.SetAutomationId(aliasBox, "BasaltModelAlias");

            var fileHint = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(existingModelPath)
                    ? "模型文件：未指定"
                    : $"模型文件：{Path.GetFileName(existingModelPath)}",
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap
            };

            var dialogStatus = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(dialogStatus, "BasaltModelDialogStatus");
            AutomationProperties.SetLiveSetting(dialogStatus, AutomationLiveSetting.Polite);

            void SetDialogStatus(string text, bool isError)
            {
                dialogStatus.Text = text;
                dialogStatus.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
                dialogStatus.Foreground = isError && Application.Current?.Resources.TryGetValue("SystemFillColorCriticalBrush", out var brush) == true && brush is Microsoft.UI.Xaml.Media.Brush criticalBrush
                    ? criticalBrush
                    : null;
                if (!string.IsNullOrWhiteSpace(text))
                    RaiseLiveRegionChanged(dialogStatus);
            }

            var modelForm = new BasaltParameterForm(
                "Basalt 模型 JSON（仅当前模型）",
                new BasaltFormAutomationIds(
                    Context: "BasaltModelContextWindow",
                    Gpu: "BasaltModelGpu",
                    Kv: "BasaltModelKvFormat",
                    Vision: "BasaltModelVisionMode",
                    VisionGpu: "BasaltModelVisionGpuIndex",
                    Running: "BasaltModelMaxRunning",
                    Spec: "BasaltModelSpeculativeSteps",
                    Advanced: "BasaltModelAdvancedConfiguration"),
                onChanged: static () => { },
                advancedMinHeight: 120,
                advancedMaxHeight: 220);
            modelForm.Load(ExtractModelParameters(targetEntry), resetBaseline: true);

            var copyFromProviderButton = new Button
            {
                Content = "从供应商配置复制",
                HorizontalAlignment = HorizontalAlignment.Right
            };
            AutomationProperties.SetAutomationId(copyFromProviderButton, "BasaltCopyProviderToModel");
            AutomationProperties.SetName(copyFromProviderButton, "从供应商配置复制推理参数到当前模型");
            ToolTipService.SetToolTip(copyFromProviderButton, "用左侧已保存的供应商参数覆盖此表单，点击「保存配置」后保存；不会建立持续继承。");
            copyFromProviderButton.Click += (_, _) =>
            {
                var tempRoot = BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var latestRoot)
                    ? latestRoot
                    : BasaltManagedConfiguration.ReadDraft(BasaltManagedConfiguration.InitialProfilesJson);


                var tempEntry = new JsonObject
                {
                    ["alias"] = aliasBox.Text.Trim(),
                    ["model"] = existingModelPath
                };
                BasaltManagedConfiguration.CopyProviderParametersToModel(tempRoot, tempEntry);
                modelForm.Load(ExtractModelParameters(tempEntry), resetBaseline: false);
                SetDialogStatus("已从供应商配置复制参数，点击「保存配置」后保存。", isError: false);
            };

            var headerRow = new Grid { ColumnSpacing = 8 };
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var sectionTitle = new TextBlock
            {
                Text = "Basalt 模型推理参数",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(sectionTitle, 0);
            Grid.SetColumn(copyFromProviderButton, 1);
            headerRow.Children.Add(sectionTitle);
            headerRow.Children.Add(copyFromProviderButton);

            var modelSection = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(0, 4, 0, 4),
                Children = { headerRow, fileHint, aliasBox }
            };
            if (isThisModelRunning)
            {
                modelSection.Children.Add(new TextBlock
                {
                    Text = "模型正在运行中，如需修改别名请先在左侧点击「卸载」。",
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            modelSection.Children.Add(modelForm.FieldsPanel);
            modelSection.Children.Add(modelForm.AdvancedExpander);
            modelSection.Children.Add(dialogStatus);

            async Task<BasaltModelSaveResult> SaveModelAsync()
            {
                var nextAlias = isThisModelRunning ? model.UpstreamModelId : aliasBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(nextAlias) || nextAlias.Length > 128 ||
                    nextAlias.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
                {
                    return new BasaltModelSaveResult(false, "模型别名不能为空，只能包含字母、数字、连字符（-）、下划线（_）或点（.）。");
                }

                if (!modelForm.TryStage($"models[{targetIndex}]", out var stagedParams, out var stageError))
                    return new BasaltModelSaveResult(false, stageError ?? "无法写入模型参数，请检查输入和高级 JSON。");

                if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var latestRoot))
                    return new BasaltModelSaveResult(false, "无法读取现有 Basalt 配置，模型配置未保存。");

                var latestEntries = Entries(latestRoot);
                var currentIndex = -1;
                for (var i = 0; i < latestEntries.Count; i++)
                {
                    if (latestEntries[i] is JsonObject row &&
                        string.Equals(row["alias"]?.GetValue<string>(), model.UpstreamModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        currentIndex = i;
                        break;
                    }
                }
                if (currentIndex < 0)
                    return new BasaltModelSaveResult(false, "模型条目已变更或被移除，请关闭后重试。");

                for (var i = 0; i < latestEntries.Count; i++)
                {
                    if (i != currentIndex &&
                        string.Equals(latestEntries[i]?["alias"]?.GetValue<string>(), nextAlias, StringComparison.OrdinalIgnoreCase))
                    {
                        return new BasaltModelSaveResult(false, $"模型别名「{nextAlias}」已存在，请使用其他别名。");
                    }
                }

                var updatedEntry = new JsonObject
                {
                    ["alias"] = nextAlias,
                    ["model"] = latestEntries[currentIndex]!["model"]?.DeepClone() ?? existingModelPath
                };
                foreach (var (key, value) in stagedParams)
                {
                    if (!string.Equals(key, "alias", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(key, "model", StringComparison.OrdinalIgnoreCase))
                    {
                        updatedEntry[key] = value?.DeepClone();
                    }
                }

                latestEntries[currentIndex] = updatedEntry;
                var nextJson = latestRoot.ToJsonString(json);
                var nextActiveAlias = string.Equals(activeAlias, model.UpstreamModelId, StringComparison.OrdinalIgnoreCase)
                    ? nextAlias
                    : activeAlias;

                try
                {
                    var prior = new BasaltManagedConfiguration(executable.Text, lastSavedJson, activeAlias, useModelConfig, migratedEngineScopes);
                    var nextScopes = BasaltManagedConfiguration.RenameMigratedEngineScope(
                        migratedEngineScopes, model.UpstreamModelId, nextAlias);
                    var candidate = new BasaltManagedConfiguration(executable.Text, nextJson, nextActiveAlias, useModelConfig, nextScopes);
                    await BasaltProcessManager.SaveSetupDraftAsync(_dataDirectories, provider.Id, candidate);
                    lastSavedJson = candidate.ConfigurationJson;
                    migratedEngineScopes = candidate.MigratedEngineScopesJson;
                    activeAlias = nextActiveAlias;
                    useModelConfig = candidate.UseModelConfiguration ?? false;
                    var savedContext = updatedEntry["max-context"] is JsonValue ctxVal && ctxVal.TryGetValue<int>(out var ctx) && ctx > 0
                        ? ctx
                        : (int?)null;
                    updateButtons();
                    Report("模型配置已保存，尚未应用到运行中的实例。");
                    return new BasaltModelSaveResult(true, SavedAlias: nextAlias, SavedContextTokens: savedContext,
                        RevertSaveAsync: async () =>
                        {
                            await BasaltProcessManager.SaveSetupDraftAsync(_dataDirectories, provider.Id, prior);
                            lastSavedJson = prior.ConfigurationJson;
                            activeAlias = prior.ActiveModelAlias;
                            migratedEngineScopes = prior.MigratedEngineScopesJson;
                            updateButtons();
                            Report("模型配置未保存，已保留原设置。");
                        });
                }
                catch (BasaltParameterException ex)
                {
                    return new BasaltModelSaveResult(false, ex.Message);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
                {
                    return new BasaltModelSaveResult(false, "模型配置未保存，请检查配置和数据目录后再试。");
                }
            }

            return new BasaltModelEditSession(modelSection, SetDialogStatus, SaveModelAsync);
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

        bool HasLaunchModels() => BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var root) && Entries(root).Count > 0;
        bool HasActiveLaunchModel() => !string.IsNullOrWhiteSpace(activeAlias) &&
            BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var root) &&
            Entries(root).Any(entry => string.Equals(entry?["alias"]?.GetValue<string>(), activeAlias, StringComparison.OrdinalIgnoreCase));

        bool HasAppliedChanges()
        {
            if (supplierForm.HasUnsavedEdits() || executable.Text != lastAppliedPath ||
                !string.Equals(activeAlias, lastAppliedActiveAlias, StringComparison.OrdinalIgnoreCase) ||
                lastAppliedUseModelConfig != useModelConfig)
                return true;

            if (!BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var savedRoot) ||
                !BasaltManagedConfiguration.TryReadDraft(lastAppliedJson, out var appliedRoot))
                return !string.Equals(lastSavedJson, lastAppliedJson, StringComparison.Ordinal);

            return !JsonNode.DeepEquals(savedRoot, appliedRoot);
        }

        bool IsManagedRunning()
        {
            var active = _currentProvider?.Id == provider.Id ? _currentProvider! : provider;
            return GetBasaltManager()?.CanDispatch(active.Id, active.BaseUrl) == true;
        }

        _basaltSetUseModelConfiguration = targetUseModel => RunEditorActionAsync(async () =>
        {
            if (targetUseModel == useModelConfig)
            {
                updateButtons();
                return;
            }
            var previous = useModelConfig;
            useModelConfig = targetUseModel;
            if (!await PersistSetupAsync(nextUseModelConfig: targetUseModel))
            {
                useModelConfig = previous;
                return;
            }
            var runningNow = IsManagedRunning();
            var label = useModelConfig ? "模型配置" : "供应商配置";
            Report(runningNow
                ? $"下次部署将使用「{label}」。当前运行中的实例未重启。"
                : $"已选择「{label}」，将在点击「部署」时使用。");
        }, showProgress: false);

        _basaltToggleDeploy = () => RunEditorActionAsync(async () =>
        {
            if (GetBasaltManager() is not { } manager)
            {
                Report("请先启动网关。");
                return;
            }

            if (IsManagedRunning())
            {
                try
                {
                    await manager.StopAsync(provider.Id);
                    Report("已卸载托管实例。");
                }
                catch (InvalidOperationException)
                {
                    Report("实例仍在处理请求或暂不可达。请等待请求结束，再试卸载。");
                }
                return;
            }

            if (!useModelConfig && supplierForm.HasUnsavedEdits())
            {
                Report("供应商配置有未保存的修改。请先保存配置，再部署。");
                return;
            }


            if (!HasLaunchModels())
            {
                Report("请先点击右侧「添加模型文件」添加模型，再部署。");
                return;
            }
            if (!HasActiveLaunchModel())
            {
                Report("请先在右侧开启一个要使用的模型。");
                return;
            }
            if (HasPendingProviderDetails() && !await SaveCurrentProviderDetailsAsync())
            {
                Report("请先保存供应商设置，再部署托管配置。");
                return;
            }
            if (!File.Exists(executable.Text))
            {
                Report("找不到 Basalt 程序。请重新选择 basalt.exe 后重试。");
                return;
            }

            var activeModelEntry = Entries(BasaltManagedConfiguration.ReadDraft(lastSavedJson))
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
                available = await manager.ApplyAsync(
                    provider.Id,
                    new BasaltManagedConfiguration(executable.Text, lastSavedJson, activeAlias, useModelConfig, migratedEngineScopes));
            }
            catch (Exception exception)
            {
                Report(BasaltApplyErrorMessage(exception));
                return;
            }

            _basaltCatalogSyncPending.Add(provider.Id);
            lastAppliedPath = executable.Text;
            lastAppliedJson = lastSavedJson;
            lastAppliedActiveAlias = activeAlias;
            lastAppliedUseModelConfig = useModelConfig;
            try
            {
                await SyncCatalogAsync(available);
                Report($"已部署并通过短推理验证；当前模型 {activeAlias}（{(useModelConfig ? "模型配置" : "供应商配置")}）。");
            }
            catch (Exception)
            {
                Report("实例已部署，但模型列表未同步。可点「重试同步」，不必重新加载模型。");
            }
        }, showProgress: true);

        var retrySync = ButtonFor("重试同步", "BasaltRetrySync", null, () => RunEditorActionAsync(async () =>
        {
            var active = _currentProvider?.Id == provider.Id ? _currentProvider! : provider;
            var modelsToSync = GetBasaltManager()?.GetRunningModels(active.Id, active.BaseUrl);
            if (!SyncPending() || modelsToSync is not { Count: > 0 })
            {
                Report("没有可同步的运行实例，请先部署。");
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
        }), ShowAsyncEventFailure);

        StackPanel Section(string heading, params UIElement[] children)
        {
            var label = new TextBlock
            {
                Text = heading,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            var panel = new StackPanel { Spacing = 8, Children = { label } };
            foreach (var child in children) panel.Children.Add(child);
            return panel;
        }

        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Section("运行状态", runtimeStatus, status, retrySync, progress, hint),
                Section("供应商配置", supplierForm.FieldsPanel, update),
                supplierForm.AdvancedExpander,
                Section("Basalt 程序", executableRow)
            }
        };

        async Task RunEditorActionAsync(Func<Task> action, bool showProgress = true)
        {
            if (_basaltEditorBusy || _basaltEditorProviderId != provider.Id) return;
            _basaltEditorBusy = true;
            progress.IsActive = showProgress;
            progress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
            updateButtons();
            try
            {
                await action();
            }
            finally
            {
                _basaltEditorBusy = false;
                progress.IsActive = false;
                progress.Visibility = Visibility.Collapsed;
                updateButtons();
            }
        }

        refreshCards = () =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var active = _currentProvider?.Id == provider.Id ? _currentProvider! : provider;
            var runningNow = IsManagedRunning();
            var runningAliases = BasaltRunningAliases(active);
            var savedMap = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            JsonObject? savedEngine = null;
            if (BasaltManagedConfiguration.TryReadDraft(lastSavedJson, out var savedRoot))
            {
                savedEngine = savedRoot["engine"] as JsonObject;
                foreach (var entry in Entries(savedRoot).OfType<JsonObject>())
                {
                    var key = entry["alias"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(key)) savedMap[key] = entry;
                }
            }

            var appliedMap = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            JsonObject? appliedEngine = null;
            if (BasaltManagedConfiguration.TryReadDraft(lastAppliedJson, out var appliedRoot))
            {
                appliedEngine = appliedRoot["engine"] as JsonObject;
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
                {
                    change = BasaltPendingModelChange.Removed;
                }
                else if (appliedEntry is null)
                {
                    change = BasaltPendingModelChange.Added;
                }
                else
                {
                    var savedEffective = useModelConfig ? ExtractModelParameters(savedEntry) : (savedEngine ?? new JsonObject());
                    var appliedEffective = (lastAppliedUseModelConfig ?? false) ? ExtractModelParameters(appliedEntry) : (appliedEngine ?? new JsonObject());
                    if (!JsonNode.DeepEquals(savedEffective, appliedEffective) ||
                        !string.Equals(savedEntry["model"]?.GetValue<string>(), appliedEntry["model"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
                    {
                        change = BasaltPendingModelChange.Modified;
                    }
                }

                if (change is not null) pendingItems++;

                var fileName = savedEntry?["model"] is JsonValue mv && mv.TryGetValue<string>(out var filePath)
                    ? Path.GetFileName(filePath)
                    : appliedEntry?["model"] is JsonValue amv && amv.TryGetValue<string>(out var appliedPath)
                        ? Path.GetFileName(appliedPath)
                        : null;
                var contextNode = useModelConfig ? savedEntry?["max-context"] : savedEngine?["max-context"];
                var draftContext = contextNode is JsonValue cv && cv.TryGetValue<int>(out var ctx) && ctx > 0
                    ? ctx
                    : (int?)null;

                card.ApplyBasaltState(runningNow, isModelRunning, change, fileName, draftContext, isSelectedForEdit: false);
            }

            pendingCount = pendingItems;
            RefreshBasaltTestButton();
        };

        void UpdateRuntimeSummary(bool runningNow)
        {
            var sourceText = useModelConfig ? "模型配置" : "供应商配置";
            var text = GetBasaltManager() is null ? $"网关未启动 · 下次部署将使用「{sourceText}」。" :
                runningNow && SyncPending() ? "托管实例已部署，模型列表待同步。" :
                runningNow && HasAppliedChanges() && !HasLaunchModels() ? "网关托管中 · 请卸载后补全有效模型再部署。" :
                !HasLaunchModels() ? "未部署 · 请点击右侧「添加模型文件」" :
                !HasActiveLaunchModel() ? (runningNow ? "网关托管中 · 请在右侧开启一个要使用的模型" : "未部署 · 请在右侧开启一个要使用的模型") :
                runningNow && (pendingCount > 0 || HasAppliedChanges()) ? $"网关托管中 · 当前模型 {lastAppliedActiveAlias ?? activeAlias} · 有变更待下次部署生效" :
                runningNow ? $"网关托管中 · 当前模型 {lastAppliedActiveAlias ?? activeAlias}" :
                $"未部署 · 已选模型 {activeAlias} · 来源「{sourceText}」";
            if (runtimeStatus.Text != text)
            {
                runtimeStatus.Text = text;
                RaiseLiveRegionChanged(runtimeStatus);
            }

            hint.Text = useModelConfig
                ? "当前部署来源：模型配置。请点击右侧模型卡片上的「编辑」调整各模型参数；左侧供应商配置仍可随时修改和保存，切换来源不会重启运行中的实例。"
                : "当前部署来源：供应商配置。下方参数用于统一推理设置；可随时编辑并保存，点击右上「部署」后生效。";
        }

        updateButtons = () =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var ready = !_basaltEditorBusy;
            var runningNow = IsManagedRunning();

            browse.IsEnabled = ready;
            supplierForm.SetEnabled(ready);
            update.IsEnabled = ready && supplierForm.HasUnsavedEdits();
            BasaltAddModelButton.IsEnabled = ready;

            BasaltSourceProviderButton.IsEnabled = ready;
            BasaltSourceModelButton.IsEnabled = ready;
            BasaltSourceProviderButton.IsChecked = !useModelConfig;
            BasaltSourceModelButton.IsChecked = useModelConfig;

            BasaltDeployToggleButton.Content = runningNow ? "卸载" : "部署";
            BasaltDeployToggleButton.Style = runningNow
                ? null
                : (Style)Application.Current.Resources["AccentButtonStyle"];
            AutomationProperties.SetName(BasaltDeployToggleButton, runningNow ? "卸载运行中的 Basalt 模型" : "部署 Basalt 模型");
            BasaltDeployToggleButton.IsEnabled = runningNow
                ? ready
                : (ready && GetBasaltManager() is not null && executable.Text.Length > 0 && HasLaunchModels() && HasActiveLaunchModel());
            ToolTipService.SetToolTip(BasaltDeployToggleButton, runningNow
                ? "卸载当前运行中的 Basalt 实例"
                : executable.Text.Length == 0
                    ? "请先在底部选择 basalt.exe"
                    : !HasLaunchModels()
                        ? "请先在右侧添加至少一个 .basalt 模型"
                        : !HasActiveLaunchModel()
                            ? "请先在右侧开启要部署的模型"
                            : "使用上方选定的配置来源部署并验证当前模型");

            retrySync.Visibility = runningNow && SyncPending() ? Visibility.Visible : Visibility.Collapsed;
            retrySync.IsEnabled = ready;

            refreshCards();
            if (ready) UpdateRuntimeSummary(runningNow);
        };

        _basaltHasDraft = HasDraft;
        _basaltDiscardDraft = () =>
        {
            executable.Text = baselinePath;
            supplierForm.ResetToBaseline();
            updateButtons();
        };
        _basaltRefreshRuntimeState = () => updateButtons();
        _basaltRefreshPendingCards = refreshCards;
        _basaltOnActiveModelChanged = async newActiveAlias =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var previousActive = activeAlias;
            activeAlias = newActiveAlias;
            if (!await PersistSetupAsync())
                activeAlias = previousActive;
            updateButtons();
        };
        _basaltNotifyLockedToggle = () =>
        {
            Report("请先在左侧点击「卸载」关闭当前实例，再切换模型。");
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
        }

        BasaltManagedEditorHost.Content = body;
        updateButtons();
        await EnsureDraftModelsSyncedAsync();
        if (ReferenceEquals(BasaltManagedEditorHost.Content, body) && _currentProviderId == provider.Id)
            updateButtons();
    }
}

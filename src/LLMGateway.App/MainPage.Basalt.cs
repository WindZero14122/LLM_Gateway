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
        string Advanced,
        string GpuMode = "",
        string GpuShare = "");

    private sealed class BasaltModelEditSession(
        UIElement root,
        Action<string, bool> setStatus,
        Func<Task<BasaltModelSaveResult>> saveAsync)
    {
        public UIElement Root { get; } = root;
        public void SetError(string message) => setStatus(message, true);
        public Func<Task<BasaltModelSaveResult>> SaveAsync { get; } = saveAsync;
    }

    private static StackPanel CreateLabeledField(Control control, string description)
    {
        ToolTipService.SetToolTip(control, description);
        return new StackPanel
        {
            Spacing = 2,
            Children =
            {
                control,
                new TextBlock
                {
                    Text = description,
                    FontSize = 12,
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };
    }

    private sealed class BasaltDynamicGroupHost
    {
        private sealed class FieldBinding(
            BasaltParameterSpec spec,
            Control control,
            Func<string> readText,
            Func<double> readNumber,
            Action<JsonNode?> writeValue)
        {
            public BasaltParameterSpec Spec { get; } = spec;
            public Control Control { get; } = control;
            public Func<string> ReadText { get; } = readText;
            public Func<double> ReadNumber { get; } = readNumber;
            public Action<JsonNode?> WriteValue { get; } = writeValue;
            public string BaselineText { get; set; } = "";
            public double BaselineNumber { get; set; } = double.NaN;

            public void CaptureBaseline()
            {
                BaselineText = ReadText();
                BaselineNumber = ReadNumber();
            }

            public bool IsDirty()
            {
                var currentNumber = ReadNumber();
                var numberChanged = !(double.IsNaN(currentNumber) && double.IsNaN(BaselineNumber)) &&
                    !currentNumber.Equals(BaselineNumber);
                return numberChanged || !string.Equals(ReadText(), BaselineText, StringComparison.Ordinal);
            }
        }

        private readonly BasaltParameterGroupSpec _group;
        private readonly string _automationIdPrefix;
        private readonly Action _onFieldChanged;
        private readonly Func<JsonObject> _getCurrentObject;
        private readonly List<FieldBinding> _fields = [];
        private bool _materialized;
        private bool _loading;
        private bool _enabled;

        public BasaltDynamicGroupHost(
            BasaltParameterGroupSpec group,
            string automationIdPrefix,
            Action onFieldChanged,
            Func<JsonObject> getCurrentObject,
            Func<bool> getEnabled)
        {
            _group = group;
            _automationIdPrefix = automationIdPrefix;
            _onFieldChanged = onFieldChanged;
            _getCurrentObject = getCurrentObject;
            _enabled = getEnabled();

            Expander = new Expander
            {
                Header = group.Title,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false
            };
            Expander.Expanding += (_, _) => EnsureMaterialized();
        }

        public Expander Expander { get; }

        public int CountActive(JsonObject source)
            => _group.Parameters.Count(spec => BasaltParameterValueCodec.FindPropertyValue(source, spec.Key) is not null);

        public void Load(JsonObject source)
        {
            var activeCount = CountActive(source);
            Expander.Header = activeCount > 0 ? $"{_group.Title}（已设 {activeCount} 项）" : _group.Title;
            if (!_materialized) return;

            _loading = true;
            try
            {
                foreach (var field in _fields)
                {
                    field.WriteValue(BasaltParameterValueCodec.FindPropertyValue(source, field.Spec.Key));
                    field.CaptureBaseline();
                }
            }
            finally
            {
                _loading = false;
            }
        }

        public bool HasEdits() => _materialized && _fields.Any(field => field.IsDirty());

        public void SetEnabled(bool enabled)
        {
            _enabled = enabled;
            if (!_materialized) return;
            foreach (var field in _fields) field.Control.IsEnabled = enabled;
        }

        public bool TryApplyEdits(JsonObject target, string sectionName, out string? errorMessage)
        {
            errorMessage = null;
            if (!_materialized) return true;

            foreach (var field in _fields)
            {
                if (!field.IsDirty()) continue;
                if (!BasaltParameterValueCodec.TryBuildJsonNode(
                        field.Spec, sectionName, field.ReadText(), field.ReadNumber(),
                        out var node, out errorMessage))
                {
                    return false;
                }

                if (node is null) BasaltParameterValueCodec.RemoveProperty(target, field.Spec.Key);
                else BasaltParameterValueCodec.SetProperty(target, field.Spec.Key, node);
            }

            return true;
        }

        private void EnsureMaterialized()
        {
            if (_materialized) return;
            _materialized = true;

            var panel = new StackPanel { Spacing = 8 };
            if (!string.IsNullOrWhiteSpace(_group.Description))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = _group.Description,
                    FontSize = 12,
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            var current = _getCurrentObject();
            _loading = true;
            try
            {
                foreach (var spec in _group.Parameters)
                {
                    var binding = BuildField(spec);
                    AutomationProperties.SetAutomationId(binding.Control, _automationIdPrefix + spec.Key);
                    binding.Control.IsEnabled = _enabled;
                    binding.WriteValue(BasaltParameterValueCodec.FindPropertyValue(current, spec.Key));
                    binding.CaptureBaseline();
                    _fields.Add(binding);
                    panel.Children.Add(CreateLabeledField(binding.Control, spec.Description));
                }
            }
            finally
            {
                _loading = false;
            }

            Expander.Content = panel;
        }

        private FieldBinding BuildField(BasaltParameterSpec spec)
        {
            switch (spec.Kind)
            {
                case BasaltParameterControlKind.Choice:
                case BasaltParameterControlKind.IntChoice:
                {
                    var combo = new ComboBox { Header = spec.Label, HorizontalAlignment = HorizontalAlignment.Stretch };
                    var choices = spec.Choices ?? [new("", "默认")];
                    foreach (var choice in choices)
                        combo.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Value });
                    combo.SelectedIndex = 0;
                    var knownCount = combo.Items.Count;
                    combo.SelectionChanged += (_, _) => { if (!_loading) _onFieldChanged(); };
                    return new FieldBinding(
                        spec,
                        combo,
                        readText: () => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
                        readNumber: static () => double.NaN,
                        writeValue: node =>
                        {
                            var value = BasaltParameterValueCodec.FormatAsText(node);
                            while (combo.Items.Count > knownCount) combo.Items.RemoveAt(combo.Items.Count - 1);
                            var match = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                                string.Equals((string)item.Tag, value, StringComparison.OrdinalIgnoreCase));
                            if (match is null)
                            {
                                match = new ComboBoxItem { Content = "当前自定义值：" + value, Tag = value };
                                combo.Items.Add(match);
                            }
                            combo.SelectedItem = match;
                        });
                }

                case BasaltParameterControlKind.TriBool:
                {
                    var combo = new ComboBox { Header = spec.Label, HorizontalAlignment = HorizontalAlignment.Stretch };
                    combo.Items.Add(new ComboBoxItem { Content = "默认", Tag = "" });
                    combo.Items.Add(new ComboBoxItem { Content = "开启（true）", Tag = "true" });
                    combo.Items.Add(new ComboBoxItem { Content = "关闭（false）", Tag = "false" });
                    combo.SelectedIndex = 0;
                    var knownCount = combo.Items.Count;
                    combo.SelectionChanged += (_, _) => { if (!_loading) _onFieldChanged(); };
                    return new FieldBinding(
                        spec,
                        combo,
                        readText: () => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
                        readNumber: static () => double.NaN,
                        writeValue: node =>
                        {
                            var value = BasaltParameterValueCodec.FormatTriBool(node);
                            while (combo.Items.Count > knownCount) combo.Items.RemoveAt(combo.Items.Count - 1);
                            var match = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                                string.Equals((string)item.Tag, value, StringComparison.OrdinalIgnoreCase));
                            if (match is null)
                            {
                                match = new ComboBoxItem { Content = "当前自定义值：" + value, Tag = value };
                                combo.Items.Add(match);
                            }
                            combo.SelectedItem = match;
                        });
                }

                case BasaltParameterControlKind.Integer:
                case BasaltParameterControlKind.Decimal:
                {
                    var numberBox = new NumberBox
                    {
                        Header = spec.Label,
                        PlaceholderText = spec.Placeholder ?? "留空使用默认值",
                        Minimum = spec.Min ?? double.NegativeInfinity,
                        Maximum = spec.Max ?? double.PositiveInfinity,
                        SmallChange = spec.Step ?? (spec.Kind == BasaltParameterControlKind.Integer ? 1 : 0.1),
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    numberBox.ValueChanged += (_, _) => { if (!_loading) _onFieldChanged(); };
                    return new FieldBinding(
                        spec,
                        numberBox,
                        readText: static () => "",
                        readNumber: () => numberBox.Value,
                        writeValue: node =>
                        {
                            if (spec.Kind == BasaltParameterControlKind.Integer)
                                numberBox.Value = BasaltParameterValueCodec.TryReadInt(node, out var intVal) ? intVal : double.NaN;
                            else
                                numberBox.Value = BasaltParameterValueCodec.TryReadDouble(node, out var dblVal) ? dblVal : double.NaN;
                        });
                }

                default:
                {
                    var textBox = new TextBox
                    {
                        Header = spec.Label,
                        PlaceholderText = spec.Placeholder ?? "留空使用默认值",
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    textBox.TextChanged += (_, _) => { if (!_loading) _onFieldChanged(); };
                    return new FieldBinding(
                        spec,
                        textBox,
                        readText: () => textBox.Text,
                        readNumber: static () => double.NaN,
                        writeValue: node => textBox.Text = BasaltParameterValueCodec.FormatAsText(node));
                }
            }
        }
    }

    private sealed class BasaltParameterForm
    {
        private const string VisionGpuChoice = "\u0000gpu";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly ComboBox _context;
        private readonly ComboBox _gpu;
        private readonly ComboBox _gpuMode;
        private readonly TextBox _gpuShare;
        private readonly ComboBox _kv;
        private readonly ComboBox _vision;
        private readonly NumberBox _visionGpu;
        private readonly NumberBox _running;
        private readonly NumberBox _spec;
        private readonly StackPanel _gpuModeField;
        private readonly StackPanel _gpuShareField;
        private readonly StackPanel _visionGpuField;
        private readonly Control[] _structuredFields;
        private readonly BasaltDynamicGroupHost[] _lowFrequencyGroups;
        private readonly int _contextChoices;
        private readonly int _gpuChoices;
        private readonly int _gpuModeChoices;
        private readonly int _kvChoices;
        private readonly int _visionChoices;
        private readonly Action _onChanged;

        private bool _loading;
        private bool _jsonValid = true;
        private bool _enabled = true;
        private string _baselineJson = "{}";
        private string _loadedJson = "{}";
        private JsonObject _currentObject = new();
        private (string Context, string Kv, string Gpu, string GpuMode, string GpuShare, string Vision, double Slots, double Spec) _loadedFields;

        public BasaltParameterForm(
            string advancedHeader,
            BasaltFormAutomationIds ids,
            Action onChanged,
            string dynamicIdPrefix = "BasaltEngine_",
            double advancedMinHeight = 140,
            double advancedMaxHeight = 280)
        {
            _onChanged = onChanged;

            _context = CreateChoice("上下文上限", [("", "默认"), .. ModelContextWindowTiers.Options.Select(
                tier => (tier.TokenCount.ToString(CultureInfo.InvariantCulture), tier.Label.ToUpperInvariant()))]);

            _kv = CreateChoice("KV 格式", ("", "默认"), ("fp16", "FP16"), ("int8", "INT8"), ("fp8", "FP8"),
                ("nvfp4", "NVFP4"), ("q4_0", "Q4_0"), ("k8v4", "K8V4"), ("k8v5", "K8V5（实验）"));

            _gpu = CreateChoice("GPU", ("", "默认"), ("0", "GPU 0"), ("1", "GPU 1"),
                ("0,1", "GPU 0 和 1"), ("all", "所有 GPU"));

            _gpuMode = CreateChoice("GPU 分工模式", ("", "默认（单卡无需设置）"), ("peer", "对等（peer）"),
                ("split", "分层切分（split）"), ("tensor", "张量并行（tensor）"), ("pool", "多实例池（pool）"));

            _gpuShare = new TextBox
            {
                Header = "GPU 权重比例（可选，如 3,1）",
                PlaceholderText = "留空按模式默认分配"
            };

            _vision = CreateChoice("视觉模式", ("", "默认"), ("off", "关闭（off）"),
                ("dynamic", "动态（dynamic）"), ("cpu", "CPU"), (VisionGpuChoice, "指定 GPU"));

            _visionGpu = new NumberBox
            {
                Header = "视觉 GPU 编号",
                Minimum = 0,
                Maximum = int.MaxValue,
                PlaceholderText = "从 0 开始"
            };
            _running = new NumberBox { Header = "并发槽（留空用默认值）", Minimum = 1, Maximum = 64 };
            _spec = new NumberBox { Header = "推测解码步数（0 关闭，留空用默认值）", Minimum = 0, Maximum = 128 };

            _gpuModeField = CreateLabeledField(_gpuMode, BasaltParameterCatalog.HighFrequencyDescriptions["gpu-mode"]);
            _gpuModeField.Visibility = Visibility.Collapsed;
            _gpuShareField = CreateLabeledField(_gpuShare, BasaltParameterCatalog.HighFrequencyDescriptions["gpu-share"]);
            _gpuShareField.Visibility = Visibility.Collapsed;
            _visionGpuField = CreateLabeledField(_visionGpu, BasaltParameterCatalog.HighFrequencyDescriptions["vision-gpu"]);
            _visionGpuField.Visibility = Visibility.Collapsed;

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
            if (!string.IsNullOrEmpty(ids.GpuMode))
                AutomationProperties.SetAutomationId(_gpuMode, ids.GpuMode);
            if (!string.IsNullOrEmpty(ids.GpuShare))
                AutomationProperties.SetAutomationId(_gpuShare, ids.GpuShare);
            AutomationProperties.SetAutomationId(_kv, ids.Kv);
            AutomationProperties.SetAutomationId(_vision, ids.Vision);
            AutomationProperties.SetAutomationId(_visionGpu, ids.VisionGpu);
            AutomationProperties.SetAutomationId(_running, ids.Running);
            AutomationProperties.SetAutomationId(_spec, ids.Spec);
            AutomationProperties.SetAutomationId(AdvancedBox, ids.Advanced);

            _structuredFields = [_context, _gpu, _gpuMode, _gpuShare, _kv, _vision, _visionGpu, _running, _spec];
            _contextChoices = _context.Items.Count;
            _gpuChoices = _gpu.Items.Count;
            _gpuModeChoices = _gpuMode.Items.Count;
            _kvChoices = _kv.Items.Count;
            _visionChoices = _vision.Items.Count;

            FieldsPanel = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    CreateLabeledField(_context, BasaltParameterCatalog.HighFrequencyDescriptions["max-context"]),
                    CreateLabeledField(_gpu, BasaltParameterCatalog.HighFrequencyDescriptions["gpu"]),
                    _gpuModeField,
                    _gpuShareField,
                    CreateLabeledField(_kv, BasaltParameterCatalog.HighFrequencyDescriptions["kv"]),
                    CreateLabeledField(_vision, BasaltParameterCatalog.HighFrequencyDescriptions["vision"]),
                    _visionGpuField,
                    CreateLabeledField(_running, BasaltParameterCatalog.HighFrequencyDescriptions["max-running"]),
                    CreateLabeledField(_spec, BasaltParameterCatalog.HighFrequencyDescriptions["spec"])
                }
            };

            _lowFrequencyGroups = BasaltParameterCatalog.EngineLowFrequencyGroups
                .Select(group => new BasaltDynamicGroupHost(
                    group,
                    dynamicIdPrefix,
                    HandleFieldsChanged,
                    () => _currentObject,
                    () => _enabled && _jsonValid))
                .ToArray();
            LowFrequencyPanel = new StackPanel { Spacing = 6 };
            foreach (var group in _lowFrequencyGroups) LowFrequencyPanel.Children.Add(group.Expander);

            _context.SelectionChanged += (_, _) => HandleFieldsChanged();
            _gpu.SelectionChanged += (_, _) =>
            {
                UpdateMultiGpuVisibility();
                HandleFieldsChanged();
            };
            _gpuMode.SelectionChanged += (_, _) =>
            {
                UpdateMultiGpuVisibility();
                HandleFieldsChanged();
            };
            _gpuShare.TextChanged += (_, _) =>
            {
                UpdateMultiGpuVisibility();
                HandleFieldsChanged();
            };
            _kv.SelectionChanged += (_, _) => HandleFieldsChanged();
            _vision.SelectionChanged += (_, _) =>
            {
                _visionGpuField.Visibility = ChoiceValue(_vision) == VisionGpuChoice ? Visibility.Visible : Visibility.Collapsed;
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
                if (_loading || (_jsonValid && AdvancedBox.Text == _loadedJson)) return;
                if (TryParseObject(AdvancedBox.Text, out var parsed))
                {
                    LoadFieldsFromObject(parsed);
                    _loadedJson = AdvancedBox.Text;
                    _jsonValid = true;
                    SetEnabled(_enabled);
                }
                else
                {
                    _jsonValid = false;
                    foreach (var field in _structuredFields) field.IsEnabled = false;
                    foreach (var group in _lowFrequencyGroups) group.SetEnabled(false);
                }
                // TextChanged already recorded the edit. Opening the failure dialog
                // must not create another revision merely because focus moved.
            };
        }

        public StackPanel FieldsPanel { get; }
        public StackPanel LowFrequencyPanel { get; }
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

        public void MarkSaved() => _baselineJson = AdvancedBox.Text;

        public bool HasFieldEdits() => _jsonValid && (!ReadFields().Equals(_loadedFields) || _lowFrequencyGroups.Any(group => group.HasEdits()));

        public bool HasUnsavedEdits() => HasFieldEdits() || AdvancedBox.Text != _baselineJson;

        public void SetEnabled(bool enabled)
        {
            _enabled = enabled;
            AdvancedBox.IsEnabled = enabled;
            foreach (var field in _structuredFields)
                field.IsEnabled = enabled && _jsonValid;
            foreach (var group in _lowFrequencyGroups)
                group.SetEnabled(enabled && _jsonValid);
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
                    if (edited.Context.Length == 0) RemoveProperty(root, "max-context");
                    else SetProperty(root, "max-context", int.Parse(edited.Context, CultureInfo.InvariantCulture));
                }
                if (!edited.Slots.Equals(_loadedFields.Slots)) PutNumber("max-running", edited.Slots);
                if (!edited.Spec.Equals(_loadedFields.Spec)) PutNumber("spec", edited.Spec);
                if (edited.Kv != _loadedFields.Kv) PutText("kv", edited.Kv);
                if (edited.Gpu != _loadedFields.Gpu) PutText("gpu", edited.Gpu);
                if (edited.GpuMode != _loadedFields.GpuMode) PutText("gpu-mode", edited.GpuMode);
                if (edited.GpuShare != _loadedFields.GpuShare) PutGpuShare(root, edited.GpuShare);
                if (edited.Vision != _loadedFields.Vision)
                {
                    if (edited.Vision == VisionGpuChoice)
                    {
                        errorMessage = "请输入从 0 开始的视觉 GPU 整数编号。";
                        return false;
                    }
                    if (int.TryParse(edited.Vision, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue))
                        SetProperty(root, "vision", indexValue);
                    else
                        PutText("vision", edited.Vision);
                }

                foreach (var group in _lowFrequencyGroups)
                {
                    if (!group.TryApplyEdits(root, sectionName, out errorMessage))
                        return false;
                }

                Load(root, resetBaseline: false);
                staged = root;
                return true;

                void PutText(string name, string value)
                {
                    if (string.IsNullOrWhiteSpace(value)) RemoveProperty(root, name);
                    else SetProperty(root, name, value.Trim());
                }

                void PutNumber(string name, double value)
                {
                    if (double.IsNaN(value)) RemoveProperty(root, name);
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
                        SetProperty(root, name, checked((int)value));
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
                if (edited.Context.Length == 0) RemoveProperty(copy, "max-context");
                else if (int.TryParse(edited.Context, NumberStyles.None, CultureInfo.InvariantCulture, out var ctx))
                    SetProperty(copy, "max-context", ctx);
            }
            if (!edited.Slots.Equals(_loadedFields.Slots))
            {
                if (double.IsNaN(edited.Slots)) RemoveProperty(copy, "max-running");
                else if (double.IsInteger(edited.Slots) && edited.Slots is >= int.MinValue and <= int.MaxValue)
                    SetProperty(copy, "max-running", checked((int)edited.Slots));
                else return false;
            }
            if (!edited.Spec.Equals(_loadedFields.Spec))
            {
                if (double.IsNaN(edited.Spec)) RemoveProperty(copy, "spec");
                else if (double.IsInteger(edited.Spec) && edited.Spec is >= int.MinValue and <= int.MaxValue)
                    SetProperty(copy, "spec", checked((int)edited.Spec));
                else return false;
            }
            if (edited.Kv != _loadedFields.Kv)
            {
                if (string.IsNullOrWhiteSpace(edited.Kv)) RemoveProperty(copy, "kv");
                else SetProperty(copy, "kv", edited.Kv.Trim());
            }
            if (edited.Gpu != _loadedFields.Gpu)
            {
                if (string.IsNullOrWhiteSpace(edited.Gpu)) RemoveProperty(copy, "gpu");
                else SetProperty(copy, "gpu", edited.Gpu.Trim());
            }
            if (edited.GpuMode != _loadedFields.GpuMode)
            {
                if (string.IsNullOrWhiteSpace(edited.GpuMode)) RemoveProperty(copy, "gpu-mode");
                else SetProperty(copy, "gpu-mode", edited.GpuMode.Trim());
            }
            if (edited.GpuShare != _loadedFields.GpuShare)
            {
                try { PutGpuShare(copy, edited.GpuShare); }
                catch (JsonException) { return false; }
            }
            if (edited.Vision != _loadedFields.Vision)
            {
                if (edited.Vision == VisionGpuChoice) return false;
                if (string.IsNullOrWhiteSpace(edited.Vision)) RemoveProperty(copy, "vision");
                else if (int.TryParse(edited.Vision, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue))
                    SetProperty(copy, "vision", indexValue);
                else
                    SetProperty(copy, "vision", edited.Vision.Trim());
            }

            foreach (var group in _lowFrequencyGroups)
            {
                if (!group.TryApplyEdits(copy, "preview", out _))
                    return false;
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
                _currentObject = row.DeepClone().AsObject();
                var contextValue = FindPropertyValue(row, "max-context");
                SelectChoice(_context, double.IsNaN(ReadNumber(contextValue))
                    ? ""
                    : ReadNumber(contextValue).ToString(CultureInfo.InvariantCulture), _contextChoices);
                SelectChoice(_kv, BasaltParameterValueCodec.FormatAsText(FindPropertyValue(row, "kv")), _kvChoices);
                SelectChoice(_gpu, BasaltParameterValueCodec.FormatAsText(FindPropertyValue(row, "gpu")), _gpuChoices);
                SelectChoice(_gpuMode, BasaltParameterValueCodec.FormatAsText(FindPropertyValue(row, "gpu-mode")), _gpuModeChoices);
                _gpuShare.Text = BasaltParameterValueCodec.FormatAsText(FindPropertyValue(row, "gpu-share"));

                var visionValue = BasaltParameterValueCodec.FormatAsText(FindPropertyValue(row, "vision"));
                var hasIndex = int.TryParse(visionValue, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue);
                _visionGpu.Value = hasIndex ? indexValue : double.NaN;
                SelectChoice(_vision, hasIndex ? VisionGpuChoice : visionValue, _visionChoices);
                _visionGpuField.Visibility = hasIndex ? Visibility.Visible : Visibility.Collapsed;

                _running.Value = ReadNumber(FindPropertyValue(row, "max-running"));
                _spec.Value = ReadNumber(FindPropertyValue(row, "spec"));
                UpdateMultiGpuVisibility();
                foreach (var group in _lowFrequencyGroups) group.Load(row);
                _loadedFields = ReadFields();
                AdvancedBox.IsReadOnly = false;
            }
            finally
            {
                _loading = false;
            }

            static double ReadNumber(JsonNode? node)
                => BasaltParameterValueCodec.TryReadInt(node, out var parsed) ? parsed : double.NaN;
        }

        private void UpdateMultiGpuVisibility()
        {
            var gpu = ChoiceValue(_gpu).Trim();
            var isMulti = string.Equals(gpu, "all", StringComparison.OrdinalIgnoreCase) ||
                gpu.Contains(',', StringComparison.Ordinal);
            var visibility = isMulti ||
                !string.IsNullOrEmpty(ChoiceValue(_gpuMode)) ||
                !string.IsNullOrWhiteSpace(_gpuShare.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
            _gpuModeField.Visibility = visibility;
            _gpuShareField.Visibility = visibility;
        }

        private static JsonNode? FindPropertyValue(JsonObject obj, string name)
            => BasaltParameterValueCodec.FindPropertyValue(obj, name);

        private static void RemoveProperty(JsonObject obj, string name)
            => BasaltParameterValueCodec.RemoveProperty(obj, name);

        private static void SetProperty(JsonObject obj, string canonicalName, JsonNode value)
            => BasaltParameterValueCodec.SetProperty(obj, canonicalName, value);

        private static void PutGpuShare(JsonObject obj, string raw)
        {
            var spec = new BasaltParameterSpec("gpu-share", "GPU 权重比例", "", BasaltParameterControlKind.GpuShare, BasaltParameterScope.EngineOrModel);
            if (!BasaltParameterValueCodec.TryBuildJsonNode(spec, "gpu-share", raw, double.NaN, out var node, out var error))
                throw new JsonException(error ?? "gpu-share JSON 格式无效。");
            if (node is null) RemoveProperty(obj, "gpu-share");
            else SetProperty(obj, "gpu-share", node);
        }

        private (string Context, string Kv, string Gpu, string GpuMode, string GpuShare, string Vision, double Slots, double Spec) ReadFields()
            => (ChoiceValue(_context), ChoiceValue(_kv), ChoiceValue(_gpu), ChoiceValue(_gpuMode), _gpuShare.Text.Trim(), ReadVisionValue(), _running.Value, _spec.Value);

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
            var index = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                string.Equals((string)item.Tag, value, StringComparison.OrdinalIgnoreCase));
            if (index is null)
            {
                index = new ComboBoxItem { Content = "当前自定义值：" + value, Tag = value };
                box.Items.Add(index);
            }
            box.SelectedItem = index;
        }
    }

    private sealed class BasaltServerForm
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly BasaltDynamicGroupHost[] _groups;
        private readonly Action _onChanged;
        private bool _loading;
        private bool _jsonValid = true;
        private bool _enabled = true;
        private string _baselineJson = "{}";
        private string _loadedJson = "{}";
        private JsonObject _currentObject = new();

        public BasaltServerForm(Action onChanged)
        {
            _onChanged = onChanged;
            _groups = BasaltParameterCatalog.ServerGroups
                .Select(group => new BasaltDynamicGroupHost(
                    group,
                    "BasaltServer_",
                    HandleFieldsChanged,
                    () => _currentObject,
                    () => _enabled && _jsonValid))
                .ToArray();

            var groupsPanel = new StackPanel { Spacing = 6 };
            foreach (var group in _groups) groupsPanel.Children.Add(group.Expander);

            GroupsExpander = new Expander
            {
                Header = "全局服务参数（server）",
                Content = groupsPanel,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false
            };

            AdvancedBox = new TextBox
            {
                Header = "Basalt 服务 JSON（server，全局共享）",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 100,
                MaxHeight = 220,
                MaxLength = 262_144
            };
            AutomationProperties.SetAutomationId(AdvancedBox, "BasaltServerAdvancedConfiguration");

            var serverHint = new TextBlock
            {
                Text = "用于设置 Basalt 的 server 专属参数（也可在上方「全局服务参数」折叠菜单中图形化调节）。host、port、image-remote-only、totals-file 及保留项由网关强制管理。",
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap
            };
            AdvancedExpander = new Expander
            {
                Header = "高级 JSON（server，全局共享）",
                Content = new StackPanel { Spacing = 6, Children = { serverHint, AdvancedBox } },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false
            };

            AdvancedBox.TextChanged += (_, _) =>
            {
                if (!_loading) _onChanged();
            };
            AdvancedBox.LostFocus += (_, _) =>
            {
                if (_loading || (_jsonValid && AdvancedBox.Text == _loadedJson)) return;
                if (TryParseServerObject(AdvancedBox.Text, out var parsed))
                {
                    LoadGroups(parsed);
                    _loadedJson = AdvancedBox.Text;
                    _jsonValid = true;
                    SetEnabled(_enabled);
                }
                else
                {
                    _jsonValid = false;
                    foreach (var group in _groups) group.SetEnabled(false);
                }
            };
        }

        public Expander GroupsExpander { get; }
        public Expander AdvancedExpander { get; }
        public TextBox AdvancedBox { get; }

        public void Load(JsonObject serverObj, bool resetBaseline = false)
        {
            var formatted = serverObj.ToJsonString(JsonOptions);
            _loading = true;
            try
            {
                AdvancedBox.Text = formatted;
            }
            finally
            {
                _loading = false;
            }
            LoadGroups(serverObj);
            _loadedJson = formatted;
            _jsonValid = true;
            if (resetBaseline) _baselineJson = formatted;
        }

        public void MarkSaved() => _baselineJson = AdvancedBox.Text;

        public bool HasFieldEdits() => _jsonValid && _groups.Any(group => group.HasEdits());

        public bool HasUnsavedEdits() => HasFieldEdits() || AdvancedBox.Text != _baselineJson;

        public void SetEnabled(bool enabled)
        {
            _enabled = enabled;
            AdvancedBox.IsEnabled = enabled;
            foreach (var group in _groups) group.SetEnabled(enabled && _jsonValid);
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
                errorMessage = "高级 JSON（server）格式无效，请修正后再保存。";
                return false;
            }

            if (!HasFieldEdits())
            {
                staged = root;
                return true;
            }

            try
            {
                foreach (var group in _groups)
                {
                    if (!group.TryApplyEdits(root, sectionName, out errorMessage))
                        return false;
                }
                Load(root, resetBaseline: false);
                staged = root;
                return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or OverflowException)
            {
                errorMessage = "无法写入 server 配置，请检查参数格式和高级 JSON。";
                return false;
            }
        }

        private void HandleFieldsChanged()
        {
            if (_loading) return;
            AdvancedBox.IsReadOnly = HasFieldEdits();
            _onChanged();
        }

        private void LoadGroups(JsonObject source)
        {
            _loading = true;
            try
            {
                _currentObject = source.DeepClone().AsObject();
                var totalActive = 0;
                foreach (var group in _groups)
                {
                    group.Load(source);
                    totalActive += group.CountActive(source);
                }
                GroupsExpander.Header = totalActive > 0
                    ? $"全局服务参数（server，已设 {totalActive} 项）"
                    : "全局服务参数（server）";
                AdvancedBox.IsReadOnly = false;
            }
            finally
            {
                _loading = false;
            }
        }

        private static bool TryParseServerObject(string text, out JsonObject parsed)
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
    private Func<Task<bool>>? _basaltFlushDraft;
    private Action? _basaltDiscardDraft;
    private Action? _basaltRefreshRuntimeState;
    private Action? _basaltRefreshPendingCards;
    private Func<Task>? _basaltAddModel;
    private Func<string, Task>? _basaltRemoveModel;
    private Func<StoredProviderModel, bool, Task<bool>>? _basaltOnActiveModelChanged;
    private Action? _basaltNotifyLockedToggle;
    private Func<bool, Task>? _basaltSetUseModelConfiguration;
    private Func<Task>? _basaltToggleDeploy;
    private Func<StoredProviderModel, BasaltModelEditSession?>? _basaltCreateModelEditSession;

    private void ResetBasaltEditor()
    {
        _basaltEditorProviderId = null;
        _basaltHasDraft = null;
        _basaltFlushDraft = null;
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
        if (_basaltFlushDraft is not { } flush) return false;
        var saved = await flush();
        if (_basaltEditorBusy || !ReferenceEquals(flush, _basaltFlushDraft)) return false;
        if (saved) return _basaltHasDraft?.Invoke() != true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Basalt 配置未能保存",
            Content = "请检查参数和数据目录，或放弃本次修改后离开。",
            PrimaryButtonText = "放弃修改",
            CloseButtonText = "继续编辑",
            DefaultButton = ContentDialogButton.Close
        };
        if (await GatewayDialog.ShowWorkAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return false;
        if (_basaltEditorBusy || !ReferenceEquals(flush, _basaltFlushDraft)) return false;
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
        var lastAppliedJson = current?.ConfigurationJson ?? BasaltManagedConfiguration.InitialProfilesJson;
        var lastAppliedUseModelConfig = current?.UseModelConfiguration;
        var activeAlias = effective?.ActiveModelAlias;
        var useModelConfig = effective?.UseModelConfiguration ?? false;
        var migratedEngineScopes = effective?.MigratedEngineScopesJson;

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

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(status, "BasaltManagedStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var supplierError = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(supplierError, "BasaltSupplierError");
        AutomationProperties.SetLiveSetting(supplierError, AutomationLiveSetting.Polite);

        void ReportSupplierError(string text)
        {
            supplierError.Text = text;
            supplierError.Visibility = Visibility.Visible;
            RaiseLiveRegionChanged(supplierError);
        }

        var progress = new ProgressRing
        {
            Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left,
            IsActive = false, Visibility = Visibility.Collapsed
        };
        var runtimeAction = BasaltRuntimeAction.None;

        void Report(string text)
        {
            status.Text = text;
            status.Visibility = Visibility.Visible;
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

        static JsonObject ExtractServer(string configJson)
        {
            if (BasaltManagedConfiguration.TryReadDraft(configJson, out var parsed) && parsed["server"] is JsonObject srv)
                return srv.DeepClone().AsObject();
            if (TryParseJsonObject(configJson, out var fallbackRoot) && fallbackRoot["server"] is JsonObject fallbackSrv)
                return fallbackSrv.DeepClone().AsObject();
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

        Action supplierChanged = static () => { };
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
                Advanced: "BasaltAdvancedConfiguration",
                GpuMode: "BasaltGpuMode",
                GpuShare: "BasaltGpuShare"),
            onChanged: () => supplierChanged(),
            dynamicIdPrefix: "BasaltEngine_");
        supplierForm.Load(ExtractEngine(lastSavedJson), resetBaseline: true);

        var serverForm = new BasaltServerForm(onChanged: () => supplierChanged());
        serverForm.Load(ExtractServer(lastSavedJson), resetBaseline: true);

        BasaltManagedConfiguration CurrentSetup() =>
            new(executable.Text, lastSavedJson, activeAlias, useModelConfig, migratedEngineScopes);

        Task<bool> PersistSetupAsync(string? nextConfigJson = null, bool? nextUseModelConfig = null) =>
            PersistCandidateAsync(CurrentSetup() with
            {
                ConfigurationJson = nextConfigJson ?? lastSavedJson,
                UseModelConfiguration = nextUseModelConfig ?? useModelConfig
            });

        async Task<bool> PersistCandidateAsync(BasaltManagedConfiguration candidate, Action<string>? onError = null)
        {
            try
            {
                await BasaltProcessManager.SaveSetupDraftAsync(_dataDirectories, provider.Id, candidate);
                baselinePath = candidate.ExecutablePath;
                lastSavedJson = candidate.ConfigurationJson;
                useModelConfig = candidate.UseModelConfiguration ?? false;
                refreshCards();
                return true;
            }
            catch (BasaltParameterException ex)
            {
                (onError ?? Report)(ex.Message);
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
            {
                (onError ?? Report)("配置未保存，当前选择仍保留在页面。请检查配置和数据目录后再试。");
                return false;
            }
        }

        JsonObject? StageSupplier()
        {
            if (supplierForm.TryStage("engine", out var stagedEngine, out var stageError))
                return stagedEngine;

            ReportSupplierError(stageError ?? "无法写入配置，请检查参数格式和高级 JSON。");
            return null;
        }

        JsonObject? StageServer()
        {
            if (serverForm.TryStage("server", out var stagedServer, out var stageError))
                return stagedServer;

            ReportSupplierError(stageError ?? "无法写入 server 配置，请检查参数格式和高级 JSON。");
            return null;
        }

        void MarkSupplierSaved()
        {
            supplierForm.MarkSaved();
            if (!serverForm.HasUnsavedEdits()) supplierError.Visibility = Visibility.Collapsed;
        }

        void MarkServerSaved()
        {
            serverForm.MarkSaved();
            if (!supplierForm.HasUnsavedEdits()) supplierError.Visibility = Visibility.Collapsed;
        }

        var deployment = new BasaltDeploymentCoordinator(
            CurrentSetup, supplierForm.HasUnsavedEdits, StageSupplier, MarkSupplierSaved,
            candidate => PersistCandidateAsync(candidate, ReportSupplierError), ReportSupplierError,
            serverForm.HasUnsavedEdits, StageServer, MarkServerSaved);
        var body = new StackPanel { Spacing = 14 };
        supplierChanged = () =>
        {
            _ = UiAsyncEventGuard.RunSafeAsync(() => deployment.AfterEditAsync(
                () => ReferenceEquals(BasaltManagedEditorHost.Content, body),
                () => Task.Delay(400)), "BasaltAutoSave", ShowAsyncEventFailure);
        };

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
            await PersistSetupAsync();
        }), ShowAsyncEventFailure);

        var executableRow = new Grid { ColumnSpacing = 8 };
        executableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        executableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(executable, 0);
        Grid.SetColumn(browse, 1);
        executableRow.Children.Add(executable);
        executableRow.Children.Add(browse);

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
                BasaltManagedConfiguration.AddDraftModel(root, path, inheritGlobalSettings: false);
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
                    var beautify = await EnsureModelNameBeautificationLoadedAsync();
                    await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                        "pm-" + Guid.NewGuid().ToString("N"), provider.Id, addedAlias,
                        ModelNameBeautificationSettings.FormatForStorage(addedAlias, beautify),
                        "{}", shouldEnable, existingModels.Length * 10 + 10, ContextWindowTokens: addedContext));
                    await AfterSaveAsync();
                }
            }
            catch (BasaltParameterException exception)
            {
                Report(exception.Message);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
            {
                Report("无法添加模型，当前配置未被替换。请检查模型文件和参数。");
            }
        });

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
        });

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
                    Advanced: "BasaltModelAdvancedConfiguration",
                    GpuMode: "BasaltModelGpuMode",
                    GpuShare: "BasaltModelGpuShare"),
                onChanged: static () => { },
                dynamicIdPrefix: "BasaltModel_",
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
            modelSection.Children.Add(modelForm.LowFrequencyPanel);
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

                // Drain in-flight form writes before deriving a new full profile from the modal editor.
                await deployment.FlushAsync();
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
                var beautify = await EnsureModelNameBeautificationLoadedAsync();
                await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                    "pm-" + Guid.NewGuid().ToString("N"), provider.Id, model.Alias,
                    ModelNameBeautificationSettings.FormatForStorage(model.Alias, beautify),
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
            await PersistSetupAsync(nextUseModelConfig: targetUseModel);
        });

        _basaltToggleDeploy = () =>
        {
            var unloadRequested = IsManagedRunning();
            return RunEditorActionAsync(() => ToggleDeploymentAsync(unloadRequested),
                unloadRequested ? BasaltRuntimeAction.Unload : BasaltRuntimeAction.Deploy);
        };

        async Task ToggleDeploymentAsync(bool unloadRequested)
        {
            if (GetBasaltManager() is not { } manager)
            {
                Report("请先启动网关。");
                return;
            }

            async Task UnloadAsync()
            {
                try
                {
                    await manager.StopAsync(provider.Id);
                }
                catch (InvalidOperationException)
                {
                    Report("实例仍在处理请求或暂不可达。请等待请求结束，再试卸载。");
                }
            }

            await deployment.ToggleAsync(unloadRequested, UnloadAsync, PreflightAsync, async saved =>
            {
                IReadOnlyList<BasaltManagedModel> available;
                try
                {
                    available = await manager.ApplyAsync(provider.Id, saved);
                }
                catch (Exception exception)
                {
                    Report("配置已保存，部署未完成。" + BasaltApplyErrorMessage(exception));
                    return;
                }

                _basaltCatalogSyncPending.Add(provider.Id);
                lastAppliedJson = saved.ConfigurationJson;
                lastAppliedUseModelConfig = saved.UseModelConfiguration;
                try
                {
                    await SyncCatalogAsync(available);
                }
                catch (Exception)
                {
                    Report("实例已部署，但模型列表未同步。可点「重试同步」，不必重新加载模型。");
                }
            }, IsManagedRunning);
        }

        async Task<bool> PreflightAsync()
        {
            if (!HasLaunchModels())
            {
                Report("请先点击右侧「添加模型文件」添加模型，再部署。");
                return false;
            }
            if (!HasActiveLaunchModel())
            {
                Report("请先在右侧开启一个要使用的模型。");
                return false;
            }
            if (HasPendingProviderDetails() && !await SaveCurrentProviderDetailsAsync())
            {
                Report("请先保存供应商设置，再部署托管配置。");
                return false;
            }
            if (!File.Exists(executable.Text))
            {
                Report("找不到 Basalt 程序。请重新选择 basalt.exe 后重试。");
                return false;
            }

            var activeModelEntry = Entries(BasaltManagedConfiguration.ReadDraft(lastSavedJson))
                .OfType<JsonObject>()
                .FirstOrDefault(entry => string.Equals(entry["alias"]?.GetValue<string>(), activeAlias, StringComparison.OrdinalIgnoreCase));
            var activeModelPath = activeModelEntry?["model"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(activeModelPath) || !File.Exists(activeModelPath))
            {
                Report("找不到当前启用模型的 .basalt 文件。请移除失效的条目并重新添加模型文件后重试。");
                return false;
            }

            return true;
        }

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

        body.Children.Add(status);
        body.Children.Add(supplierError);
        body.Children.Add(retrySync);
        body.Children.Add(progress);
        body.Children.Add(Section("供应商配置", supplierForm.FieldsPanel));
        body.Children.Add(supplierForm.LowFrequencyPanel);
        body.Children.Add(supplierForm.AdvancedExpander);
        body.Children.Add(serverForm.GroupsExpander);
        body.Children.Add(serverForm.AdvancedExpander);
        body.Children.Add(Section("Basalt 程序", executableRow));

        async Task RunEditorActionAsync(Func<Task> action, BasaltRuntimeAction requestedAction = BasaltRuntimeAction.None)
        {
            if (_basaltEditorBusy || _basaltEditorProviderId != provider.Id) return;
            _basaltEditorBusy = true;
            runtimeAction = requestedAction;
            try
            {
                status.Visibility = Visibility.Collapsed;
                var showProgress = runtimeAction != BasaltRuntimeAction.None;
                progress.IsActive = showProgress;
                progress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
                updateButtons();
                await deployment.RunEditorActionAsync(action);
            }
            finally
            {
                _basaltEditorBusy = false;
                runtimeAction = BasaltRuntimeAction.None;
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

            RefreshBasaltTestButton();
        };

        updateButtons = () =>
        {
            if (_basaltEditorProviderId != provider.Id || _currentProviderId != provider.Id) return;
            var ready = !_basaltEditorBusy;
            var runningNow = IsManagedRunning();

            browse.IsEnabled = ready;
            supplierForm.SetEnabled(ready);
            serverForm.SetEnabled(ready);
            BasaltAddModelButton.IsEnabled = ready;

            BasaltSourceProviderButton.IsEnabled = ready;
            BasaltSourceModelButton.IsEnabled = ready;
            BasaltSourceProviderButton.IsChecked = !useModelConfig;
            BasaltSourceModelButton.IsChecked = useModelConfig;

            BasaltDeployToggleButton.Content = BasaltDeploymentCoordinator.GetToggleCaption(runtimeAction, runningNow);
            BasaltDeployToggleButton.Style = runningNow
                ? null
                : (Style)Application.Current.Resources["AccentButtonStyle"];
            AutomationProperties.SetName(BasaltDeployToggleButton, runningNow ? "卸载运行中的 Basalt 模型" : "部署 Basalt 模型");
            BasaltDeployToggleButton.IsEnabled = runningNow
                ? ready
                : (ready && GetBasaltManager() is not null && executable.Text.Length > 0 && HasLaunchModels() && HasActiveLaunchModel());
            ToolTipService.SetToolTip(BasaltDeployToggleButton, runningNow
                ? "卸载当前运行中的 Basalt 实例"
                : GetBasaltManager() is null ? "请先启动网关"
                : executable.Text.Length == 0
                    ? "请先在底部选择 basalt.exe"
                    : !HasLaunchModels()
                        ? "请先在右侧添加至少一个 .basalt 模型"
                        : !HasActiveLaunchModel()
                            ? "请先在右侧开启要部署的模型"
                            : useModelConfig ? "使用已保存的模型配置部署" : "保存供应商配置并部署");

            retrySync.Visibility = runningNow && SyncPending() ? Visibility.Visible : Visibility.Collapsed;
            retrySync.IsEnabled = ready;

            refreshCards();
        };

        _basaltHasDraft = () => deployment.HasPendingChanges || executable.Text != baselinePath;
        _basaltFlushDraft = async () =>
            await deployment.FlushAsync() && (executable.Text == baselinePath || await PersistSetupAsync());
        _basaltDiscardDraft = () =>
        {
            executable.Text = baselinePath;
            deployment.DiscardPendingChanges(savedJson =>
            {
                supplierForm.Load(ExtractEngine(savedJson), resetBaseline: true);
                serverForm.Load(ExtractServer(savedJson), resetBaseline: true);
            });
            supplierError.Visibility = Visibility.Collapsed;
            updateButtons();
        };
        _basaltRefreshRuntimeState = () => updateButtons();
        _basaltRefreshPendingCards = refreshCards;
        _basaltOnActiveModelChanged = async (model, enabled) =>
        {
            var committed = false;
            await RunEditorActionAsync(async () =>
            {
                if (model.ProviderId != provider.Id || _currentProviderId != provider.Id ||
                    _snapshot is null || IsManagedRunning()) return;
                var latest = GetLatestProviderModel(model);
                if (latest.Enabled == enabled) return;
                var changes = _snapshot.ProviderModels
                    .Where(item => enabled && item.ProviderId == provider.Id && item.Id != latest.Id && item.Enabled)
                    .Append(latest).ToArray();
                var nextAlias = enabled ? latest.UpstreamModelId : null;
                committed = await BasaltDeploymentCoordinator.TrySaveSelectionAsync(changes,
                    row => _repository.UpsertProviderModelAsync(row),
                    () => PersistCandidateAsync(CurrentSetup() with { ActiveModelAlias = nextAlias }));
                if (!committed) return;
                activeAlias = nextAlias;
                var updated = changes.ToDictionary(row => row.Id, row => row with { Enabled = !row.Enabled });
                if (_snapshot is not null)
                    _snapshot = _snapshot with
                    {
                        ProviderModels = _snapshot.ProviderModels.Select(row => updated.GetValueOrDefault(row.Id, row)).ToArray()
                    };
                foreach (var row in updated.Values)
                    ProviderModels.FirstOrDefault(card => card.Source.Id == row.Id)?.ApplyEnabled(row.Enabled);
            });
            return committed;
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
                    var beautify = await EnsureModelNameBeautificationLoadedAsync();
                    await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                        "pm-" + Guid.NewGuid().ToString("N"), provider.Id, entryAlias,
                        ModelNameBeautificationSettings.FormatForStorage(entryAlias, beautify),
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

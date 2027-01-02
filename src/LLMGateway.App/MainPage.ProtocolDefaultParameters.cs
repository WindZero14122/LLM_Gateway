using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private sealed class ProtocolDefaultParametersEditor
    {
        private readonly StackPanel _fields = new() { Spacing = 6 };
        private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = false };
        private UpstreamProtocol? _currentProtocol;

        private string? _language;
        private string? _languageHintsText;
        private bool? _enableItn;
        private bool? _enableDiarization;
        private string? _format;
        private int? _sampleRate;
        private string? _voice;
        private string? _languageType;
        private string? _speechMode;
        private bool? _enableSsml;

        public StackPanel Root { get; } = new() { Spacing = 6, Visibility = Visibility.Collapsed };

        public ProtocolDefaultParametersEditor(StoredProviderModel model)
        {
            var saved = VendorProtocolDefaultParameters.Read(model.DefaultParametersJson);
            if (saved is not null)
            {
                _language = saved.Language;
                _languageHintsText = saved.LanguageHints is { Count: > 0 } ? string.Join(", ", saved.LanguageHints) : null;
                _enableItn = saved.EnableItn;
                _enableDiarization = saved.EnableDiarization;
                _format = saved.Format;
                _sampleRate = saved.SampleRate;
                _voice = saved.Voice;
                _languageType = saved.LanguageType;
                _speechMode = saved.SpeechMode;
                _enableSsml = saved.EnableSsml;
            }

            AutomationProperties.SetAutomationId(Root, "ModelProtocolDefaultParametersPanel");
            Root.Children.Add(new TextBlock
            {
                Text = "默认上游参数（下游未传时补充）",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            Root.Children.Add(new TextBlock
            {
                Text = "留空或选「不指定」时不补充；下游已传入的同名参数不会被覆盖。",
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap
            });
            Root.Children.Add(_fields);
            Root.Children.Add(_error);
        }

        public void Refresh(UpstreamProtocol? protocol)
        {
            if (!VendorProtocolDefaultParameters.SupportsProtocol(protocol))
            {
                _currentProtocol = null;
                _error.IsOpen = false;
                Root.Visibility = Visibility.Collapsed;
                return;
            }

            if (_currentProtocol == protocol && Root.Visibility == Visibility.Visible)
                return;

            _currentProtocol = protocol;
            _error.IsOpen = false;
            _fields.Children.Clear();
            Root.Visibility = Visibility.Visible;

            switch (protocol)
            {
                case UpstreamProtocol.BailianTranscriptions:
                    AddTextBox("语种（language）", "例如 zh、en（留空自动）", 24, _language, "ModelDefaultParamLanguage", value => _language = value);
                    AddTriStateCombo("逆文本标准化（enable_itn）", _enableItn, "ModelDefaultParamEnableItn", value => _enableItn = value);
                    break;

                case UpstreamProtocol.BailianAudio3Transcriptions:
                    AddStringCombo("音频格式（format）", ["wav"], _format, "ModelDefaultParamFormat", value => _format = value);
                    AddIntCombo("采样率（sample_rate）", [16000], _sampleRate, "ModelDefaultParamSampleRate", value => _sampleRate = value);
                    AddTextBox("语种提示（language_hints）", "逗号分隔，最多 4 个，如 zh, en", 64, _languageHintsText, "ModelDefaultParamLanguageHints", value => _languageHintsText = value);
                    break;

                case UpstreamProtocol.BailianAudio4Transcriptions:
                    AddStringCombo("音频格式（format）", ["wav"], _format, "ModelDefaultParamFormat", value => _format = value);
                    AddIntCombo("采样率（sample_rate）", [16000], _sampleRate, "ModelDefaultParamSampleRate", value => _sampleRate = value);
                    AddTextBox("语种（language）", "例如 zh、en（留空自动）", 24, _language, "ModelDefaultParamLanguage", value => _language = value);
                    AddTextBox("语种提示（language_hints）", "逗号分隔，最多 4 个，如 zh, en", 64, _languageHintsText, "ModelDefaultParamLanguageHints", value => _languageHintsText = value);
                    AddTriStateCombo("逆文本标准化（enable_itn）", _enableItn, "ModelDefaultParamEnableItn", value => _enableItn = value);
                    AddTriStateCombo("分角色转写（enable_diarization）", _enableDiarization, "ModelDefaultParamEnableDiarization", value => _enableDiarization = value);
                    break;

                case UpstreamProtocol.MiMoTranscriptions:
                    AddTextBox("语种（language）", "例如 auto、zh、en", 24, _language, "ModelDefaultParamLanguage", value => _language = value);
                    break;

                case UpstreamProtocol.BailianSpeech:
                    AddTextBox("音色（voice）", "例如 Cherry", 128, _voice, "ModelDefaultParamVoice", value => _voice = value);
                    AddTextBox("语种（language_type）", "例如 Chinese、English", 40, _languageType, "ModelDefaultParamLanguageType", value => _languageType = value);
                    break;

                case UpstreamProtocol.BailianAudio3Speech:
                    AddTextBox("音色（voice）", "例如 Cherry", 128, _voice, "ModelDefaultParamVoice", value => _voice = value);
                    AddStringCombo("输出格式（format）", ["wav", "mp3"], _format, "ModelDefaultParamFormat", value => _format = value);
                    AddIntCombo("采样率（sample_rate）", [22050], _sampleRate, "ModelDefaultParamSampleRate", value => _sampleRate = value);
                    break;

                case UpstreamProtocol.BailianAudio4Speech:
                    AddTextBox("音色（voice）", "例如 longanhuan_v4", 128, _voice, "ModelDefaultParamVoice", value => _voice = value);
                    AddStringCombo("输出格式（format）", ["wav", "mp3", "pcm"], _format, "ModelDefaultParamFormat", value => _format = value);
                    AddIntCombo("采样率（sample_rate）", [8000, 16000, 22050, 24000, 48000], _sampleRate, "ModelDefaultParamSampleRate", value => _sampleRate = value);
                    AddStringCombo("合成模式（speech_mode）", ["prosody", "similarity"], _speechMode, "ModelDefaultParamSpeechMode", value => _speechMode = value);
                    AddTriStateCombo("启用 SSML（enable_ssml）", _enableSsml, "ModelDefaultParamEnableSsml", value => _enableSsml = value);
                    break;

                case UpstreamProtocol.MiMoSpeech:
                    AddTextBox("音色（voice）", "例如 mimo_default", 128, _voice, "ModelDefaultParamVoice", value => _voice = value);
                    AddStringCombo("输出格式（format）", ["wav", "mp3", "pcm", "pcm16"], _format, "ModelDefaultParamFormat", value => _format = value);
                    break;
            }
        }

        public bool TryBuild(UpstreamProtocol? protocol, out string? json)
        {
            json = null;
            _error.IsOpen = false;
            if (!VendorProtocolDefaultParameters.SupportsProtocol(protocol))
                return true;

            var hints = string.IsNullOrWhiteSpace(_languageHintsText)
                ? null
                : _languageHintsText.Split([',', '，', ' ', ';', '；'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var candidate = new VendorProtocolDefaultParameters(
                Language: _language,
                LanguageHints: hints,
                EnableItn: _enableItn,
                EnableDiarization: _enableDiarization,
                Format: _format,
                SampleRate: _sampleRate,
                Voice: _voice,
                LanguageType: _languageType,
                SpeechMode: _speechMode,
                EnableSsml: _enableSsml);

            if (!VendorProtocolDefaultParameters.TryValidateForProtocol(protocol!.Value, candidate, out var normalized, out var error))
            {
                _error.Message = error ?? "默认上游参数格式无效。";
                _error.IsOpen = true;
                return false;
            }

            json = VendorProtocolDefaultParameters.SerializeForProtocol(protocol.Value, normalized);
            return true;
        }

        private void AddTextBox(string header, string placeholder, int maxLength, string? initial, string automationId, Action<string?> onChanged)
        {
            var box = new TextBox
            {
                Header = header,
                PlaceholderText = placeholder,
                MaxLength = maxLength,
                Text = initial ?? string.Empty
            };
            AutomationProperties.SetAutomationId(box, automationId);
            box.TextChanged += (_, _) => onChanged(string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim());
            _fields.Children.Add(box);
        }

        private void AddStringCombo(string header, string[] values, string? initial, string automationId, Action<string?> onChanged)
        {
            var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(combo, automationId);
            combo.Items.Add(new ComboBoxItem { Content = "不指定", Tag = null });
            foreach (var value in values)
                combo.Items.Add(new ComboBoxItem { Content = value, Tag = value });
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, initial, StringComparison.Ordinal))
                ?? combo.Items[0];
            combo.SelectionChanged += (_, _) => onChanged((combo.SelectedItem as ComboBoxItem)?.Tag as string);
            _fields.Children.Add(combo);
        }

        private void AddIntCombo(string header, int[] values, int? initial, string automationId, Action<int?> onChanged)
        {
            var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(combo, automationId);
            combo.Items.Add(new ComboBoxItem { Content = "不指定", Tag = null });
            foreach (var value in values)
                combo.Items.Add(new ComboBoxItem { Content = value.ToString(), Tag = value });
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is int number && number == initial)
                ?? combo.Items[0];
            combo.SelectionChanged += (_, _) => onChanged((combo.SelectedItem as ComboBoxItem)?.Tag is int number ? number : null);
            _fields.Children.Add(combo);
        }

        private void AddTriStateCombo(string header, bool? initial, string automationId, Action<bool?> onChanged)
        {
            var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(combo, automationId);
            combo.Items.Add(new ComboBoxItem { Content = "不指定", Tag = null });
            combo.Items.Add(new ComboBoxItem { Content = "开启", Tag = true });
            combo.Items.Add(new ComboBoxItem { Content = "关闭", Tag = false });
            combo.SelectedItem = initial switch
            {
                true => combo.Items[1],
                false => combo.Items[2],
                _ => combo.Items[0]
            };
            combo.SelectionChanged += (_, _) => onChanged((combo.SelectedItem as ComboBoxItem)?.Tag is bool flag ? flag : null);
            _fields.Children.Add(combo);
        }
    }
}

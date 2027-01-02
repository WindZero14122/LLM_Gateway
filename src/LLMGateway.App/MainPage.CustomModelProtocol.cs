using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private sealed class CustomModelProtocolEditor
    {
        private static readonly object CustomTag = new();
        private readonly StoredCustomModelConnection? _saved;
        private readonly ComboBox _protocol = new() { Header = "实际请求协议", HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly TextBox _address = new() { Header = "目标地址", MaxLength = 2048 };
        private readonly PasswordBox _key = new() { Header = "独立 API Key", MaxLength = 4096 };
        private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = false };
        private ModelType? _type;

        public StackPanel Root { get; } = new() { Spacing = 8, Visibility = Visibility.Collapsed };
        public UpstreamProtocol? SelectedProtocol => (_protocol.SelectedItem as ComboBoxItem)?.Tag as UpstreamProtocol?;
        public event Action? ProtocolChanged;

        public CustomModelProtocolEditor(StoredProviderModel model)
        {
            _saved = StoredCustomModelConnection.Read(model.CustomConnectionJson);
            _address.Text = _saved?.BaseUrl ?? string.Empty;
            _key.PlaceholderText = _saved is null ? "" : "留空保留已保存的 Key";
            _protocol.SelectionChanged += (_, _) => ProtocolChanged?.Invoke();
            Root.Children.Add(_protocol);
            Root.Children.Add(_address);
            Root.Children.Add(_key);
            Root.Children.Add(_error);
            AutomationProperties.SetAutomationId(_protocol, "CustomModelWireProtocol");
            AutomationProperties.SetAutomationId(_address, "CustomModelEndpoint");
            AutomationProperties.SetAutomationId(_key, "CustomModelApiKey");
        }

        public static void AddOption(ComboBox combo, bool selected = false)
        {
            var option = new ComboBoxItem { Content = "自定义", Tag = CustomTag };
            combo.Items.Add(option);
            if (selected) combo.SelectedItem = option;
        }

        public static bool IsSelected(ComboBox combo)
            => combo.SelectedItem is ComboBoxItem item && ReferenceEquals(item.Tag, CustomTag);

        public void Refresh(ComboBox combo, ModelType type)
        {
            var show = IsSelected(combo);
            Root.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _error.IsOpen = false;
            if (!show || _type == type) return;
            _type = type;
            _protocol.Items.Clear();
            foreach (var (protocol, label) in CustomModelProtocolPolicy.Choices(type))
            {
                var option = new ComboBoxItem { Content = label, Tag = protocol };
                _protocol.Items.Add(option);
                if (_saved?.Protocol == protocol) _protocol.SelectedItem = option;
            }
            if (_protocol.SelectedIndex < 0 && _protocol.Items.Count == 1) _protocol.SelectedIndex = 0;
        }

        public bool TryBuild(ComboBox combo, ModelType type, StoredProviderModel model,
            IReversibleSecretProtector protector, out string? configuration)
        {
            configuration = null;
            if (!IsSelected(combo)) return true;
            if (_protocol.SelectedItem is not ComboBoxItem { Tag: UpstreamProtocol protocol } ||
                !CustomModelProtocolPolicy.TryValidate(type, protocol, _address.Text, out var endpoint))
                return Fail("请选择实际协议，并填写 HTTPS 地址或本机 HTTP 地址。地址不能包含凭据、查询参数或片段。");
            var address = endpoint!.AbsoluteUri;
            var key = _key.Password.Trim();
            if (key.Length == 0)
            {
                if (_saved is null || _saved.Protocol != protocol || _saved.BaseUrl != address || _saved.ModelType != type ||
                    _saved.OwnerId != model.ProviderId || _saved.ModelId != model.Id || _saved.UpstreamModelId != model.UpstreamModelId)
                    return Fail("请填写此目标地址的独立 API Key。更换地址或协议时不能沿用已保存的 Key。");
                configuration = model.CustomConnectionJson;
                return true;
            }
            if (key.Any(char.IsWhiteSpace) || key.Any(char.IsControl) || key.StartsWith("sk-sp-", StringComparison.Ordinal))
                return Fail("请填写目标地址提供的独立 API Key，不要使用 Token Plan 专用 Key。");
            try
            {
                configuration = new StoredCustomModelConnection(model.ProviderId, model.Id, model.UpstreamModelId,
                    type, protocol, address, Guid.NewGuid().ToString("N"), protector.Protect(key)).Serialize();
                return true;
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return Fail("无法保护此 API Key，未保存配置。");
            }
        }

        private bool Fail(string message)
        {
            _error.Message = message;
            _error.IsOpen = true;
            return false;
        }
    }
}

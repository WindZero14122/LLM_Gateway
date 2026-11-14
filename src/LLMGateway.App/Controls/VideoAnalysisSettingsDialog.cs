using LLMGateway.Core;
using LLMGateway.Core.Video;
using LLMGateway.Server;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App.Controls;

/// <summary>Edits a detached draft; only its caller may persist settings.</summary>
internal sealed class VideoAnalysisSettingsDialog
{
    public ContentDialog Dialog { get; }
    public ComboBox ModelCombo { get; }
    public ComboBox ProfileCombo { get; }
    public CheckBox AudioVerified { get; }
    public NumberBox InlineBox { get; }
    public NumberBox ConcurrencyBox { get; }
    public NumberBox TimeoutBox { get; }
    public TextBlock ErrorText { get; } = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Func<VideoAnalysisSettings> _createDraft;
    public VideoAnalysisSettings? Draft { get; private set; }

    public VideoAnalysisSettingsDialog(VideoAnalysisSettings settings, GatewayCatalog catalog, XamlRoot xamlRoot)
    {
        settings = settings.Validate();
        var options = catalog.GetInternalModels().Where(model => model.IsDirect && model.DirectMapping is { IsEnabled: true })
            .Where(model => catalog.FindById(model.DirectMapping!.ProviderModelId) is { IsEnabled: true } providerModel &&
                catalog.FindProviderById(providerModel.ProviderId) is { IsEnabled: true } provider &&
                VideoModelEligibility.Supports(provider, providerModel, model.DirectMapping.ResolveModelId(providerModel)))
            .OrderBy(model => model.PublicModelId, StringComparer.OrdinalIgnoreCase).ToArray();
        var modelCombo = new ComboBox { Header = "默认视频模型（仅直连）", HorizontalAlignment = HorizontalAlignment.Stretch };
        modelCombo.Items.Add(new ComboBoxItem { Content = "未设置", Tag = string.Empty });
        foreach (var option in options)
            modelCombo.Items.Add(new ComboBoxItem { Content = option.PublicModelId, Tag = option.PublicModelId });
        var selected = modelCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
            string.Equals(item.Tag as string, settings.ModelPublicId ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        if (selected is null && settings.ModelPublicId is { } unavailable)
        {
            selected = new ComboBoxItem { Content = unavailable + "（当前不可用，保留原设置）", Tag = unavailable };
            modelCombo.Items.Add(selected);
        }
        modelCombo.SelectedItem = selected ?? modelCombo.Items[0];
        var profileCombo = new ComboBox { Header = "所选模型传输格式", HorizontalAlignment = HorizontalAlignment.Stretch };
        var audioVerified = new CheckBox { Content = "已完成所选模型的真实音轨实测" };
        var profiles = settings.ModelProfiles.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var audioModels = settings.AudioVerifiedModelIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? selectedProviderModelId = null;
        void SaveModelOptions()
        {
            if (selectedProviderModelId is null) return;
            var profile = (profileCombo.SelectedItem as ComboBoxItem)?.Tag as VideoTransportProfile? ?? VideoTransportProfile.Automatic;
            if (profile == VideoTransportProfile.Automatic) profiles.Remove(selectedProviderModelId);
            else profiles[selectedProviderModelId] = profile;
            if (audioVerified.IsChecked == true) audioModels.Add(selectedProviderModelId);
            else audioModels.Remove(selectedProviderModelId);
        }
        void LoadModelOptions()
        {
            var id = (modelCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            selectedProviderModelId = options.FirstOrDefault(option => string.Equals(option.PublicModelId, id, StringComparison.OrdinalIgnoreCase))?.DirectMapping?.ProviderModelId;
            var profile = selectedProviderModelId is null ? VideoTransportProfile.Automatic : profiles.GetValueOrDefault(selectedProviderModelId);
            var selectedModel = selectedProviderModelId is null ? null : catalog.FindById(selectedProviderModelId);
            var provider = selectedModel is null ? null : catalog.FindProviderById(selectedModel.ProviderId);
            profileCombo.Items.Clear();
            foreach (var (candidate, label) in new[]
            {
                (VideoTransportProfile.Automatic, "自动（按供应商和模型识别）"),
                (VideoTransportProfile.GeminiInline, "Gemini 内联视频"),
                (VideoTransportProfile.QwenOmni, "Qwen Omni"),
                (VideoTransportProfile.Generic, "通用 video_url")
            })
                if (candidate == VideoTransportProfile.Automatic || provider is not null && VideoModelEligibility.SupportsProfile(provider, candidate))
                    profileCombo.Items.Add(new ComboBoxItem { Content = label, Tag = candidate });
            var selectedProfile = profileCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, profile));
            if (selectedProfile is null)
            {
                selectedProfile = new ComboBoxItem { Content = profile + "（与当前供应商不兼容，请重新选择）", Tag = profile };
                profileCombo.Items.Add(selectedProfile);
            }
            profileCombo.SelectedItem = selectedProfile;
            profileCombo.IsEnabled = audioVerified.IsEnabled = selectedProviderModelId is not null;
            audioVerified.IsChecked = selectedProviderModelId is not null && audioModels.Contains(selectedProviderModelId);
        }
        LoadModelOptions();
        modelCombo.SelectionChanged += (_, _) => { SaveModelOptions(); LoadModelOptions(); };
        var inlineBox = new NumberBox { Header = "内联视频上限（MiB，最大 6）", Minimum = 1.0 / 1_048_576, Maximum = 6, Value = settings.MaxInlineBytes / 1_048_576.0, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var concurrencyBox = new NumberBox { Header = "并发数（1–4）", Minimum = 1, Maximum = 4, Value = settings.MaxConcurrentRequests, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var timeoutBox = new NumberBox { Header = "总超时（秒，最大 600）", Minimum = 1, Maximum = 600, Value = settings.TimeoutSeconds, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(modelCombo);
        panel.Children.Add(profileCombo);
        panel.Children.Add(audioVerified);
        panel.Children.Add(new TextBlock { Text = "只有真实验证过该模型能理解视频音轨时才勾选。视频能力未测的模型可选，但不代表音轨能力已验证。", TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
        panel.Children.Add(inlineBox); panel.Children.Add(concurrencyBox); panel.Children.Add(timeoutBox);
        Dialog = new ContentDialog
        {
            XamlRoot = xamlRoot, Title = "视频分析设置", PrimaryButtonText = "保存", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { HorizontalScrollMode = ScrollMode.Disabled, Content = panel }
        };
        ModelCombo = modelCombo; ProfileCombo = profileCombo; AudioVerified = audioVerified;
        InlineBox = inlineBox; ConcurrencyBox = concurrencyBox; TimeoutBox = timeoutBox;
        panel.Children.Add(ErrorText);
        foreach (var (element, id) in new (DependencyObject, string)[]
        {
            (ModelCombo, "VideoModel"), (ProfileCombo, "VideoProfile"), (AudioVerified, "VideoAudioVerified"),
            (InlineBox, "VideoInlineMiB"), (ConcurrencyBox, "VideoConcurrency"), (TimeoutBox, "VideoTimeout"),
            (ErrorText, "VideoSettingsError"), (Dialog, "VideoSettingsDialog")
        }) AutomationProperties.SetAutomationId(element, id);
        _createDraft = () =>
        {
            SaveModelOptions();
            foreach (var pair in profiles)
            {
                var model = catalog.FindById(pair.Key);
                var provider = model is null ? null : catalog.FindProviderById(model.ProviderId);
                if (provider is not null && !VideoModelEligibility.SupportsProfile(provider, pair.Value))
                    throw new ArgumentException("保存的模型传输格式与供应商不兼容，请为该模型重新选择传输格式。");
            }
            if (!double.IsFinite(inlineBox.Value) || !double.IsFinite(concurrencyBox.Value) || !double.IsFinite(timeoutBox.Value) ||
                concurrencyBox.Value != Math.Truncate(concurrencyBox.Value) || timeoutBox.Value != Math.Truncate(timeoutBox.Value))
                throw new ArgumentException("请输入有效的大小、整数并发数与整数超时。");
            return (settings with
            {
                ModelPublicId = (modelCombo.SelectedItem as ComboBoxItem)?.Tag as string,
                MaxInlineBytes = checked((int)Math.Round(inlineBox.Value * 1_048_576)),
                MaxConcurrentRequests = checked((int)concurrencyBox.Value), TimeoutSeconds = checked((int)timeoutBox.Value),
                ModelProfiles = profiles, AudioVerifiedModelIds = audioModels.ToArray()
            }).Validate();
        };
        Dialog.PrimaryButtonClick += (_, args) =>
        {
            try { Draft = _createDraft(); ErrorText.Text = string.Empty; }
            catch (Exception exception) when (exception is ArgumentException or OverflowException)
            {
                args.Cancel = true;
                ErrorText.Text = exception.Message == "invalid_video_analysis_settings" ? "请检查视频大小、并发数与超时范围。" : exception.Message;
            }
        };
    }

    public async Task<VideoAnalysisSettings?> ShowAsync()
        => await GatewayDialog.ShowWorkAsync(Dialog, Dialog.XamlRoot) == ContentDialogResult.Primary ? Draft : null;
}

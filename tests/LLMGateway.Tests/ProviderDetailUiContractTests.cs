using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class ProviderDetailUiContractTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Provider_detail_header_and_cards_share_one_content_sized_scroll_surface()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XElement Named(string name) => Assert.Single(doc.Descendants(), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == name);

        var viewer = Named("ProviderEditScrollViewer");
        var grid = Named("ProviderDetailGrid");
        var list = Named("ProviderModelList");
        var ui = doc.Root!.Name.Namespace;
        Assert.Same(viewer, Assert.Single(Named("ProviderDetailBackTopButton").Ancestors(ui + "ScrollViewer")));
        Assert.Same(viewer, Assert.Single(grid.Ancestors(ui + "ScrollViewer")));
        Assert.Same(grid, Named("ProviderEditPanel").Parent);
        Assert.Same(grid, Named("ProviderDetailModelsPanel").Parent);
        Assert.Equal("Auto", (string?)grid.Element(ui + "Grid.RowDefinitions")!.Elements().First().Attribute("Height"));
        Assert.Equal("Top", (string?)viewer.Attribute("VerticalContentAlignment"));
        Assert.Equal("Disabled", (string?)list.Attribute("ScrollViewer.VerticalScrollMode"));
        Assert.Single(list.Element(ui + "ListView.Template")!.Descendants(ui + "ItemsPresenter"));
        Assert.Contains(Named("ProviderDetailModelsPanel"), list.Ancestors());
        Assert.Null(Named("ProvidersSection").Attribute("Margin"));
        Assert.Contains(Named("ProviderListPanel"), Named("AddProviderButton").Ancestors());
        Assert.DoesNotContain(viewer, Named("ProviderList").Ancestors());

        var code = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("ProviderDetailGrid.RowDefinitions[1].Height = narrow ? GridLength.Auto", code);
        Assert.DoesNotContain("ProviderModelList.ScrollIntoView(ProviderModels[0]", code);
    }

    [Fact]
    public void Provider_catalog_scrolls_to_window_bottom_in_default_and_responsive_layouts()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var xaml = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XElement Named(string name) => Assert.Single(xaml.Descendants(), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == name);

        var panel = Named("ProviderListPanel");
        var list = Named("ProviderList");
        var ui = xaml.Root!.Name.Namespace;
        // The native scroll viewport reaches the edge and bottom. The shared
        // leading rail and unchanged trailing inset belong to the scrolling content.
        Assert.Same(Named("ProvidersSection"), panel.Parent);
        Assert.Equal("0", (string?)panel.Attribute("Margin"));
        Assert.Null(panel.Attribute("MaxWidth"));
        Assert.Null(panel.Element(ui + "Grid.RowDefinitions"));
        Assert.Null(list.Attribute("Grid.Row"));
        Assert.Same(panel, list.Parent);
        Assert.Equal("Stretch", (string?)list.Attribute("HorizontalAlignment"));
        Assert.Equal("28,28,28,48", (string?)list.Attribute("Padding"));
        Assert.Null(list.Element(ui + "ListView.Template"));
        Assert.Empty(list.Ancestors(ui + "ScrollViewer"));

        var header = Assert.Single(list.Elements(ui + "ListView.Header"));
        Assert.Contains(header, Named("AddProviderButton").Ancestors());
        var items = Assert.Single(list.Elements(ui + "ListView.ItemTemplate"));
        var card = Assert.Single(Assert.Single(items.Elements(ui + "DataTemplate")).Elements(ui + "Border"));
        Assert.Equal("Stretch", (string?)card.Attribute("HorizontalAlignment"));

        var code = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Equal("ProviderList_SizeChanged", (string?)list.Attribute("SizeChanged"));
        Assert.Equal("ProviderViewportOwner_SizeChanged", (string?)xaml.Root.Attribute("SizeChanged"));
        Assert.Contains("ProviderViewportOwner_SizeChanged(object sender, SizeChangedEventArgs e)", code);

        var start = code.IndexOf("private void ScheduleProviderListViewportUpdate(", StringComparison.Ordinal);
        var end = code.IndexOf("private void ApplyResponsiveLayout(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var viewport = code[start..end];
        Assert.Contains("DispatcherQueue.TryEnqueue(", viewport);
        Assert.Contains("var contentMargin = MainContentMargin(ActualWidth >= WidePageMarginThreshold);", viewport);
        Assert.DoesNotContain("_responsiveWideMargin", viewport);
        Assert.Contains("var viewportMargin = new Thickness(0);", viewport);
        Assert.Contains("panel.Margin = viewportMargin;", viewport);
        Assert.Contains("ResolveMainContentLeadingInset(list.ActualWidth, contentMargin);", viewport);
        Assert.Contains("ResolveContentInset(list.ActualWidth, contentMargin.Right);", viewport);
        Assert.Contains("var padding = new Thickness(leading, contentMargin.Top, trailing, contentMargin.Bottom);", viewport);
        Assert.Equal("{StaticResource PageCardListItemStyle}", (string?)list.Attribute("ItemContainerStyle"));
        Assert.Null(card.Attribute("Margin"));
        Assert.Contains("list.Padding = padding;", viewport);
    }

    [Fact]
    public void Basalt_has_an_inline_editor_and_uses_the_shared_model_toolbar_slot()
    {
        var root = FindRepositoryRoot();
        var app = Path.Combine(root, "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XElement Named(string name) => Assert.Single(doc.Descendants(), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == name);

        var editor = Named("BasaltManagedEditorHost");
        Assert.Contains(Named("ProviderEditScrollViewer"), editor.Ancestors());
        var ordinary = Named("AddProviderModelButton");
        var basalt = Named("BasaltAddModelButton");
        Assert.Same(Named("ProviderModelsActions"), basalt.Parent);
        Assert.Same(ordinary.Parent, basalt.Parent);
        Assert.Same(ordinary, basalt.ElementsBeforeSelf().Last());
        Assert.Equal("Collapsed", (string?)basalt.Attribute("Visibility"));
        Assert.DoesNotContain(doc.Descendants(), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == "BasaltPendingModelCards");

        var modelList = Named("ProviderModelList");
        var ns = doc.Root!.Name.Namespace;
        var modelTemplate = Assert.Single(modelList.Descendants(ns + "DataTemplate"), element =>
            (string?)element.Attribute(XamlNamespace + "DataType") == "local:ProviderModelCard");
        var focusHost = Assert.Single(modelTemplate.Elements(ns + "ContentControl"), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == "ProviderModelCardFocusHost");
        Assert.Equal("True", (string?)focusHost.Attribute("IsTabStop"));
        Assert.Equal("ProviderModelCard_KeyDown", (string?)focusHost.Attribute("KeyDown"));
        Assert.Equal("{x:Bind CardAccessibleName, Mode=OneWay}", (string?)focusHost.Attribute("AutomationProperties.Name"));
        var actionGrid = Assert.Single(modelTemplate.Descendants(ns + "Grid"), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == "ProviderModelActionRow");
        var actionButtons = Assert.Single(actionGrid.Elements(ns + "StackPanel"), element =>
            (string?)element.Attribute(XamlNamespace + "Name") == "ProviderModelActionButtons");
        Assert.Equal(3, actionButtons.Elements(ns + "Button").Count());
        Assert.DoesNotContain(modelTemplate.Descendants(ns + "Button"), element =>
            (string?)element.Attribute("Content") == "编辑");
        var toggles = Named("ProviderModelActionToggles");
        Assert.Same(actionGrid, toggles.Parent);
        Assert.Equal("0", (string?)toggles.Attribute("Grid.Row"));
        Assert.Same(Named("ProviderModelFastModeGroup"), toggles.Elements().First());
        var toggleContainer = Assert.Single(toggles.Elements(ns + "Border"), element =>
            (string?)element.Attribute("Tapped") == "ProviderModelToggleContainer_Tapped");
        var toggle = Assert.Single(toggleContainer.Elements(ns + "ToggleSwitch"));
        Assert.Equal("ProviderModelToggleSwitch_Toggled", (string?)toggle.Attribute("Toggled"));
        Assert.Equal("{x:Bind CanToggleEnabled, Mode=OneWay}", (string?)toggle.Attribute("IsEnabled"));

        var main = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        var basaltSource = File.ReadAllText(Path.Combine(app, "MainPage.Basalt.cs"));
        Assert.Contains("BasaltAddModelButton.Visibility = isBasalt ? Visibility.Visible : Visibility.Collapsed;", main, StringComparison.Ordinal);
        Assert.Contains("AddProviderModelButton.Visibility = isBasalt || (isBailianMedia && !canConfigureNative) ? Visibility.Collapsed : Visibility.Visible;", main, StringComparison.Ordinal);
        Assert.Contains("BasaltManagedEditorHost.Content = body;", basaltSource, StringComparison.Ordinal);
        Assert.DoesNotContain("BasaltConfiguredModels", basaltSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ConfigureBasalt_Click", main + basaltSource, StringComparison.Ordinal);
        Assert.Contains("HasLaunchModels() && HasActiveLaunchModel()", basaltSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Basalt_json_is_loaded_only_after_enabling_multiline_input()
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.Basalt.cs");
        var code = File.ReadAllText(path);
        var initializer = code.IndexOf("AdvancedBox = new TextBox", StringComparison.Ordinal);
        var multiline = code.IndexOf("AcceptsReturn = true", initializer, StringComparison.Ordinal);
        var firstAssignment = code.IndexOf("AdvancedBox.Text = formatted;", initializer, StringComparison.Ordinal);
        Assert.True(initializer >= 0 && multiline > initializer && firstAssignment > multiline);
        Assert.DoesNotContain("Text = current?.ConfigurationJson", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Basalt_enum_parameters_use_choices_and_keep_custom_values()
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.Basalt.cs");
        var code = File.ReadAllText(path);
        Assert.Contains("_kv = CreateChoice(", code, StringComparison.Ordinal);
        Assert.Contains("_vision = CreateChoice(", code, StringComparison.Ordinal);
        Assert.Contains("_visionGpu = new NumberBox", code, StringComparison.Ordinal);
        Assert.Contains("_context = CreateChoice(", code, StringComparison.Ordinal);
        Assert.Contains("ModelContextWindowTiers.Options.Select(", code, StringComparison.Ordinal);
        Assert.Contains("_gpu = CreateChoice(", code, StringComparison.Ordinal);
        Assert.Contains("Tag = value", code, StringComparison.Ordinal);
        Assert.Contains("if (edited.Vision != _loadedFields.Vision)", code, StringComparison.Ordinal);
        Assert.Contains("_gpuMode = CreateChoice(", code, StringComparison.Ordinal);
        Assert.Contains("_gpuShare = new TextBox", code, StringComparison.Ordinal);
        Assert.Contains("BasaltServerAdvancedConfiguration", code, StringComparison.Ordinal);
        Assert.Contains("BasaltGpuMode", code, StringComparison.Ordinal);
        Assert.Contains("BasaltGpuShare", code, StringComparison.Ordinal);
        Assert.Contains("BasaltModelGpuMode", code, StringComparison.Ordinal);
        Assert.Contains("BasaltModelGpuShare", code, StringComparison.Ordinal);
        Assert.Contains("FindPropertyValue(", code, StringComparison.Ordinal);
        Assert.Contains("SetProperty(", code, StringComparison.Ordinal);
        Assert.Contains("BasaltParameterCatalog.EngineLowFrequencyGroups", code, StringComparison.Ordinal);
        Assert.Contains("BasaltParameterCatalog.ServerGroups", code, StringComparison.Ordinal);
        Assert.Contains("BasaltServerForm", code, StringComparison.Ordinal);
        Assert.Contains("BasaltDynamicGroupHost", code, StringComparison.Ordinal);
        Assert.Contains("CreateLabeledField(", code, StringComparison.Ordinal);
        Assert.Contains("Expander.Expanding +=", code, StringComparison.Ordinal);
        var main = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        Assert.Contains("reasoningPolicyCombo.Visibility = Visibility.Collapsed;", main, StringComparison.Ordinal);
    }

    [Fact]
    public void Basalt_workflow_gates_empty_launch_and_retries_catalog_without_applying()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var source = File.ReadAllText(Path.Combine(app, "MainPage.Basalt.cs"));
        var retryStart = source.IndexOf("var retrySync = ButtonFor(", StringComparison.Ordinal);
        var retryEnd = source.IndexOf("StackPanel Section(", retryStart, StringComparison.Ordinal);
        Assert.True(retryStart >= 0 && retryEnd > retryStart);
        var retry = source[retryStart..retryEnd];
        Assert.Contains("GetRunningModels(", retry, StringComparison.Ordinal);
        Assert.Contains("await SyncCatalogAsync(modelsToSync)", retry, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyAsync(", retry, StringComparison.Ordinal);
        Assert.Contains("HasLaunchModels() &&", source, StringComparison.Ordinal);
        var main = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("runningAliases.Contains(model.UpstreamModelId)", main, StringComparison.Ordinal);
    }

    [Fact]
    public void Basalt_profile_selection_and_deployment_actions_are_separate()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        var source = File.ReadAllText(Path.Combine(app, "MainPage.Basalt.cs"));
        var row = doc.Descendants().Single(element =>
            (string?)element.Attribute(XamlNamespace + "Name") == "ProviderEnabledActionRow");
        var controls = row.Descendants().Select(x => (string?)x.Attribute("AutomationProperties.AutomationId")).ToArray();
        Assert.Contains("BasaltSupplierEnabled", controls);
        Assert.Contains("BasaltProfileSourceSelector", controls);
        Assert.DoesNotContain(row.Elements(), element => element.Name.LocalName == "Grid.RowDefinitions");
        var actionPanel = row.Elements().Single(element => (string?)element.Attribute(XamlNamespace + "Name") == "BasaltHeaderControlsPanel");
        Assert.Equal("1", (string?)actionPanel.Attribute("Grid.Column"));
        Assert.Null(actionPanel.Attribute("Grid.Row"));
        Assert.Contains("BasaltDeployToggle", controls);
        var deployButton = Assert.Single(actionPanel.Elements(), element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "BasaltDeployToggle");
        Assert.Equal("8", (string?)deployButton.Attribute("CornerRadius"));
        Assert.Equal("部署", (string?)deployButton.Attribute("Content"));
        Assert.Contains("BasaltSourceProvider", controls);
        Assert.Contains("BasaltSourceModel", controls);
        Assert.DoesNotContain("BasaltFillStarterDefaults", source, StringComparison.Ordinal);
        Assert.Contains("BasaltCopyProviderToModel", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BasaltUpdateModel", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BasaltRuntimeState", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Section(\"运行状态\"", source, StringComparison.Ordinal);
        Assert.Contains("deployment.AfterEditAsync(", source, StringComparison.Ordinal);
        Assert.Contains("await deployment.RunEditorActionAsync(action)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("deferredSave", source, StringComparison.Ordinal);
        var blurStart = source.IndexOf("AdvancedBox.LostFocus +=", StringComparison.Ordinal);
        var blurEnd = source.IndexOf("public StackPanel FieldsPanel", blurStart, StringComparison.Ordinal);
        Assert.DoesNotContain("_onChanged()", source[blurStart..blurEnd], StringComparison.Ordinal);
        Assert.Contains("supplierForm.Load(ExtractEngine(savedJson), resetBaseline: true)", source, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(flush, _basaltFlushDraft)", source, StringComparison.Ordinal);
        Assert.Contains("supplierError.Visibility = Visibility.Collapsed", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ResetToBaseline()", source, StringComparison.Ordinal);
        Assert.Contains("deployment.ToggleAsync(", source, StringComparison.Ordinal);
        Assert.Contains("var saved = await flush();", source, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite)", source, StringComparison.Ordinal);
        Assert.Contains("Section(\"Basalt 程序\", executableRow)", source, StringComparison.Ordinal);
        Assert.Contains("nextUseModelConfig: targetUseModel", source, StringComparison.Ordinal);
        Assert.Matches(@"BasaltManagedEditorHost\.Content = body;\s+updateButtons\(\);", source);
        Assert.Contains("ReferenceEquals(BasaltManagedEditorHost.Content, body)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Credential_row_actions_include_the_alias_in_accessible_names()
    {
        var doc = XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml"));
        var ns = doc.Root!.Name.Namespace;
        var template = Assert.Single(doc.Descendants(ns + "DataTemplate"), element =>
            (string?)element.Attribute(XamlNamespace + "DataType") == "local:ProviderCredentialRow");

        Assert.Equal("{x:Bind StatusAutomationName, Mode=OneWay}",
            (string?)template.Descendants(ns + "TextBlock").Single(element =>
                (string?)element.Attribute("Text") == "{x:Bind StatusText, Mode=OneWay}")
                .Attribute("AutomationProperties.Name"));
        Assert.Equal("{x:Bind EnabledAutomationName, Mode=OneWay}",
            (string?)template.Descendants(ns + "ToggleSwitch").Single().Attribute("AutomationProperties.Name"));

        var namedActions = template.Descendants()
            .Where(element => element.Attribute("AutomationProperties.Name") is not null)
            .Select(element => (string?)element.Attribute("AutomationProperties.Name"))
            .ToArray();
        Assert.Contains("{x:Bind PrimaryAutomationName, Mode=OneWay}", namedActions);
        Assert.Contains("{x:Bind TestAutomationName, Mode=OneWay}", namedActions);
        Assert.Contains("{x:Bind MoreAutomationName, Mode=OneWay}", namedActions);
        Assert.Contains("{x:Bind RenameAutomationName, Mode=OneWay}", namedActions);
        Assert.Contains("{x:Bind ReplaceAutomationName, Mode=OneWay}", namedActions);
        Assert.Contains("{x:Bind DeleteAutomationName, Mode=OneWay}", namedActions);

        var rowSource = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "ProviderCredentialRow.cs"));
        Assert.Contains("public string EnabledAutomationName => $\"{Alias}", rowSource, StringComparison.Ordinal);
        Assert.Contains("public string TestAutomationName => IsTesting ? $\"正在检查 {Alias}", rowSource, StringComparison.Ordinal);
        Assert.Contains("nameof(EnabledAutomationName)", rowSource, StringComparison.Ordinal);
        Assert.Contains("nameof(TestAutomationName)", rowSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_status_regions_are_polite_and_announce_changes()
    {
        var repoRoot = FindRepositoryRoot();
        var doc = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var ns = doc.Root!.Name.Namespace;
        foreach (var name in new[] { "ProviderAutoSaveFeedback", "ProviderCredentialFeedbackText", "DetailUrlValidationText" })
        {
            var region = Assert.Single(doc.Descendants(ns + "TextBlock"), element =>
                (string?)element.Attribute(XamlNamespace + "Name") == name);
            Assert.Equal("Polite", (string?)region.Attribute("AutomationProperties.LiveSetting"));
        }

        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        Assert.Contains("AutomationEvents.LiveRegionChanged", source, StringComparison.Ordinal);
        Assert.Contains("announce: true", source, StringComparison.Ordinal);
        Assert.Contains("模型列表可读取", source, StringComparison.Ordinal);
        Assert.Contains("模型列表读取失败", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Autosave_feedback_tracks_pending_complete_provider_draft_and_save_progress()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var draftStatus = ExtractMethod(source, "private void UpdateProviderCredentialDraftStatus(", "private void UpdateProviderAutoSaveFeedback()");
        var feedback = ExtractMethod(source, "private void UpdateProviderAutoSaveFeedback()", "private bool HasPendingProviderDetails()");
        var pendingDraft = ExtractMethod(source, "private bool HasPendingProviderDetails()", "private bool IsProviderCredentialListDraftDirtyFor(");

        Assert.Contains("HasPendingProviderDetails()", draftStatus, StringComparison.Ordinal);
        Assert.Contains("_providerDetailsSavePending", draftStatus, StringComparison.Ordinal);
        Assert.Contains("有未保存改动", draftStatus, StringComparison.Ordinal);
        Assert.Contains("正在保存", draftStatus, StringComparison.Ordinal);
        Assert.Contains("配置已保存", draftStatus, StringComparison.Ordinal);
        Assert.Contains("HasPendingProviderDetails()", feedback, StringComparison.Ordinal);
        Assert.Contains("正在保存", feedback, StringComparison.Ordinal);
        Assert.Contains("配置已保存", feedback, StringComparison.Ordinal);
        Assert.Contains("HasUnsavedProviderBasicChanges()", pendingDraft, StringComparison.Ordinal);
        Assert.Contains("IsProviderCredentialListDraftDirtyFor(provider)", pendingDraft, StringComparison.Ordinal);
        Assert.Contains("HasEditedLegacyProviderKey(provider)", pendingDraft, StringComparison.Ordinal);
        Assert.Contains("HasUnsavedProviderNetworkChanges()", pendingDraft, StringComparison.Ordinal);
    }

    [Fact]
    public void Incomplete_endpoint_saves_metadata_without_counting_as_an_unsaved_connection_draft()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var basic = ExtractMethod(source, "private bool HasUnsavedProviderBasicChanges()", "private string GetProviderCredentialTestStatusText(");
        Assert.Contains("ReadProviderEndpointDraft(provider).Error is null && HasUnsavedProviderEndpointOrProtocolChange()", basic, StringComparison.Ordinal);
        Assert.Contains("SaveProviderMetadataAsync(expected, metadata)", basic, StringComparison.Ordinal);
        Assert.DoesNotContain("LoadProviderCredentialDraft", basic, StringComparison.Ordinal);
        var save = ExtractMethod(source, "private async Task<bool> SaveProviderDetailsCoreAsync()", "private bool TryValidateProviderCredentialDraft(");
        var validation = save.IndexOf("if (endpointError is not null)", StringComparison.Ordinal);
        var confirm = save.IndexOf("if (await GatewayDialog.ShowWorkAsync(rebind", StringComparison.Ordinal);
        Assert.True(validation >= 0 && validation < confirm);
        Assert.Contains("await SaveProviderMetadataOnlyAsync(baseline, metadata);", save[validation..confirm], StringComparison.Ordinal);
        Assert.Contains("if (!HasPendingProviderDetails()) return true;", save[validation..confirm], StringComparison.Ordinal);
        Assert.Contains("DetailUrlBox.Text = baseline.BaseUrl;", save[confirm..], StringComparison.Ordinal);
        Assert.Contains("return !HasPendingProviderDetails();", save[confirm..], StringComparison.Ordinal);
        Assert.Contains("ConfirmCredentialEndpointRebind = true", save[confirm..], StringComparison.Ordinal);
        var leave = ExtractMethod(source, "private async Task<bool> ResolveProviderCredentialDraftAsync(", "private static string HashCredential(");
        Assert.True(leave.IndexOf("await saving;", StringComparison.Ordinal) <
                    leave.IndexOf("if (!HasPendingProviderDetails()) return true;", StringComparison.Ordinal));
        Assert.Contains("ProviderUnsavedChangesDialog", leave, StringComparison.Ordinal);
        Assert.Contains("_providerAutoSaveTask is { IsCompleted: false } || HasPendingProviderDetails()", leave, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_inputs_flush_on_blur_or_enter_and_debounce_is_not_blocked_by_focus()
    {
        var repoRoot = FindRepositoryRoot();
        var doc = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        foreach (var name in new[] { "DetailNameBox", "DetailUrlBox", "DetailKeyBox", "DetailRevealedKeyBox", "ProviderNetworkProxyBox" })
        {
            var input = Assert.Single(doc.Descendants(), element =>
                (string?)element.Attribute(XamlNamespace + "Name") == name);
            Assert.Equal("ProviderDetailEditCommitted", (string?)input.Attribute("LostFocus"));
            Assert.Equal("ProviderDetailInput_KeyDown", (string?)input.Attribute("KeyDown"));
        }

        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var tick = ExtractMethod(source, "private void ProviderAutoSaveTimer_Tick(", "private void ProviderDetailBasicChanged(");
        var blur = ExtractMethod(source, "private void ProviderDetailEditCommitted(", "private void ProviderDetailConcurrencyChanged(");
        var enter = ExtractMethod(source, "private void ProviderDetailInput_KeyDown(", "private ProviderAutoSaveAction GetProviderAutoSaveAction(");

        Assert.DoesNotContain("FocusState", tick, StringComparison.Ordinal);
        Assert.Contains("ProviderAutoSaveStateMachine.OnDebounceElapsed", source, StringComparison.Ordinal);
        Assert.Contains("await FlushProviderAutoSaveAsync();", blur, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Enter", enter, StringComparison.Ordinal);
        Assert.Contains("await FlushProviderAutoSaveAsync();", enter, StringComparison.Ordinal);
    }

    [Fact]
    public void Single_provider_key_has_a_masked_editor_and_an_opt_in_copyable_editor()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var xaml = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        var keyRow = Assert.Single(xaml.Descendants(), e => (string?)e.Attribute(XamlNamespace + "Name") == "ProviderKeyRow");
        var masked = Assert.Single(keyRow.Elements(), e => e.Name.LocalName == "PasswordBox");
        var revealed = Assert.Single(keyRow.Elements(), e => e.Name.LocalName == "TextBox");
        Assert.Equal("Hidden", (string?)masked.Attribute("PasswordRevealMode"));
        Assert.Equal("Collapsed", (string?)revealed.Attribute("Visibility"));
        Assert.Equal("False", (string?)revealed.Attribute("IsTextPredictionEnabled"));
        Assert.Equal("DetailRevealedKeyBox_CopyingToClipboard", (string?)revealed.Attribute("CopyingToClipboard"));
        Assert.Single(keyRow.Elements(), e => e.Name.LocalName == "ToggleButton");

        var source = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        var mode = ExtractMethod(source, "private void ApplyProviderCredentialMode()", "private void RefreshProviderCredentialRows(");
        Assert.Contains("ProviderKeyRow.Visibility = showManagedEditor ? Visibility.Collapsed : Visibility.Visible", mode, StringComparison.Ordinal);
        Assert.Contains("if (showManagedEditor) SetDetailKeyRevealed(false)", mode, StringComparison.Ordinal);
        Assert.DoesNotContain("DetailKeyToggleButton.Visibility = Visibility.Collapsed", mode, StringComparison.Ordinal);
        Assert.Contains("DetailKeyBox.Password = DetailRevealedKeyBox.Text", source, StringComparison.Ordinal);
        Assert.Contains("DetailRevealedKeyBox.ClearUndoRedoHistory()", source, StringComparison.Ordinal);
        Assert.Contains("IsAllowedInHistory = false", source, StringComparison.Ordinal);
        Assert.Contains("IsRoamable = false", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Navigation_flushes_provider_quota_and_guards_skills_editor_before_switching_pages()
    {
        var repoRoot = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var navigation = ExtractMethod(source, "private void NavigationView_SelectionChanged(", "private void ApplySectionVisibility(");
        var providerDraftResolution = navigation.IndexOf("ResolveProviderCredentialDraftAsync(\"离开供应商详情\")", StringComparison.Ordinal);
        var quotaSave = navigation.IndexOf("var quotaSaveResult = await SaveQuotaReferenceAsync();", StringComparison.Ordinal);
        var quotaSaveFailure = navigation.IndexOf("if (quotaSaveResult == QuotaReferenceSaveResult.Failed)", StringComparison.Ordinal);
        var quotaTimerStop = navigation.IndexOf("_quotaAutoSaveTimer.Stop();", StringComparison.Ordinal);
        var skillsGuard = navigation.IndexOf("_lastNavigationItem?.Tag?.ToString() == \"skills\"", StringComparison.Ordinal);
        var skillsConfirmation = navigation.IndexOf("skillsPage.ConfirmLeaveEditorAsync()", StringComparison.Ordinal);
        var visibilityChange = navigation.LastIndexOf("ApplySectionVisibility(selectedTag);", StringComparison.Ordinal);

        Assert.True(providerDraftResolution >= 0 && providerDraftResolution < quotaSave);
        Assert.True(quotaSave < quotaSaveFailure && quotaSaveFailure < quotaTimerStop && quotaTimerStop < skillsConfirmation);
        Assert.Contains("RootNavView.SelectedItem = _lastNavigationItem;", navigation[quotaSaveFailure..quotaTimerStop], StringComparison.Ordinal);
        Assert.Contains("return;", navigation[quotaSaveFailure..quotaTimerStop], StringComparison.Ordinal);
        Assert.True(quotaTimerStop < skillsGuard && skillsGuard < skillsConfirmation && skillsConfirmation < visibilityChange);
        Assert.Contains("_navigationResolutionInProgress = true;", navigation[skillsGuard..visibilityChange], StringComparison.Ordinal);
        Assert.Contains("_navigationResolutionInProgress = false;", navigation[skillsGuard..visibilityChange], StringComparison.Ordinal);
        Assert.Contains("RootNavView.SelectedItem = _lastNavigationItem;", navigation, StringComparison.Ordinal);

        var back = ExtractMethod(source, "private void ProviderDetailBack_Click(", "private async Task ShowProviderDetailAsync(");
        var backSave = back.IndexOf("await SaveQuotaReferenceAsync()", StringComparison.Ordinal);
        var backFailure = back.IndexOf("QuotaReferenceSaveResult.Failed) return;", StringComparison.Ordinal);
        var backTimerStop = back.IndexOf("_quotaAutoSaveTimer.Stop();", StringComparison.Ordinal);
        Assert.True(backSave >= 0 && backSave < backFailure && backFailure < backTimerStop);

        var quotaSaveMethod = ExtractMethod(source, "private async Task<QuotaReferenceSaveResult> SaveQuotaReferenceAsync()", "private async Task PersistQuotaReferenceJsonAsync(");
        Assert.Contains("_quotaReferenceAutoSave.SaveAsync", quotaSaveMethod, StringComparison.Ordinal);
        Assert.Contains("SetQuotaReferenceSaveError();", quotaSaveMethod, StringComparison.Ordinal);
        Assert.Contains("_quotaAutoSaveTimer.Start();", quotaSaveMethod, StringComparison.Ordinal);
        Assert.DoesNotContain("_quotaAutoSaveTimer.Stop();", quotaSaveMethod[..quotaSaveMethod.IndexOf("if (result == QuotaReferenceSaveResult.Failed)", StringComparison.Ordinal)], StringComparison.Ordinal);

        var xaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        Assert.Contains(xaml.Descendants().Where(element => (string?)element.Attribute(XamlNamespace + "Name") == "QuotaReferenceSaveFeedback"), element =>
            (string?)element.Attribute("AutomationProperties.LiveSetting") == "Polite" &&
            (string?)element.Attribute("Visibility") == "Collapsed");

        var skillsSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SkillsPage.xaml.cs"));
        var confirm = ExtractMethod(skillsSource, "internal async Task<bool> ConfirmLeaveEditorAsync()", "private void SetEditing(");
        Assert.Contains("if (result == ContentDialogResult.Primary) return await SaveCurrentManifestAsync();", confirm, StringComparison.Ordinal);
        Assert.Contains("if (result != ContentDialogResult.Secondary) return false;", confirm, StringComparison.Ordinal);
        Assert.Contains("SetEditing(false);", confirm, StringComparison.Ordinal);
        Assert.Contains("EditorTextBox.Text = _originalManifest;", confirm, StringComparison.Ordinal);
    }

    [Fact]
    public void Network_settings_reset_for_non_commandcode_and_discard_stale_loads()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var load = ExtractMethod(source, "private async Task LoadProviderNetworkSettingsAsync(", "private bool IsCurrentProviderNetworkSettingsLoad(");

        Assert.Contains("ApplyNetworkOptions(ProviderNetworkOptions.Direct)", load, StringComparison.Ordinal);
        Assert.Contains("IsCurrentProviderNetworkSettingsLoad(loadVersion, provider, isCommandCode: true)", load, StringComparison.Ordinal);
        Assert.Contains("loadVersion == _providerNetworkSettingsLoadVersion", source, StringComparison.Ordinal);
        Assert.Contains("InvalidateProviderNetworkSettingsLoad();", source, StringComparison.Ordinal);
        Assert.Contains("if (_loadingProviderNetworkSettings || _providerSavedNetworkOptions is null)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_provider_uses_typed_options_and_opens_acp_only_after_confirmation_and_close()
    {
        var repoRoot = FindRepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var add = ExtractMethod(source, "private async Task ShowAddProviderDialogAsync(", "private static void ReportProviderAddStatus(");

        Assert.DoesNotContain("AddAcpProvider_Click", xaml, StringComparison.Ordinal);
        var order = new[] { "OpenAiCompatible", "GoogleGemini", "Bailian", "Basalt" };
        var previous = -1;
        foreach (var type in order)
        {
            var option = add.IndexOf("Tag = ProviderAddType." + type, StringComparison.Ordinal);
            Assert.True(option > previous, $"Missing or out-of-order option: {type}");
            previous = option;
        }
        Assert.Contains("Tag = template", add, StringComparison.Ordinal);
        Assert.Contains("?.Tag is ProviderAddType type", add, StringComparison.Ordinal);
        Assert.Contains("nameBox.Visibility = acp ? Visibility.Collapsed", add, StringComparison.Ordinal);
        Assert.Contains("urlBox.Visibility = bailian || template is not null || type == ProviderAddType.GoogleGemini ? Visibility.Collapsed", add, StringComparison.Ordinal);
        Assert.Contains("keyBox.Visibility = basalt || template is { RequiresApiKey: false } ? Visibility.Collapsed", add, StringComparison.Ordinal);
        Assert.Contains("type == ProviderAddType.GoogleGemini ? UpstreamProtocol.GoogleGemini : null", add, StringComparison.Ordinal);
        Assert.Contains("type == ProviderAddType.GoogleGemini ? \"https://generativelanguage.googleapis.com/v1beta\"", add, StringComparison.Ordinal);

        var skipGenericSave = add.IndexOf("if (template?.IsAntigravityAcp == true)", StringComparison.Ordinal);
        var recordAcpChoice = add.IndexOf("openAcpSetup = true;", StringComparison.Ordinal);
        var providerWrite = add.IndexOf("await _repository.UpsertProviderAsync(provider);", StringComparison.Ordinal);
        var showGeneric = add.IndexOf("var result = await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);", StringComparison.Ordinal);
        var gate = add.IndexOf("result == ContentDialogResult.Primary && openAcpSetup", StringComparison.Ordinal);
        var showAcp = add.IndexOf("await ShowAcpConfigurationAsync(null, reservedId);", StringComparison.Ordinal);
        Assert.True(skipGenericSave >= 0 && skipGenericSave < recordAcpChoice && recordAcpChoice < providerWrite &&
            providerWrite < showGeneric && showGeneric < gate && gate < showAcp);
    }

    [Fact]
    public void System_one_uses_generic_add_and_saved_provider_list_entries()
    {
        var repoRoot = FindRepositoryRoot();
        var xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var source = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));

        Assert.DoesNotContain("阿里云百炼 SystemOne", xaml, StringComparison.Ordinal);
        var doc = XDocument.Parse(xaml);
        var ns = doc.Root!.Name.Namespace;
        var protocol = Assert.Single(doc.Descendants(ns + "ComboBox"),
            element => (string?)element.Attribute(XamlNamespace + "Name") == "DetailProtocolBox");
        Assert.DoesNotContain(protocol.Elements(ns + "ComboBoxItem"),
            item => (string?)item.Attribute("Tag") == "SystemOne");
        var readonlyProtocol = Assert.Single(doc.Descendants(ns + "TextBox"),
            element => (string?)element.Attribute(XamlNamespace + "Name") == "DetailSystemOneProtocol");
        Assert.Equal("System One", (string?)readonlyProtocol.Attribute("Text"));
        Assert.Equal("True", (string?)readonlyProtocol.Attribute("IsReadOnly"));
        Assert.Contains("ProviderEditBaseline?.Protocol == UpstreamProtocol.SystemOne ? UpstreamProtocol.SystemOne", source, StringComparison.Ordinal);
        Assert.Contains("UpstreamProtocol.SystemOne => -1", source, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenBailianProviderAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateBailianProvider", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BailianProfilePrefix", source, StringComparison.Ordinal);

        var add = ExtractMethod(source, "private async Task ShowAddProviderDialogAsync(", "private static void ReportProviderAddStatus(");
        Assert.Contains("DecisionModelProtocolPolicy.IsExplicitSystemOneEndpoint(baseUrl)", add, StringComparison.Ordinal);
        Assert.Contains("Protocol: isSystemOne ? UpstreamProtocol.SystemOne :", add, StringComparison.Ordinal);

        var reload = ExtractMethod(source, "private async Task ReloadAsync()", "private async Task LoadSidebarQuotaVisibilityAsync(");
        Assert.Contains("foreach (var provider in snapshot.Providers.Where(static provider => !IsRetiredSenseNovaBuiltIn(provider)))", reload, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateBuiltInProviderPlaceholders(snapshot.Providers", reload, StringComparison.Ordinal);
        Assert.DoesNotContain("BuiltInProviderCatalog.IsBailianEntry", reload, StringComparison.Ordinal);

        var detailStart = source.IndexOf("private async Task ShowProviderDetailAsync(", StringComparison.Ordinal);
        Assert.True(detailStart >= 0);
        var detail = ExtractMethod(source, "private async Task ShowProviderDetailAsync(", "private async Task RefreshVisibleProviderQuotaAsync(", detailStart);
        Assert.Contains("\"System One URL\"", detail, StringComparison.Ordinal);
        Assert.Contains("UpstreamProtocol.GoogleGemini ? \"Gemini API 地址\"", detail, StringComparison.Ordinal);
        Assert.Contains("ProviderCredentialPanel.Visibility = supportsMultipleProviderKeys && provider.Protocol != UpstreamProtocol.SystemOne", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Decision_protocol_selector_is_model_type_scoped_and_persisted_as_protocol_override()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var editor = ExtractMethod(source, "private async Task EditProviderModelAsync(", "private void ProviderModelToggleContainer_Tapped(", 0);

        Assert.Contains("Header = \"决策协议\"", editor, StringComparison.Ordinal);
        Assert.Contains("DecisionModelProtocolPolicy.Labels", editor, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetAutomationId(decisionProtocolCombo, \"DecisionProtocolSelector\")", editor, StringComparison.Ordinal);
        Assert.Contains("decisionProtocolCombo.Visibility = isDecision && decisionProtocolCombo.Items.Count > 0", editor, StringComparison.Ordinal);
        Assert.Contains("protocolCombo.Visibility = isText", editor, StringComparison.Ordinal);
        Assert.Contains("CustomModelProtocolEditor.AddOption(protocolCombo", editor, StringComparison.Ordinal);
        Assert.Contains("new ProtocolDefaultParametersEditor(model)", editor, StringComparison.Ordinal);
        Assert.Contains("defaultParamsEditor.Refresh(ResolveEffectiveSpecialProtocol(type))", editor, StringComparison.Ordinal);
        Assert.Contains("DefaultParametersJson = defaultParametersJson", editor, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.ProtocolDefaultParameters.cs")));
        Assert.Contains("Protocol = primaryModelType switch", editor, StringComparison.Ordinal);
        Assert.Contains("ModelType.Decision when decisionProtocolCombo.SelectedItem", editor, StringComparison.Ordinal);
        Assert.Contains("ModelType.Embedding or ModelType.Rerank when specialTextProtocolCombo.SelectedIndex >= 0", editor, StringComparison.Ordinal);
        Assert.Contains("_ => primaryModelType == originalModelType ? model.Protocol : null", editor, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetAutomationId(specialProtocolInfo, \"ModelSpecialRequestProtocol\")", editor, StringComparison.Ordinal);
        Assert.Contains("ModelEditorProtocolLabels.ModelTypeLabel(optionType", editor, StringComparison.Ordinal);
        Assert.Contains("ModelEditorProtocolLabels.ProtocolLabel(type", editor, StringComparison.Ordinal);
        Assert.Contains("ModelEditorProtocolLabels.ProtocolLabel(ModelType.Decision", editor, StringComparison.Ordinal);
        Assert.Contains("UpstreamModelId: model.UpstreamModelId", editor, StringComparison.Ordinal);
        Assert.Contains("protocolCombo.SelectionChanged += (_, _) => RefreshProtocolAndModelTypeLabels()", editor, StringComparison.Ordinal);
        Assert.Contains("decisionProtocolCombo.SelectionChanged += (_, _) => RefreshProtocolAndModelTypeLabels()", editor, StringComparison.Ordinal);
        Assert.True(editor.IndexOf("decisionProtocolCombo.Visibility = isDecision", StringComparison.Ordinal) <
            editor.IndexOf("var dialog = new ContentDialog", StringComparison.Ordinal));
    }

    [Fact]
    public void Decision_model_add_dialog_offers_both_protocols_and_persists_the_selection()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var add = ExtractMethod(source, "private async Task AddSystemOneModelAsync(", "private async Task TestSystemOneAsync(", 0);

        Assert.Contains("Header = \"模型协议\"", add, StringComparison.Ordinal);
        Assert.Contains("DecisionModelProtocolPolicy.Labels", add, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetAutomationId(addProtocolCombo, \"DecisionAddProtocolSelector\")", add, StringComparison.Ordinal);
        Assert.Contains("Protocol: protocol", add, StringComparison.Ordinal);
        Assert.Contains("DecisionModelProtocolPolicy.Labels", add, StringComparison.Ordinal);
        Assert.Contains("PrimaryModelType: ModelType.Decision", add, StringComparison.Ordinal);
    }

    [Fact]
    public void Routing_effort_choices_load_independently_of_internal_model_availability()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var code = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        var init = ExtractMethod(code, "private async Task EnsureSelectedSectionInitializedAsync(", "private async Task LoadSettingsControlsAsync(");
        var routing = ExtractMethod(init, "case \"racepools\":", "case \"connections\":");
        Assert.Contains("LoadDefaultEffortAsync(VisionEffortCombo, ReasoningDefaults.VisionSettingKey)", routing);
        Assert.Contains("LoadDefaultEffortAsync(InspirationReviewEffortCombo, ReasoningDefaults.ReviewSettingKey)", routing);

        var loader = ExtractMethod(code, "private Task LoadDefaultEffortAsync(", "private static ReasoningEffort? ReadDefaultEffort(");
        Assert.DoesNotContain("BuildInternalModelCatalog", loader);
        Assert.DoesNotContain("SetAppSettingAsync", loader);
        Assert.Contains("ReasoningDefaults.Parse(await _repository.GetAppSettingAsync(key))", loader);

        var priority = ExtractMethod(code, "private async Task LoadInspirationPrioritySettingsAsync(", "private void SaveInspirationPrioritySettingsButton_Click(");
        var effort = priority.IndexOf("PopulateDefaultEffort(InspirationPriorityEffortCombo, settings.InternalDefaultReasoningEffort)", StringComparison.Ordinal);
        Assert.True(effort >= 0 && effort < priority.IndexOf("PopulateInspirationPriorityInternalModelCombo(", StringComparison.Ordinal));
        Assert.Contains("PopulateDefaultEffort(InspirationPriorityEffortCombo, null)", priority);
        Assert.Contains("PopulateDefaultEffort(effort, pool?.DefaultReasoningEffort)", File.ReadAllText(Path.Combine(app, "RacePoolEditorDialog.cs")));
    }

    [Fact]
    public void Model_selector_pages_refresh_their_own_model_combos()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var racePools = ExtractMethod(
            source,
            "private async Task EnsureSelectedSectionInitializedAsync(",
            "private async Task LoadSettingsControlsAsync(");
        var racePoolsStart = racePools.IndexOf("case \"racepools\":", StringComparison.Ordinal);
        var racePoolsEnd = racePools.IndexOf("case \"connections\":", racePoolsStart + 1, StringComparison.Ordinal);
        Assert.True(racePoolsStart >= 0 && racePoolsEnd > racePoolsStart);
        racePools = racePools[racePoolsStart..racePoolsEnd];
        Assert.Contains("RefreshVisionModelComboAsync()", racePools, StringComparison.Ordinal);
        Assert.Contains("RefreshInspirationReviewModelComboAsync()", racePools, StringComparison.Ordinal);
        Assert.Contains("RefreshProjectMemoryEmbeddingModelComboAsync()", racePools, StringComparison.Ordinal);
        Assert.Contains("LoadInspirationPrioritySettingsAsync()", racePools, StringComparison.Ordinal);

        var settingsSection = ExtractMethod(
            source,
            "private async Task EnsureSelectedSectionInitializedAsync(",
            "private async Task LoadSettingsControlsAsync(");
        var settingsStart = settingsSection.IndexOf("case \"settings\":", StringComparison.Ordinal);
        var settingsEnd = settingsSection.IndexOf("case \"about\":", settingsStart + 1, StringComparison.Ordinal);
        Assert.True(settingsStart >= 0 && settingsEnd > settingsStart);
        var settings = settingsSection[settingsStart..settingsEnd];
        Assert.Contains("LoadSidebarQuotaVisibilityAsync()", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("RefreshProjectMemoryEmbeddingModelComboAsync()", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void Model_import_uses_one_input_for_filtering_and_enter_and_only_primary_action_saves()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var import = ExtractMethod(source, "private async Task<ModelImportOutcome> ShowProviderModelImportDialogAsync(", "private void ProviderModelCard_Tapped(");
        Assert.Contains("GridUnitType.Star", import, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(modelList, 1);", import, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(footer, 2);", import, StringComparison.Ordinal);
        Assert.Contains("Children = { searchBox, entryFeedback }", import, StringComparison.Ordinal);
        Assert.DoesNotContain("Header = \"筛选或添加模型\"", import, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetName(searchBox, \"筛选或添加模型\")", import, StringComparison.Ordinal);
        Assert.DoesNotContain("entryHint", import, StringComparison.Ordinal);
        Assert.DoesNotContain("filterStatus", import, StringComparison.Ordinal);
        Assert.DoesNotContain("ProviderModelImportFilterStatus", import, StringComparison.Ordinal);
        Assert.DoesNotContain("RefreshSelectionStatus", import, StringComparison.Ordinal);
        Assert.Contains("searchBox.TextChanged += (_, _) => RenderCatalog();", import, StringComparison.Ordinal);
        Assert.Contains("DefaultButton = ContentDialogButton.None", import, StringComparison.Ordinal);
        Assert.DoesNotContain("ProviderModelImportManualInput", import, StringComparison.Ordinal);
        Assert.Contains("searchBox.TextCompositionStarted", import, StringComparison.Ordinal);
        Assert.Contains("searchBox.TextCompositionEnded", import, StringComparison.Ordinal);
        Assert.Contains("searchBox.LostFocus", import, StringComparison.Ordinal);

        var stage = ExtractMethod(import, "searchBox.PreviewKeyUp +=", "modelList.SelectionChanged +=");
        Assert.Contains("enterGesture.Release(physicalEnter)", stage, StringComparison.Ordinal);
        Assert.Contains("catalog.StageIds(searchBox.Text,", stage, StringComparison.Ordinal);
        Assert.Contains("searchBox.Focus(FocusState.Keyboard)", stage, StringComparison.Ordinal);
        Assert.DoesNotContain("_repository", stage, StringComparison.Ordinal);

        var save = import[import.IndexOf("dialog.PrimaryButtonClick", StringComparison.Ordinal)..];
        Assert.Contains("catalog.SelectedModels().ToList()", save, StringComparison.Ordinal);
        Assert.Contains("entries.Select(OAuthModelOption.FromCommandCode)", import, StringComparison.Ordinal);
        Assert.DoesNotContain("commandCodeEntries", import, StringComparison.Ordinal);
        Assert.Contains("model.CommandCodeEntry is { } catalogEntry", save, StringComparison.Ordinal);
        Assert.Contains("displayName = string.IsNullOrWhiteSpace(catalogEntry.Name) ? model.Id : catalogEntry.Name;", save, StringComparison.Ordinal);
        Assert.Contains("contextTokens = catalogEntry.ContextLength;", save, StringComparison.Ordinal);
        Assert.Contains("ResolveCommandCodeProtocol(catalogEntry, provider.Protocol)", save, StringComparison.Ordinal);
        Assert.DoesNotContain("searchBox.Text", save, StringComparison.Ordinal);
        Assert.Contains("Content = contentGrid", import, StringComparison.Ordinal);
        Assert.DoesNotContain("MaxHeight = 300", import, StringComparison.Ordinal);
    }

    [Fact]
    public void Model_import_preselects_existing_provider_models_from_repository_on_open()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var entry = ExtractMethod(source, "private Task AddProviderModelsFromProviderAsync(", "private bool ProviderHasOpenAiDecisionModel(");
        Assert.Contains("OpenProviderModelImportAsync(provider)", entry, StringComparison.Ordinal);

        var open = ExtractMethod(source, "private async Task<ModelImportOutcome> OpenProviderModelImportAsync(", "private async Task<ModelImportOutcome> RunProviderModelImportAsync(");
        Assert.Contains("_repository.LoadAsync()", open, StringComparison.Ordinal);
        Assert.Contains("ModelImportCatalog.CollectExistingUpstreamIds(snapshot.ProviderModels, provider.Id)", open, StringComparison.Ordinal);
        Assert.Contains("RunProviderModelImportAsync(provider, ModelImportSession.WithSelected(existingIds))", open, StringComparison.Ordinal);
    }

    [Fact]
    public void Import_defaults_fast_mode_off_without_overwriting_existing_models_or_removing_manual_toggle()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var import = ExtractMethod(source, "private async Task<ModelImportOutcome> ShowProviderModelImportDialogAsync(", "private void ProviderModelCard_Tapped(");
        var existing = import.IndexOf("if (existingIds.Contains(model.Id))", StringComparison.Ordinal);
        var insert = import.IndexOf("_repository.UpsertProviderModelAsync(new StoredProviderModel(", StringComparison.Ordinal);

        Assert.True(existing >= 0 && insert > existing);
        var skipExisting = import[existing..insert];
        Assert.Contains("continue;", skipExisting, StringComparison.Ordinal);
        Assert.DoesNotContain("UseFastMode", skipExisting, StringComparison.Ordinal);
        Assert.Contains("UseFastMode: false,", import[insert..], StringComparison.Ordinal);

        var toggle = ExtractMethod(source, "private void ProviderModelFastModeToggleSwitch_Toggled(", "private StoredProviderModel GetLatestProviderModel(");
        Assert.Contains("var enabled = toggle.IsOn;", toggle, StringComparison.Ordinal);
        Assert.Contains("model with { UseFastMode = enabled }", toggle, StringComparison.Ordinal);
        Assert.Contains("_repository.UpsertProviderModelAsync(updatedModel)", toggle, StringComparison.Ordinal);
    }

    [Fact]
    public void Media_input_toggles_are_in_other_capabilities_outside_text_settings_and_import_stays_unchanged()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var editor = ExtractMethod(source, "private async Task EditProviderModelAsync(", "private void ProviderModelToggleContainer_Tapped(");
        Assert.Matches(@"modelTypeEditor\.Root,\s+protocolCombo, decisionProtocolCombo, specialTextProtocolCombo, customEditor\.Root, specialProtocolInfo,\s+defaultParamsEditor\.Root,\s+capabilitySection,\s+otherCapabilities,", editor);
        Assert.Contains("Header = \"其他能力\"", editor);
        Assert.Contains("IsExpanded = false", editor);
        Assert.Contains("Children = { BuildToggleRow(\"音频输入\", audioInputSwitch), BuildToggleRow(\"视频输入\", videoInputSwitch) }", editor);
        Assert.Contains("storedCapabilities.Supports(Capability.Audio)", editor);
        Assert.Contains("storedCapabilities.Supports(Capability.Video)", editor);
        var helper = ExtractMethod(source, "private static ModelCapabilityEditor BuildCapabilityEditor(", "private static StackPanel BuildPricingEditor(");
        Assert.DoesNotContain("BuildCapabilityComboGrid", helper);
        Assert.DoesNotContain("Capability.Streaming", editor + helper);
        Assert.DoesNotContain("Capability.StructuredOutput", editor + helper);
        Assert.DoesNotContain("Capability.ToolCalling", editor + helper);

        var import = ExtractMethod(source, "private async Task<ModelImportOutcome> ShowProviderModelImportDialogAsync(", "private void ProviderModelCard_Tapped(");
        var existing = import.IndexOf("if (existingIds.Contains(model.Id))", StringComparison.Ordinal);
        var insert = import.IndexOf("_repository.UpsertProviderModelAsync(new StoredProviderModel(", StringComparison.Ordinal);
        Assert.True(existing >= 0 && insert > existing);
        var existingBranch = import[existing..insert];
        Assert.Contains("DeserializeCapabilities(existing.CapabilitiesJson)", existingBranch, StringComparison.Ordinal);
        Assert.Contains("new Dictionary<Capability, CapabilityState>(capabilities.States)", existingBranch, StringComparison.Ordinal);
        Assert.Contains("continue;", existingBranch, StringComparison.Ordinal);
        Assert.Contains("initialCapabilities.With(Capability.Audio, CapabilityState.Unsupported)", import[insert..], StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_card_drag_wheel_targets_the_list_viewport_only_while_dragging()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.CardReorder.cs"));
        var initialize = ExtractMethod(source, "private void InitializeProviderReordering()", "private void ProviderSortHandle_Loaded(");
        var press = ExtractMethod(source, "private void ProviderSort_Press(", "private void ProviderSort_PointerMoved(");
        var wheel = ExtractMethod(source, "private void ProviderSort_PointerWheelChanged(", "private void UpdateProviderSort(");

        Assert.Contains("AddHandler(PointerWheelChangedEvent, new PointerEventHandler(ProviderSort_PointerWheelChanged)", initialize, StringComparison.Ordinal);
        Assert.Contains("item is (ProviderCard or ProviderCredentialRow) ? source : list", press, StringComparison.Ordinal);
        Assert.Contains("VisualTreeHelper.GetParent(scrollOrigin)", press, StringComparison.Ordinal);
        Assert.Contains("Dragging: true, Item: ProviderCard or ProviderModelCard, Scroller:", wheel, StringComparison.Ordinal);
        Assert.Contains("if (e.Handled ||", wheel, StringComparison.Ordinal);
        Assert.Contains("e.Handled = true;", wheel, StringComparison.Ordinal);
        Assert.Contains("session.Pointer.PointerId != e.Pointer.PointerId", wheel, StringComparison.Ordinal);
        Assert.Contains("!properties.IsLeftButtonPressed || properties.IsHorizontalMouseWheel", wheel, StringComparison.Ordinal);
        Assert.Contains("!IsInsideSortViewport(viewer, point.Position)", wheel, StringComparison.Ordinal);
        Assert.Contains("viewer.VerticalOffset - delta * dipsPerNotch", wheel, StringComparison.Ordinal);
        Assert.Contains("0, viewer.ScrollableHeight", wheel, StringComparison.Ordinal);
        Assert.Contains("viewer.ChangeView(null, offset, null, disableAnimation: true)", wheel, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_card_drag_survives_recycling_and_uses_the_current_target_when_released()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.CardReorder.cs"));
        var unload = ExtractMethod(source, "private void ProviderSortHandle_Unloaded(", "private void ProviderSort_ContainerContentChanging(");
        var recycle = ExtractMethod(source, "private void ProviderSort_ContainerContentChanging(", "private void ProviderSort_Press(");
        var update = ExtractMethod(source, "private void UpdateProviderSort(", "private bool IsProviderCardSortVisible(");
        var release = ExtractMethod(source, "private void ProviderSort_PointerReleased(", "private void ProviderSort_PointerCanceled(");

        Assert.Contains("if (session.Item is (ProviderCard or ProviderModelCard) && session.Dragging) return;", unload, StringComparison.Ordinal);
        Assert.Contains("!args.InRecycleQueue", recycle, StringComparison.Ordinal);
        Assert.Contains("session.Preview.Release(recycled)", recycle, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(session.Source, recycled)", recycle, StringComparison.Ordinal);
        Assert.Contains("ReleaseProviderSortSource(session)", recycle, StringComparison.Ordinal);
        Assert.Contains("IsInsideSortViewport(session, pagePoint)", update, StringComparison.Ordinal);
        Assert.Contains("ProviderCard or ProviderModelCard", update, StringComparison.Ordinal);
        Assert.Contains("!session.SourceAttached", update, StringComparison.Ordinal);
        Assert.Contains("ContainerFromIndex(sourceIndex) is FrameworkElement source", update, StringComparison.Ordinal);
        Assert.Contains("!IsProviderCardSortVisible(session)", update, StringComparison.Ordinal);
        Assert.Matches(@"(?s)UpdateProviderSort\(session, .*var target = session.TargetIndex;.*CancelProviderReorder\(\);", release);
    }

    [Fact]
    public void Add_template_validates_before_protecting_key_and_opens_the_persisted_snapshot()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var add = ExtractMethod(source, "private async Task ShowAddProviderDialogAsync(", "private static void ReportProviderAddStatus(");
        var tokenValidation = add.IndexOf("!template.AcceptsApiKey(key)", StringComparison.Ordinal);
        var keyProtection = add.IndexOf("template.RequiresApiKey ? _secretProtector.Protect(key)", StringComparison.Ordinal);
        var reload = add.IndexOf("await AfterSaveAsync();", StringComparison.Ordinal);
        var lookup = add.IndexOf("_snapshot?.Providers.SingleOrDefault(provider => provider.Id == saved.Id)", StringComparison.Ordinal);
        Assert.True(tokenValidation >= 0 && keyProtection > tokenValidation);
        Assert.True(reload >= 0 && lookup > reload);
        Assert.Contains("ShowProviderDetailAsync(persistedProvider)", add, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowProviderDetailAsync(saved)", add, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_clears_editor_state_only_for_its_current_provider()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var delete = ExtractMethod(source, "private async Task ConfirmAndDeleteProviderAsync(", "private void ProviderBalanceRefresh_Click(");
        var activeMatch = delete.IndexOf("if (_currentProvider?.Id == providerId)", StringComparison.Ordinal);
        Assert.True(activeMatch >= 0 && delete.IndexOf("ClearProviderEditSelection();", StringComparison.Ordinal) > activeMatch);
        var clear = ExtractMethod(source, "private void ClearProviderEditSelection()", "private async Task ShowProviderDetailAsync(");
        Assert.Contains("_providerEditBaseline = null;", clear, StringComparison.Ordinal);
        Assert.Contains("_currentProvider = null;", clear, StringComparison.Ordinal);
        Assert.Contains("_providerAutoSaveTimer.Stop();", clear, StringComparison.Ordinal);
    }

    private static string ExtractMethod(string source, string startMarker, string endMarker, int searchStart = 0)
    {
        var start = source.IndexOf(startMarker, searchStart, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method not found: {startMarker}");
        var end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Method boundary not found after: {startMarker}");
        return source[start..end];
    }

    [Fact]
    public void Bailian_native_choices_share_routable_catalog_and_existing_identity_is_fixed()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var editor = File.ReadAllText(Path.Combine(app, "MainPage.BailianNativeModels.cs"));
        var main = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("CanConfigureBailianNativeModels(provider)", main);
        Assert.Contains("await ShowBailianNativeModelEditorAsync(provider, model)", main);
        Assert.Contains("provider.Kind == ProviderKind.BailianTokenPlan", editor);
        Assert.Contains("IsBailianNativeModelOwner(provider) && provider.Enabled", editor);
        Assert.Contains("WindowsDpapiSecretProtector.IsProtectedEnvelope(provider.ProtectedApiKey)", editor);
        Assert.Contains("card.HasConfiguredApiKey", editor);
        Assert.Contains("if (!CanConfigureBailianNativeModels(owner))", editor);
        Assert.DoesNotContain(".Unprotect(", editor);
        Assert.Contains("choices = BailianNativeModelCatalog.Models", editor);
        Assert.Contains("choices = [native]", editor);
        Assert.Contains("IsEnabled = existing is null", editor);
        Assert.Contains("TryAddBailianNativeModelAsync", editor);
        Assert.Contains("TryRenameBailianNativeModelAsync", editor);
        Assert.DoesNotContain("UpsertProviderModelAsync", editor);
        Assert.Contains("DeleteModelVisibility", main);
    }

    [Fact]
    public void Provider_templates_are_explicit_and_opening_existing_cards_is_read_only()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var code = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.DoesNotContain("CreateBuiltInProviderPlaceholders", code);
        Assert.Contains("snapshot.Providers.Where(static provider => !IsRetiredSenseNovaBuiltIn(provider))", code);
        var add = code[code.IndexOf("private async Task ShowAddProviderDialogAsync()", StringComparison.Ordinal)..];
        add = add[..add.IndexOf("private static void ReportProviderAddStatus", StringComparison.Ordinal)];
        Assert.Contains("foreach (var template in BuiltInProviderCatalog.AddTemplates)", add);
        Assert.Contains("template.RequiresApiKey ? _secretProtector.Protect(key) : string.Empty", add);
        Assert.Contains("template.CreateUnlinked", add);
        Assert.Contains("ShowAcpConfigurationAsync(null, reservedId)", add);
        Assert.DoesNotContain("StartOAuthBrowserLoginAsync", add);
        var open = code[code.IndexOf("private async Task ActivateProviderCardAsync", StringComparison.Ordinal)..];
        open = open[..open.IndexOf("private async Task RefreshProviderOAuthActionButtonsAsync", StringComparison.Ordinal)];
        Assert.Contains("ShowProviderDetailAsync(provider)", open);
        Assert.DoesNotContain("UpsertProviderAsync", open);

        var acp = File.ReadAllText(Path.Combine(app, "MainPage.Acp.cs"));
        Assert.Contains("provider is null && newProviderId is not null && existing is not null", acp);
    }

    [Fact]
    public void Provider_deletion_is_confirmed_once_and_both_buttons_target_the_selected_provider()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var code = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("ConfirmAndDeleteProviderAsync(selected.Id, fromDetail: true)", code);
        Assert.Contains("ConfirmAndDeleteProviderAsync(selected.Id, fromDetail: false)", code);
        var deletion = code[code.IndexOf("private async Task ConfirmAndDeleteProviderAsync", StringComparison.Ordinal)..];
        deletion = deletion[..deletion.IndexOf("// ----------", StringComparison.Ordinal)];
        var confirmation = deletion.IndexOf("if (!await ConfirmDeleteAsync", StringComparison.Ordinal);
        Assert.True(confirmation >= 0);
        Assert.True(confirmation < deletion.IndexOf("ResolveProviderCredentialDraftAsync", StringComparison.Ordinal));
        Assert.True(confirmation < deletion.IndexOf("DeleteProviderAsync(providerId)", StringComparison.Ordinal));
        Assert.Contains("IsOAuthProviderKind(provider.Kind)", deletion);
        Assert.Contains("AcpConfigurationTransaction.DeleteAsync", deletion);
        Assert.Contains("_currentProvider?.Id != providerId", deletion);
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx"))) return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}

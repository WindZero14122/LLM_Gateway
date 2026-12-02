using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class ProviderDetailUiContractTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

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
        foreach (var name in new[] { "ProviderAutoSaveFeedback", "ProviderCredentialFeedbackText" })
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

    private static string ExtractMethod(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method not found: {startMarker}");
        var end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Method boundary not found after: {startMarker}");
        return source[start..end];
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
